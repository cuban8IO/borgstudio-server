using BorgStudio.Server.Domain.Archives;

namespace BorgStudio.Server.Application.Abstractions.Archives;

/// <summary>The archive lists the apps reported (they are removed with their repository).</summary>
public interface IArchiveListStore
{
    Task<ArchiveListState?> GetStateAsync(Guid repositoryId, CancellationToken cancellationToken);

    /// <summary>The repository's archives, tracked for changes.</summary>
    Task<IReadOnlyList<ReportedArchive>> GetArchivesAsync(Guid repositoryId, CancellationToken cancellationToken);

    void Add(ArchiveListState state);

    void Add(ReportedArchive archive);

    void Remove(ReportedArchive archive);

    Task SaveChangesAsync(CancellationToken cancellationToken);
}
