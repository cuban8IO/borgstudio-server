using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;

using BorgStudio.Server.Application.Abstractions.Accounts;
using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Abstractions.Storage;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Storage;

using Microsoft.Extensions.Logging;

namespace BorgStudio.Server.Application.Archives;

/// <summary>
/// Which archives wait for their contents to be indexed, how far the current one is, and the wake-up
/// for the background worker (singleton). An archive someone opens goes first.
/// </summary>
public sealed class ArchiveIndexing
{
    private readonly ConcurrentQueue<(Guid Repository, string BorgId)> requested = new();
    private readonly ConcurrentDictionary<(Guid Repository, string BorgId), long> progress = new();
    private readonly SemaphoreSlim wake = new(0);

    /// <summary>Someone wants this archive's contents now.</summary>
    public void Request(Guid repositoryId, string borgId)
    {
        requested.Enqueue((repositoryId, borgId.ToLowerInvariant()));
        Wake();
    }

    /// <summary>New archives may be there (the server read a repository).</summary>
    public void Wake()
    {
        if (wake.CurrentCount == 0)
        {
            wake.Release();
        }
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => wake.WaitAsync(timeout, cancellationToken);

    /// <summary>Items read so far of an archive being indexed; <c>null</c> if it is not being indexed now.</summary>
    public long? ProgressOf(Guid repositoryId, string borgId) =>
        progress.TryGetValue((repositoryId, borgId.ToLowerInvariant()), out var items) ? items : null;

    internal bool TryTakeRequest(out (Guid Repository, string BorgId) request) => requested.TryDequeue(out request);

    internal void Report(Guid repositoryId, string borgId, long? items)
    {
        if (items is { } count)
        {
            progress[(repositoryId, borgId.ToLowerInvariant())] = count;
        }
        else
        {
            progress.TryRemove((repositoryId, borgId.ToLowerInvariant()), out _);
        }
    }
}

/// <summary>Who may see what is inside a repository's archives, and the server's way into them.</summary>
internal sealed class ArchiveAccess(StorageContext storage, IArchiveListStore archives, IRepositoryKeyProtector protector)
{
    /// <summary>Owners, administrators and shares with full access – not "append only".</summary>
    public static bool CanReadContents(AccountInfo acting, BackupRepository repository) =>
        StorageContext.CanManage(acting, repository) || repository.AccessFor(acting.Id) == RepositoryAccess.Full;

