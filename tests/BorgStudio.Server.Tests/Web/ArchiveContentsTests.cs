using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;

using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Application.Users;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Storage;
using BorgStudio.Server.Domain.Users;

using Microsoft.Extensions.DependencyInjection;

namespace BorgStudio.Server.Tests.Web;

/// <summary>Looking inside archives the server reads: indexing, folders, search, downloads, and who may.</summary>
public sealed class ArchiveContentsTests
{
    private static readonly string FirstId = new('a', 64);
    private static readonly string SecondId = new('b', 64);

    /// <summary>A repository the server reads, with two archives of a documents folder.</summary>
    private static async Task<Guid> RepositoryAsync(TestServer server, string ownerId)
    {
        var id = await Run.CreateRepositoryAsync(server, ownerId, "laptop");
        var now = server.Clock.GetUtcNow();
        server.Borg.Add(id, "secret",
        [
            new ArchiveFacts(FirstId, "laptop-1", now.AddDays(-1)) { OriginalBytes = 1 },
            new ArchiveFacts(SecondId, "laptop-2", now) { OriginalBytes = 1 },
        ]);
        server.Borg.SetContents(id, "laptop-1",
            ("home/me/Documents", null), ("home/me/Documents/letter.txt", "Dear Sir"), ("home/me/Documents/old.txt", "old"));
        server.Borg.SetContents(id, "laptop-2",
            ("home/me/Documents", null), ("home/me/Documents/letter.txt", "Dear Madam"), ("home/me/Documents/Photos", null),
            ("home/me/Documents/Photos/cat.jpg", "meow"));
        Assert.True((await Run.SendAsync(server, new StoreRepositoryKeyCommand(ownerId, id, "secret", null))).Succeeded);
        return id;
    }

