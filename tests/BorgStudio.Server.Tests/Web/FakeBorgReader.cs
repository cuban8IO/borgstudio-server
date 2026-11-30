using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Domain.Archives;

namespace BorgStudio.Server.Tests.Web;

/// <summary>The server's borg without borg: repositories with a passphrase (and optionally a key) and their archives.</summary>
public sealed class FakeBorgReader : IBorgReader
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

    private sealed record Repository(string Passphrase, string? KeyFile, IReadOnlyList<ArchiveFacts> Archives);
}
