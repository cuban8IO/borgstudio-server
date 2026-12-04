namespace BorgStudio.Server.Application.Abstractions.Archives;

/// <summary>One item of an archive as <c>borg list --json-lines</c> gives it.</summary>
/// <param name="Path">borg's path, without a leading slash ("home/me/a.txt").</param>
/// <param name="Type">borg's type letter: '-' file, 'd' folder, 'l' symbolic link, 'h' hard link, …</param>
public sealed record ArchiveEntry(string Path, char Type, long Size, DateTimeOffset ModifiedAt, string? LinkTarget = null)
{
    public bool IsFolder => Type == 'd';
}

/// <summary>One item of a folder in an archive.</summary>
/// <param name="ModifiedAt"><c>null</c> for a folder borg did not store itself (a parent of what was backed up).</param>
public sealed record FolderEntry(string Name, string Path, char Type, long Size, DateTimeOffset? ModifiedAt, string? LinkTarget)
{
    public bool IsFolder => Type == 'd';
}

/// <summary>A path found by the search, and the archives (borg ids) that hold it in this version.</summary>
public sealed record ArchiveSearchHit(string Path, char Type, long Size, DateTimeOffset? ModifiedAt, IReadOnlyList<string> BorgIds);

/// <summary>
/// What the archives of a repository contain, for browsing and searching without asking borg each
/// time. Built by the server in the background (see <c>IndexArchivesCommand</c>); only kept while the
/// server has the repository's passphrase.
/// </summary>
public interface IArchiveIndex
{
    /// <summary>The archives (borg ids) whose contents are in the index.</summary>
    Task<IReadOnlySet<string>> IndexedAsync(Guid repositoryId, CancellationToken cancellationToken);

    /// <summary>Adds an archive's contents; <paramref name="progress"/> counts the items read.</summary>
    Task AddAsync(
        Guid repositoryId,
        string borgId,
        DateTimeOffset start,
        IAsyncEnumerable<ArchiveEntry> entries,
        IProgress<long>? progress,
        CancellationToken cancellationToken);

    /// <summary>Forgets the archives not in <paramref name="keep"/> (deleted ones) and what only they held.</summary>
    Task KeepOnlyAsync(Guid repositoryId, IReadOnlyCollection<string> keep, CancellationToken cancellationToken);

    /// <summary>The items in <paramref name="folder"/> ("" for the top); <c>null</c> if the archive is not in the index.</summary>
    Task<IReadOnlyList<FolderEntry>?> ListAsync(Guid repositoryId, string borgId, string folder, CancellationToken cancellationToken);

    /// <summary>
    /// Every item of an archive, ordered by path (nothing if the archive is not in the index): for an app
    /// that keeps the whole contents (see <see cref="IndexedAsync"/> first).
    /// </summary>
    IAsyncEnumerable<FolderEntry> EntriesAsync(Guid repositoryId, string borgId, CancellationToken cancellationToken);

    /// <summary>Items whose name contains <paramref name="term"/> – in one archive, or in all (<paramref name="borgId"/> <c>null</c>).</summary>
    Task<IReadOnlyList<ArchiveSearchHit>> SearchAsync(Guid repositoryId, string term, string? borgId, int limit, CancellationToken cancellationToken);

    /// <summary>The repositories that have an index.</summary>
    IReadOnlyList<Guid> Repositories();

    /// <summary>Deletes the repository's index.</summary>
    void Delete(Guid repositoryId);
}
