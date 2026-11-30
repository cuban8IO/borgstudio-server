using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Maintenance;
using BorgStudio.Server.Application.Maintenance;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Maintenance;

namespace BorgStudio.Server.Tests.Web;

/// <summary>The server's borg without borg: repositories with a passphrase (and optionally a key) and their archives.</summary>
public sealed class FakeBorgReader : IBorgReader, IBorgMaintenance
{
    private readonly Dictionary<Guid, Repository> repositories = [];

    public bool IsAvailable { get; set; } = true;

    /// <summary>What borg was asked: "list" or "info N", per repository.</summary>
    public List<(Guid Repository, string Command)> Calls { get; } = [];

    /// <summary>A repository with this passphrase (and keyfile key, if given) and these archives, newest first or not.</summary>
    public void Add(Guid repositoryId, string passphrase, IEnumerable<ArchiveFacts> archives, string? keyFile = null) =>
        repositories[repositoryId] = new Repository(passphrase, keyFile, [.. archives]);

    public void SetArchives(Guid repositoryId, IEnumerable<ArchiveFacts> archives) =>
        repositories[repositoryId] = repositories[repositoryId] with { Archives = [.. archives] };

    public Task<BorgReadResult> ListAsync(BorgTarget target, BorgSecrets secrets, CancellationToken cancellationToken)
    {
        Calls.Add((target.RepositoryId, "list"));
        return Task.FromResult(Open(target, secrets) is { } repository
            ? new BorgReadResult([.. repository.Archives.Select(a => a with { DurationSeconds = null, OriginalBytes = null, CompressedBytes = null, Files = null })
                .OrderByDescending(a => a.Start)])
            : Problem(target, secrets));
    }

    public Task<BorgReadResult> DetailsAsync(BorgTarget target, BorgSecrets secrets, int last, CancellationToken cancellationToken)
    {
        Calls.Add((target.RepositoryId, $"info {last}"));
        return Task.FromResult(Open(target, secrets) is { } repository
            ? new BorgReadResult([.. repository.Archives.OrderByDescending(a => a.Start).Take(last)])
            : Problem(target, secrets));
    }

    private Repository? Open(BorgTarget target, BorgSecrets secrets) =>
        repositories.TryGetValue(target.RepositoryId, out var repository)
        && repository.Passphrase == secrets.Passphrase
        && (repository.KeyFile is null || repository.KeyFile.Trim() == secrets.KeyFile?.Trim())
            ? repository
            : null;

    private BorgReadResult Problem(BorgTarget target, BorgSecrets secrets) => !repositories.TryGetValue(target.RepositoryId, out var repository)
        ? BorgReadResult.Failed(BorgReadProblem.NotARepository, "Repository does not exist.")
        : repository.KeyFile is not null && secrets.KeyFile is null
            ? BorgReadResult.Failed(BorgReadProblem.KeyMissing, "No key file for repository found.")
            : BorgReadResult.Failed(BorgReadProblem.WrongPassphrase, "passphrase supplied in BORG_PASSPHRASE is incorrect.");

    // --- Contents ---

    private readonly Dictionary<(Guid Repository, string Archive), List<(ArchiveEntry Entry, byte[] Content)>> contents = [];

    /// <summary>Archives whose listing fails (as when it was deleted meanwhile).</summary>
    public HashSet<string> BrokenArchives { get; } = [];

