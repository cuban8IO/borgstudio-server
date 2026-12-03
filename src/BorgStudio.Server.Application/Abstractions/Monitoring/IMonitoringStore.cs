using BorgStudio.Server.Domain.Monitoring;

namespace BorgStudio.Server.Application.Abstractions.Monitoring;

/// <summary>The backup jobs apps report, and the problems the server found.</summary>
public interface IMonitoringStore
{
    /// <summary>The jobs of one repository, or of all (tracked, to update).</summary>
    Task<IReadOnlyList<ReportedJob>> GetJobsAsync(Guid? repositoryId, CancellationToken cancellationToken);

    void Add(ReportedJob job);

    void Remove(ReportedJob job);

    /// <summary>The problems still open (tracked, to update).</summary>
    Task<IReadOnlyList<Problem>> GetOpenProblemsAsync(CancellationToken cancellationToken);

    void Add(Problem problem);

    /// <summary>Deletes problems resolved before <paramref name="before"/>.</summary>
    Task PruneResolvedAsync(DateTimeOffset before, CancellationToken cancellationToken);

    /// <summary>
    /// When something was last backed up into each repository: a backup an app reported as working,
    /// or a connection after which the repository was bigger (any borg client).
    /// </summary>
    Task<IReadOnlyDictionary<Guid, DateTimeOffset>> GetLastBackupsAsync(CancellationToken cancellationToken);

    /// <summary>The latest backup report with a result (worked, warnings, failed) of each job or computer, since <paramref name="since"/>.</summary>
    Task<IReadOnlyList<Domain.Statistics.AppReport>> GetLatestBackupResultsAsync(DateTimeOffset since, CancellationToken cancellationToken);

    Task SaveChangesAsync(CancellationToken cancellationToken);
}
