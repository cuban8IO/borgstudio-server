using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Infrastructure;
using BorgStudio.Server.Infrastructure.Archives;

using Microsoft.Data.Sqlite;

namespace BorgStudio.Server.Tests.Infrastructure;

/// <summary>The content index: versions shared by successive archives, folders, search, forgetting deleted archives.</summary>
public sealed class ArchiveIndexTests : IDisposable
{
    private static readonly DateTimeOffset Day = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string directory = Path.Combine(Path.GetTempPath(), "borgstudio-index-tests", Guid.NewGuid().ToString("N"));
    private readonly Guid repository = Guid.NewGuid();
    private readonly ArchiveIndex index;

    public ArchiveIndexTests() => index = new ArchiveIndex(new ServerPaths(directory));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string Id(char c) => new(c, 64);

    private static ArchiveEntry File(string path, long size, int day = 0) => new(path, '-', size, Day.AddDays(day));

    private static ArchiveEntry Folder(string path) => new(path, 'd', 0, Day);

    private Task AddAsync(char id, int day, params ArchiveEntry[] entries) =>
        index.AddAsync(repository, Id(id), Day.AddDays(day), entries.ToAsyncEnumerable(), null, CancellationToken.None);

    private async Task<string[]> NamesAsync(char id, string folder) =>
        [.. (await index.ListAsync(repository, Id(id), folder, CancellationToken.None))!.Select(e => e.IsFolder ? e.Name + "/" : $"{e.Name}:{e.Size}")];

    [Fact]
    public async Task EachArchive_ShowsItsOwnVersions_AndParentsOfWhatWasBackedUp()
    {
        // Only home/me/Documents was backed up: "home" and "home/me" are parents borg does not store.
        await AddAsync('a', 0, Folder("home/me/Documents"), File("home/me/Documents/a.txt", 10), File("home/me/Documents/b.txt", 20));
        await AddAsync('b', 1, Folder("home/me/Documents"), File("home/me/Documents/a.txt", 11, 1), File("home/me/Documents/c.txt", 30));
        await AddAsync('c', 2, Folder("home/me/Documents"), File("home/me/Documents/a.txt", 11, 1), File("home/me/Documents/c.txt", 30));

        Assert.Equal(["home/"], await NamesAsync('a', string.Empty));
        Assert.Equal(["Documents/"], await NamesAsync('b', "home/me"));
        Assert.Equal(["a.txt:10", "b.txt:20"], await NamesAsync('a', "home/me/Documents"));
        Assert.Equal(["a.txt:11", "c.txt:30"], await NamesAsync('b', "/home/me/Documents/"));
        Assert.Equal(["a.txt:11", "c.txt:30"], await NamesAsync('c', "home/me/Documents"));
        var parent = Assert.Single((await index.ListAsync(repository, Id('a'), "home", CancellationToken.None))!);
        Assert.Null(parent.ModifiedAt);
        Assert.Null(await index.ListAsync(repository, Id('z'), string.Empty, CancellationToken.None));
        Assert.Equal(new HashSet<string> { Id('a'), Id('b'), Id('c') }, await index.IndexedAsync(repository, CancellationToken.None));

        // The search tells in which archives each version is.
        var hits = await index.SearchAsync(repository, "A.TXT", null, 10, CancellationToken.None);
        Assert.Equal(2, hits.Count);
        Assert.Equal([Id('a')], hits.Single(h => h.Size == 10).BorgIds);
        Assert.Equal([Id('c'), Id('b')], hits.Single(h => h.Size == 11).BorgIds);
        Assert.Equal(["home/me/Documents/b.txt"], (await index.SearchAsync(repository, "b.", Id('a'), 10, CancellationToken.None)).Select(h => h.Path));
        Assert.Empty(await index.SearchAsync(repository, "b.", Id('b'), 10, CancellationToken.None));
        Assert.Empty(await index.SearchAsync(repository, "%", null, 10, CancellationToken.None));
    }

    [Fact]
    public async Task ArchivesIndexedOutOfOrder_KeepTheirOwnContents()
    {
        // The newest is opened first (and indexed first), the older ones follow.
        await AddAsync('c', 2, File("x.txt", 3));
        await AddAsync('a', 0, File("x.txt", 1));
        await AddAsync('b', 1, File("x.txt", 2));
        await AddAsync('d', 3, File("x.txt", 3));
        await AddAsync('e', 4, File("x.txt", 3));

        Assert.Equal(["x.txt:1"], await NamesAsync('a', string.Empty));
        Assert.Equal(["x.txt:2"], await NamesAsync('b', string.Empty));
        Assert.Equal(["x.txt:3"], await NamesAsync('c', string.Empty));
        Assert.Equal(["x.txt:3"], await NamesAsync('d', string.Empty));
        Assert.Equal(["x.txt:3"], await NamesAsync('e', string.Empty));
    }

    [Fact]
    public async Task DeletedArchives_AreForgotten_WithWhatOnlyTheyHeld()
    {
        await AddAsync('a', 0, File("old.txt", 1), File("both.txt", 2));
        await AddAsync('b', 1, File("both.txt", 2), File("new.txt", 3));

        await index.KeepOnlyAsync(repository, [Id('b')], CancellationToken.None);

        Assert.Equal(new HashSet<string> { Id('b') }, await index.IndexedAsync(repository, CancellationToken.None));
        Assert.Empty(await index.SearchAsync(repository, "old", null, 10, CancellationToken.None));
        Assert.Equal([Id('b')], Assert.Single(await index.SearchAsync(repository, "both", null, 10, CancellationToken.None)).BorgIds);
        Assert.Equal(["both.txt:2", "new.txt:3"], await NamesAsync('b', string.Empty));

        Assert.Equal([repository], index.Repositories());
        index.Delete(repository);
        Assert.Empty(index.Repositories());
        Assert.Empty(await index.IndexedAsync(repository, CancellationToken.None));
    }
}