    [Fact]
    public async Task Archives_AreIndexed_ThenBrowsedAndSearched()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);

        // Opened before it is indexed: it waits (and goes first).
        var waiting = (await Run.QueryAsync(server, new GetArchiveFolderQuery(adminId, id, SecondId, string.Empty)))!;
        Assert.Null(waiting.Entries);
        Assert.Equal("laptop-2", waiting.ArchiveName);

        server.Borg.Calls.Clear();
        await Run.SendAsync(server, new IndexArchivesCommand());
        // The requested archive first, then the others oldest first.
        Assert.Equal([(id, "list laptop-2"), (id, "list laptop-1")], server.Borg.Calls);

        var top = (await Run.QueryAsync(server, new GetArchiveFolderQuery(adminId, id, SecondId, string.Empty)))!;
        Assert.Equal("home", Assert.Single(top.Entries!).Name);
        var documents = (await Run.QueryAsync(server, new GetArchiveFolderQuery(adminId, id, SecondId, "home/me/Documents")))!;
        Assert.Equal(["Photos", "letter.txt"], documents.Entries!.Select(e => e.Name));
        Assert.Equal(10, documents.Entries![1].Size);

        var search = (await Run.QueryAsync(server, new SearchArchiveContentsQuery(adminId, id, "letter")))!;
        Assert.Equal((2, 2), (search.Indexed, search.Archives));
        Assert.Equal(2, search.Hits.Count);
        Assert.Equal(["laptop-1"], search.Hits.Single(h => h.Size == 8).Archives.Select(a => a.Name));
        Assert.Equal("old.txt", Path.GetFileName(Assert.Single((await Run.QueryAsync(server, new SearchArchiveContentsQuery(adminId, id, "old")))!.Hits).Path));

        // Nothing new: borg is not asked again.
        server.Borg.Calls.Clear();
        await Run.SendAsync(server, new IndexArchivesCommand());
        Assert.Empty(server.Borg.Calls);

        // An archive deleted (pruned): the next reading drops it, and so does the index.
        server.Borg.SetArchives(id, [new ArchiveFacts(SecondId, "laptop-2", server.Clock.GetUtcNow()) { OriginalBytes = 1 }]);
        await Run.SendAsync(server, new ReadRepositoryArchivesCommand(adminId, id));
        await Run.SendAsync(server, new IndexArchivesCommand());
        Assert.Empty((await Run.QueryAsync(server, new SearchArchiveContentsQuery(adminId, id, "old")))!.Hits);

        // Without the passphrase the server forgets what it knew.
        await Run.SendAsync(server, new RemoveRepositoryKeyCommand(adminId, id));
        Assert.Empty(server.Services.GetRequiredService<IArchiveIndex>().Repositories());
        Assert.Null(await Run.QueryAsync(server, new GetArchiveFolderQuery(adminId, id, SecondId, string.Empty)));
    }

    [Fact]
    public async Task OnlyOwnersAdministratorsAndFullShares_LookInside()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var aliceId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "alice", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        var bobId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "bob", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        var carolId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "carol", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        var id = await RepositoryAsync(server, aliceId);
        await Run.SendAsync(server, new ShareRepositoryCommand(aliceId, id, "bob", RepositoryAccess.Full));
        await Run.SendAsync(server, new ShareRepositoryCommand(aliceId, id, "carol", RepositoryAccess.AppendOnly));
        await Run.SendAsync(server, new IndexArchivesCommand());

        foreach (var allowed in new[] { aliceId, bobId, adminId })
        {
            Assert.True(await Run.QueryAsync(server, new CanReadArchiveContentsQuery(allowed, id)));
            Assert.NotNull((await Run.QueryAsync(server, new GetArchiveFolderQuery(allowed, id, FirstId, string.Empty)))!.Entries);
        }

        // Append only sees the archive list, not what is inside.
        Assert.False(await Run.QueryAsync(server, new CanReadArchiveContentsQuery(carolId, id)));
        Assert.Null(await Run.QueryAsync(server, new GetArchiveFolderQuery(carolId, id, FirstId, string.Empty)));
        Assert.Null(await Run.QueryAsync(server, new SearchArchiveContentsQuery(carolId, id, "letter")));
        Assert.Null(await Run.QueryAsync(server, new GetArchiveSourceQuery(carolId, id, FirstId)));
        Assert.Equal(2, (await Run.QueryAsync(server, new GetRepositoryArchivesQuery(carolId, id)))!.Archives.Count);
    }

    [Fact]
    public async Task Downloads_StreamAFile_AZip_AndATarGz()
    {
        using var server = new TestServer();
        using var admin = await SignInTests.CompleteSetupAsync(server, twoFactor: false);
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);
        await Run.SendAsync(server, new IndexArchivesCommand());
        var client = admin.Client;

        using (var file = await client.GetAsync($"/repositories/{id}/archives/{SecondId}/download?format=file&path=home/me/Documents/letter.txt"))
        {
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal("letter.txt", file.Content.Headers.ContentDisposition!.FileNameStar);
            Assert.Equal("Dear Madam", await file.Content.ReadAsStringAsync());
        }

        // A folder as ZIP: its contents below its name.
        using (var zip = await client.GetAsync($"/repositories/{id}/archives/{SecondId}/download?format=zip&path=home/me/Documents"))
        {
            Assert.Equal(HttpStatusCode.OK, zip.StatusCode);
            Assert.Equal("Documents.zip", zip.Content.Headers.ContentDisposition!.FileNameStar);
            using var archive = new ZipArchive(new MemoryStream(await zip.Content.ReadAsByteArrayAsync()));
            Assert.Equal(["Documents/", "Documents/letter.txt", "Documents/Photos/", "Documents/Photos/cat.jpg"], archive.Entries.Select(e => e.FullName));
            using var reader = new StreamReader(archive.GetEntry("Documents/Photos/cat.jpg")!.Open());
            Assert.Equal("meow", await reader.ReadToEndAsync());
        }

        // A selection as tar.gz.
        using (var tar = await client.GetAsync($"/repositories/{id}/archives/{SecondId}/download?format=tar.gz&path=home/me/Documents/letter.txt&path=home/me/Documents/Photos"))
        {
            Assert.Equal(HttpStatusCode.OK, tar.StatusCode);
            Assert.Equal("Documents.tar.gz", tar.Content.Headers.ContentDisposition!.FileNameStar);
            await using var gzip = new GZipStream(new MemoryStream(await tar.Content.ReadAsByteArrayAsync()), CompressionMode.Decompress);
            await using var reader = new TarReader(gzip);
            var names = new List<string>();
            while (await reader.GetNextEntryAsync() is { } entry)
            {
                names.Add(entry.Name);
            }

            Assert.Equal(["letter.txt", "Photos/", "Photos/cat.jpg"], names);
        }

        // Unknown files and other people's requests: nothing.
        using (var missing = await client.GetAsync($"/repositories/{id}/archives/{SecondId}/download?format=file&path=home/nothing.txt"))
        {
            Assert.Equal(HttpStatusCode.BadGateway, missing.StatusCode);
        }

        using (var climbing = await client.GetAsync($"/repositories/{id}/archives/{SecondId}/download?format=file&path=home/../etc/passwd"))
        {
            Assert.Equal(HttpStatusCode.NotFound, climbing.StatusCode);
        }

        using var anonymous = server.CreateClient(new() { AllowAutoRedirect = false });
        using (var refused = await anonymous.GetAsync($"/repositories/{id}/archives/{SecondId}/download?format=file&path=home/me/Documents/letter.txt"))
        {
            Assert.NotEqual(HttpStatusCode.OK, refused.StatusCode);
        }
    }

    [Fact]
    public async Task Pages_ShowTheArchive_AndTheSearch()
    {
        using var server = new TestServer();
        using var admin = await SignInTests.CompleteSetupAsync(server, twoFactor: false);
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);
        await Run.SendAsync(server, new IndexArchivesCommand());
        var german = new Browser(admin.Client, "de-DE");

        var repository = (await german.GetAsync($"/repositories/{id}")).Html;
        Assert.Contains($"repositories/{id}/archives/{SecondId}", repository, StringComparison.Ordinal);
        Assert.Contains("Dateien in allen Archiven suchen", WebUtility.HtmlDecode(repository));

        var folder = (await german.GetAsync($"/repositories/{id}/archives/{SecondId}?folder=home/me/Documents")).Text;
        Assert.Contains("letter.txt", folder);
        Assert.Contains("Ordner herunterladen (ZIP)", folder);

        var search = (await german.GetAsync($"/repositories/{id}/search?q=letter")).Text;
        Assert.Contains("home/me/Documents/letter.txt", search);
        Assert.Contains("laptop-2", search);
        Assert.Contains("laptop-1", search);
    }
}