    /// <summary>Puts files (with their content) and folders into an archive, by its name.</summary>
    public void SetContents(Guid repositoryId, string archive, params (string Path, string? Content)[] items) =>
        contents[(repositoryId, archive)] = [.. items.Select(i => (
            new ArchiveEntry(i.Path, i.Content is null ? 'd' : '-', i.Content?.Length ?? 0, new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero)),
            System.Text.Encoding.UTF8.GetBytes(i.Content ?? string.Empty)))];

    public async IAsyncEnumerable<ArchiveEntry> ListContentsAsync(
        BorgTarget target, BorgSecrets secrets, string archive, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Calls.Add((target.RepositoryId, $"list {archive}"));
        if (Open(target, secrets) is null || BrokenArchives.Contains(archive))
        {
            throw new BorgReadException(BorgReadResult.Failed(BorgReadProblem.Other, $"Archive {archive} does not exist."));
        }

        foreach (var (entry, _) in contents.GetValueOrDefault((target.RepositoryId, archive)) ?? [])
        {
            await Task.Yield();
            yield return entry;
        }
    }

    public async Task WriteFileAsync(BorgTarget target, BorgSecrets secrets, string archive, string path, Stream output, CancellationToken cancellationToken)
    {
        var item = Items(target, secrets, archive).FirstOrDefault(i => i.Entry.Path == path && !i.Entry.IsFolder);
        if (item.Entry is null)
        {
            throw new BorgReadException(BorgReadResult.Failed(BorgReadProblem.Other, $"{path}: not found"));
        }

        await output.WriteAsync(item.Content, cancellationToken);
    }

    public async Task WriteTarAsync(
        BorgTarget target,
        BorgSecrets secrets,
        string archive,
        IReadOnlyList<string> paths,
        int stripComponents,
        bool gzip,
        Stream output,
        CancellationToken cancellationToken)
    {
        var chosen = Items(target, secrets, archive)
            .Where(i => paths.Count == 0 || paths.Any(p => i.Entry.Path == p || i.Entry.Path.StartsWith(p + "/", StringComparison.Ordinal)))
            .ToList();
        await using var compressed = gzip ? new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true) : null;
        await using (var tar = new System.Formats.Tar.TarWriter(compressed ?? output, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (entry, content) in chosen)
            {
                var name = string.Join('/', entry.Path.Split('/').Skip(stripComponents));
                if (name.Length == 0)
                {
                    continue;
                }

                var item = new System.Formats.Tar.PaxTarEntry(
                    entry.IsFolder ? System.Formats.Tar.TarEntryType.Directory : System.Formats.Tar.TarEntryType.RegularFile, entry.IsFolder ? name + "/" : name)
                {
                    ModificationTime = entry.ModifiedAt,
                };
                if (!entry.IsFolder)
                {
                    item.DataStream = new MemoryStream(content);
                }
                await tar.WriteEntryAsync(item, cancellationToken);
            }
        }
    }

    private List<(ArchiveEntry Entry, byte[] Content)> Items(BorgTarget target, BorgSecrets secrets, string archive) =>
        Open(target, secrets) is null
            ? throw new BorgReadException(BorgReadResult.Failed(BorgReadProblem.WrongPassphrase, "passphrase is incorrect."))
            : contents.GetValueOrDefault((target.RepositoryId, archive)) ?? [];

    // --- Maintenance ---

    /// <summary>Problems the next checks find (none: the repository is fine).</summary>
    public List<string> CheckProblems { get; } = [];

    /// <summary>While set, a check waits for it (to see what happens while maintenance runs).</summary>
    public TaskCompletionSource? HoldCheck { get; set; }

    /// <summary>What compact frees.</summary>
    public long Freed { get; set; } = 1_500_000;

    public async Task<BorgCheckResult> CheckAsync(
        BorgTarget target, BorgSecrets secrets, bool verifyData, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        Calls.Add((target.RepositoryId, verifyData ? "check --verify-data" : "check"));
        Items(target, secrets, string.Empty);
        progress?.Report(0.5);
        if (HoldCheck is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken);
        }

        return new BorgCheckResult(CheckProblems.Count == 0, [.. CheckProblems]);
    }

    public Task<IReadOnlyList<string>> PruneAsync(BorgTarget target, BorgSecrets secrets, PruneRule rule, CancellationToken cancellationToken)
    {
        Calls.Add((target.RepositoryId, $"prune {rule.Glob}"));
        var repository = Open(target, secrets) ?? throw new BorgReadException(BorgReadResult.Failed(BorgReadProblem.WrongPassphrase, "wrong"));
        var plan = PrunePlanner.Plan(repository.Archives.Select(a => (a.BorgId, a.Name, a.Start)), [rule]);
        var pruned = plan.Where(d => d.Concerned && !d.Keep).Select(d => d.Name).ToList();
        repositories[target.RepositoryId] = repository with { Archives = [.. repository.Archives.Where(a => !pruned.Contains(a.Name))] };
        return Task.FromResult<IReadOnlyList<string>>(pruned);
    }

    public Task DeleteAsync(BorgTarget target, BorgSecrets secrets, IReadOnlyList<string> archives, CancellationToken cancellationToken)
    {
        Calls.Add((target.RepositoryId, $"delete {string.Join(' ', archives)}"));
        var repository = Open(target, secrets) ?? throw new BorgReadException(BorgReadResult.Failed(BorgReadProblem.WrongPassphrase, "wrong"));
        repositories[target.RepositoryId] = repository with { Archives = [.. repository.Archives.Where(a => !archives.Contains(a.Name))] };
        return Task.CompletedTask;
    }

    public Task<long?> CompactAsync(BorgTarget target, BorgSecrets secrets, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        Calls.Add((target.RepositoryId, "compact"));
        return Task.FromResult<long?>(Freed);
    }

    private sealed record Repository(string Passphrase, string? KeyFile, IReadOnlyList<ArchiveFacts> Archives);
}