    /// <summary>The repository if the user may look inside it (and the server can); <c>null</c> otherwise.</summary>
    public async Task<BackupRepository?> RepositoryAsync(string actingUserId, Guid repositoryId, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(actingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(repositoryId, cancellationToken);
        return repository is null || repository.IsDeleted || !CanReadContents(acting, repository)
            || await archives.GetKeyAsync(repository.Id, cancellationToken) is null
            ? null
            : repository;
    }

    /// <summary>Where borg finds the repository and what opens it; <c>null</c> without a (readable) stored passphrase.</summary>
    public async Task<(BorgTarget Target, BorgSecrets Secrets)?> SourceAsync(BackupRepository repository, CancellationToken cancellationToken)
    {
        if (await archives.GetKeyAsync(repository.Id, cancellationToken) is not { } key
            || protector.Unprotect(key.ProtectedPassphrase) is not { } passphrase)
        {
            return null;
        }

        string? keyFile = null;
        if (key.ProtectedKeyFile is { } protectedKeyFile && (keyFile = protector.Unprotect(protectedKeyFile)) is null)
        {
            return null;
        }

        var datastore = await storage.Store.FindDatastoreAsync(repository.DatastoreId, cancellationToken)
            ?? throw new InvalidOperationException("The repository's datastore does not exist.");
        var target = datastore.IsExternal
            ? new BorgTarget(repository.Id, repository.RelativePath, RemoteTarget.Of(datastore))
            : new BorgTarget(repository.Id, StorageContext.LocationOf(datastore, repository.RelativePath));
        return (target, new BorgSecrets(passphrase, keyFile));
    }
}

/// <summary>
/// Brings the content indexes up to date (the background worker): archives someone asked for first,
/// then the others that are not indexed yet, oldest first; deleted archives leave the index, and the
/// index of a repository the server may no longer read is deleted.
/// </summary>
public sealed record IndexArchivesCommand : ICommand;

internal sealed class IndexArchivesCommandHandler(
    StorageContext storage,
    IArchiveListStore archives,
    IArchiveIndex index,
    IBorgReader borg,
    ArchiveAccess access,
    ArchiveIndexing indexing,
    ILogger<IndexArchivesCommandHandler> logger) : ICommandHandler<IndexArchivesCommand>
{
    public async Task HandleAsync(IndexArchivesCommand command, CancellationToken cancellationToken)
    {
        var keys = (await archives.GetKeysAsync(cancellationToken)).Select(k => k.RepositoryId).ToHashSet();
        foreach (var gone in index.Repositories().Where(id => !keys.Contains(id)))
        {
            index.Delete(gone);
        }

        if (!borg.IsAvailable)
        {
            return;
        }

        // Requests first (an archive opened in the browser), then everything else.
        while (indexing.TryTakeRequest(out var request))
        {
            await IndexAsync(request.Repository, request.BorgId, cancellationToken);
        }

        foreach (var repositoryId in keys)
        {
            var listed = await archives.GetArchivesAsync(repositoryId, cancellationToken);
            await index.KeepOnlyAsync(repositoryId, [.. listed.Select(a => a.BorgId)], cancellationToken);
            var indexed = await index.IndexedAsync(repositoryId, cancellationToken);
            foreach (var archive in listed.Where(a => !indexed.Contains(a.BorgId)).OrderBy(a => a.Start))
            {
                while (indexing.TryTakeRequest(out var request))
                {
                    await IndexAsync(request.Repository, request.BorgId, cancellationToken);
                }

                await IndexAsync(repositoryId, archive.BorgId, cancellationToken);
            }
        }
    }

    private async Task IndexAsync(Guid repositoryId, string borgId, CancellationToken cancellationToken)
    {
        var repository = await storage.Store.FindRepositoryAsync(repositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || repository.IsMoving
            || (await index.IndexedAsync(repositoryId, cancellationToken)).Contains(borgId))
        {
            return;
        }

        var archive = (await archives.GetArchivesAsync(repositoryId, cancellationToken))
            .FirstOrDefault(a => string.Equals(a.BorgId, borgId, StringComparison.OrdinalIgnoreCase));
        if (archive is null || await access.SourceAsync(repository, cancellationToken) is not { } source)
        {
            return;
        }

        indexing.Report(repositoryId, borgId, 0);
        try
        {
            var progress = new Progress<long>(items => indexing.Report(repositoryId, borgId, items));
            await index.AddAsync(repositoryId, archive.BorgId, archive.Start,
                borg.ListContentsAsync(source.Target, source.Secrets, archive.Name, cancellationToken), progress, cancellationToken);
            logger.LogInformation("Indexed archive {Archive} of repository {Name}.", archive.Name, repository.Name);
        }
        catch (BorgReadException exception)
        {
            logger.LogWarning("Indexing archive {Archive} of repository {Name} failed: {Problem} {Message}",
                archive.Name, repository.Name, exception.Result.Problem, exception.Result.Message);
        }
        finally
        {
            indexing.Report(repositoryId, borgId, null);
        }
    }
}

/// <summary>A folder of an archive, for the archive's page.</summary>
/// <param name="Entries"><c>null</c> while the archive's contents are not indexed yet.</param>
/// <param name="IndexingItems">Items read so far while the archive is being indexed right now.</param>
public sealed record ArchiveFolder(
    Guid RepositoryId,
    string RepositoryName,
    string BorgId,
    string ArchiveName,
    DateTimeOffset Start,
    string Folder,
    IReadOnlyList<FolderEntry>? Entries,
    long? IndexingItems);

/// <summary>
/// What is in <see cref="Folder"/> of an archive; <c>null</c> if the user may not look inside the
/// repository (only owners, administrators and full shares) or the server cannot read it. An archive
/// not indexed yet is put first in line.
/// </summary>
public sealed record GetArchiveFolderQuery([property: Required] string ActingUserId, Guid RepositoryId, string BorgId, string Folder)
    : IQuery<ArchiveFolder?>;

internal sealed class GetArchiveFolderQueryHandler(
    StorageContext storage,
    IArchiveListStore archives,
    IArchiveIndex index,
    ArchiveAccess access,
    ArchiveIndexing indexing) : IQueryHandler<GetArchiveFolderQuery, ArchiveFolder?>
{
    public async Task<ArchiveFolder?> HandleAsync(GetArchiveFolderQuery query, CancellationToken cancellationToken)
    {
        if (await access.RepositoryAsync(query.ActingUserId, query.RepositoryId, cancellationToken) is not { } repository)
        {
            return null;
        }

        var archive = (await archives.GetArchivesAsync(repository.Id, cancellationToken))
            .FirstOrDefault(a => string.Equals(a.BorgId, query.BorgId, StringComparison.OrdinalIgnoreCase));
        if (archive is null)
        {
            return null;
        }

        var users = await storage.UsersByIdAsync(cancellationToken);
        var folder = query.Folder.Trim('/');
        var entries = await index.ListAsync(repository.Id, archive.BorgId, folder, cancellationToken);
        if (entries is null && indexing.ProgressOf(repository.Id, archive.BorgId) is null)
        {
            indexing.Request(repository.Id, archive.BorgId);
        }

        return new ArchiveFolder(
            repository.Id,
            $"{RepositoryViews.OwnerName(repository, users)}/{repository.Name}",
            archive.BorgId,
            archive.Name,
            archive.Start,
            folder,
            entries,
            indexing.ProgressOf(repository.Id, archive.BorgId));
    }
}

/// <summary>All items of an archive, for an app that keeps the whole contents.</summary>
/// <param name="Entries"><c>null</c> while the archive's contents are not indexed yet.</param>
/// <param name="IndexingItems">Items read so far while the archive is being indexed right now.</param>
public sealed record ArchiveEntries(string ArchiveName, IAsyncEnumerable<FolderEntry>? Entries, long? IndexingItems);

/// <summary>
/// Every item of an archive; <c>null</c> if the user may not look inside the repository or the archive
/// is unknown. An archive not indexed yet is put first in line.
/// </summary>
public sealed record GetArchiveEntriesQuery([property: Required] string ActingUserId, Guid RepositoryId, string BorgId) : IQuery<ArchiveEntries?>;

internal sealed class GetArchiveEntriesQueryHandler(
    IArchiveListStore archives,
    IArchiveIndex index,
    ArchiveAccess access,
    ArchiveIndexing indexing) : IQueryHandler<GetArchiveEntriesQuery, ArchiveEntries?>
{
    public async Task<ArchiveEntries?> HandleAsync(GetArchiveEntriesQuery query, CancellationToken cancellationToken)
    {
        if (await access.RepositoryAsync(query.ActingUserId, query.RepositoryId, cancellationToken) is not { } repository)
        {
            return null;
        }

        var archive = (await archives.GetArchivesAsync(repository.Id, cancellationToken))
            .FirstOrDefault(a => string.Equals(a.BorgId, query.BorgId, StringComparison.OrdinalIgnoreCase));
        if (archive is null)
        {
            return null;
        }

        if ((await index.IndexedAsync(repository.Id, cancellationToken)).Contains(archive.BorgId))
        {
            return new ArchiveEntries(archive.Name, index.EntriesAsync(repository.Id, archive.BorgId, cancellationToken), null);
        }

        if (indexing.ProgressOf(repository.Id, archive.BorgId) is null)
        {
            indexing.Request(repository.Id, archive.BorgId);
        }

        return new ArchiveEntries(archive.Name, null, indexing.ProgressOf(repository.Id, archive.BorgId));
    }
}

/// <summary>A search hit with the names of the archives that hold it (newest first).</summary>
public sealed record ContentSearchHit(string Path, char Type, long Size, DateTimeOffset? ModifiedAt, IReadOnlyList<(string BorgId, string Name)> Archives);

/// <param name="Indexed">How many of the repository's archives are indexed (the search only knows those).</param>
public sealed record ContentSearch(string RepositoryName, int Indexed, int Archives, IReadOnlyList<ContentSearchHit> Hits, bool More);

/// <summary>
/// Finds items by name in a repository's archives (all, or one): <c>null</c> if the user may not look
/// inside the repository.
/// </summary>
public sealed record SearchArchiveContentsQuery([property: Required] string ActingUserId, Guid RepositoryId, string Term, string? BorgId = null)
    : IQuery<ContentSearch?>;

internal sealed class SearchArchiveContentsQueryHandler(
    StorageContext storage,
    IArchiveListStore archives,
    IArchiveIndex index,
    ArchiveAccess access) : IQueryHandler<SearchArchiveContentsQuery, ContentSearch?>
{
    public const int Limit = 500;

    public async Task<ContentSearch?> HandleAsync(SearchArchiveContentsQuery query, CancellationToken cancellationToken)
    {
        if (await access.RepositoryAsync(query.ActingUserId, query.RepositoryId, cancellationToken) is not { } repository)
        {
            return null;
        }

        var listed = (await archives.GetArchivesAsync(repository.Id, cancellationToken))
            .ToDictionary(a => a.BorgId, StringComparer.OrdinalIgnoreCase);
        var indexed = await index.IndexedAsync(repository.Id, cancellationToken);
        var hits = await index.SearchAsync(repository.Id, query.Term, query.BorgId, Limit + 1, cancellationToken);
        var users = await storage.UsersByIdAsync(cancellationToken);
        return new ContentSearch(
            $"{RepositoryViews.OwnerName(repository, users)}/{repository.Name}",
            indexed.Count(listed.ContainsKey),
            listed.Count,
            [.. hits.Take(Limit).Select(h => new ContentSearchHit(h.Path, h.Type, h.Size, h.ModifiedAt,
                [.. h.BorgIds.Where(listed.ContainsKey).Select(id => listed[id]).OrderByDescending(a => a.Start).Select(a => (a.BorgId, a.Name))]))
                .Where(h => h.Archives.Count > 0)],
            hits.Count > Limit);
    }
}

/// <summary>What a download reads from: the archive by its current name, and the server's way into the repository.</summary>
public sealed record ArchiveSource(BorgTarget Target, BorgSecrets Secrets, string ArchiveName);

/// <summary>
/// The way into an archive for a download; <c>null</c> if the user may not look inside the repository
/// or the server cannot read it.
/// </summary>
public sealed record GetArchiveSourceQuery([property: Required] string ActingUserId, Guid RepositoryId, string BorgId) : IQuery<ArchiveSource?>;

internal sealed class GetArchiveSourceQueryHandler(IArchiveListStore archives, ArchiveAccess access)
    : IQueryHandler<GetArchiveSourceQuery, ArchiveSource?>
{
    public async Task<ArchiveSource?> HandleAsync(GetArchiveSourceQuery query, CancellationToken cancellationToken)
    {
        if (await access.RepositoryAsync(query.ActingUserId, query.RepositoryId, cancellationToken) is not { } repository)
        {
            return null;
        }

        var archive = (await archives.GetArchivesAsync(repository.Id, cancellationToken))
            .FirstOrDefault(a => string.Equals(a.BorgId, query.BorgId, StringComparison.OrdinalIgnoreCase));
        return archive is not null && await access.SourceAsync(repository, cancellationToken) is { } source
            ? new ArchiveSource(source.Target, source.Secrets, archive.Name)
            : null;
    }
}

/// <summary>Whether a user may look inside a repository's archives (for links and buttons).</summary>
public sealed record CanReadArchiveContentsQuery([property: Required] string ActingUserId, Guid RepositoryId) : IQuery<bool>;

internal sealed class CanReadArchiveContentsQueryHandler(ArchiveAccess access) : IQueryHandler<CanReadArchiveContentsQuery, bool>
{
    public async Task<bool> HandleAsync(CanReadArchiveContentsQuery query, CancellationToken cancellationToken) =>
        await access.RepositoryAsync(query.ActingUserId, query.RepositoryId, cancellationToken) is not null;
}
