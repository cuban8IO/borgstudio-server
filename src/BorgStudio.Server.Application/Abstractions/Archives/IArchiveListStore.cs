using BorgStudio.Server.Domain.Archives;

namespace BorgStudio.Server.Application.Abstractions.Archives;

/// <summary>
/// The archive lists (reported by apps or read by the server) and the stored repository keys;
/// all of it is removed with its repository.
/// </summary>
public interface IArchiveListStore
{
    Task<ArchiveListState?> GetStateAsync(Guid repositoryId, CancellationToken cancellationToken);

    /// <summary>The repository's archives, tracked for changes.</summary>
    Task<IReadOnlyList<ReportedArchive>> GetArchivesAsync(Guid repositoryId, CancellationToken cancellationToken);

    /// <summary>The repository's stored key, tracked; <c>null</c> if the server may not read it.</summary>
    Task<RepositoryKey?> GetKeyAsync(Guid repositoryId, CancellationToken cancellationToken);

    /// <summary>All stored keys (not tracked).</summary>
    Task<IReadOnlyList<RepositoryKey>> GetKeysAsync(CancellationToken cancellationToken);

    void Add(ArchiveListState state);

    void Add(ReportedArchive archive);

    void Add(RepositoryKey key);

    void Remove(ReportedArchive archive);

    void Remove(RepositoryKey key);

    Task SaveChangesAsync(CancellationToken cancellationToken);
}
