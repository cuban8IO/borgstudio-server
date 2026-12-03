using System.ComponentModel.DataAnnotations;

using BorgStudio.Server.Application.Abstractions.Accounts;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Abstractions.Monitoring;
using BorgStudio.Server.Application.Notifications;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Domain.Monitoring;
using BorgStudio.Server.Domain.Statistics;

namespace BorgStudio.Server.Application.Monitoring;

/// <summary>A backup job as the app describes it.</summary>
/// <param name="Id">The app's id of the job.</param>
/// <param name="NextRunAt">Its next scheduled time; <c>null</c>: started by hand only.</param>
/// <param name="OverdueDays">Tell when it has not backed up for this many days; 0: never.</param>
public sealed record JobFacts(string Id, string Name, DateTimeOffset? NextRunAt, int OverdueDays)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(Id) && Id.Length <= ReportedJob.MaxJobIdLength
        && !string.IsNullOrWhiteSpace(Name)
        && OverdueDays is >= 0 and <= ReportedJob.MaxOverdueDays;
}

internal static class JobReporting
{
    public const int MaxJobsPerReport = 100;

    /// <summary>
    /// The job of this computer, added when new and updated with what the app says – after
    /// <paramref name="first"/> (a run's result first: it decides whether a scheduled time was met).
    /// </summary>
    public static async Task<ReportedJob> UpsertAsync(
        IMonitoringStore monitoring, Guid repositoryId, string userId, Guid? deviceId, string by, JobFacts facts, DateTimeOffset now,
        CancellationToken cancellationToken, Action<ReportedJob>? first = null)
    {
        var job = (await monitoring.GetJobsAsync(repositoryId, cancellationToken))
            .FirstOrDefault(j => j.UserId == userId && j.DeviceId == deviceId && j.JobId == facts.Id);
        if (job is null)
        {
            job = ReportedJob.Create(repositoryId, userId, deviceId, by, facts.Id, now);
            monitoring.Add(job);
        }

        first?.Invoke(job);
        job.Update(facts.Name.Trim(), facts.NextRunAt, facts.OverdueDays, by, now);
        return job;
    }
}

/// <summary>
/// An app tells which of its backup jobs write into the repository (all of them, from this
/// computer): the server watches their schedules. Jobs it no longer lists are forgotten.
/// </summary>
public sealed record ReportJobsCommand(
    [property: Required] string UserId,
    Guid? DeviceId,
    string By,
    Guid RepositoryId,
    IReadOnlyList<JobFacts> Jobs) : ICommand<AccountResult>;

internal sealed class ReportJobsCommandHandler(StorageContext storage, IMonitoringStore monitoring) : ICommandHandler<ReportJobsCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(ReportJobsCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.UserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || repository.AccessFor(acting.Id) is null)
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        var now = storage.Now;
        var listed = command.Jobs.Where(j => j.IsValid).DistinctBy(j => j.Id).Take(JobReporting.MaxJobsPerReport).ToList();
        foreach (var facts in listed)
        {
            await JobReporting.UpsertAsync(monitoring, repository.Id, acting.Id, command.DeviceId, command.By, facts, now, cancellationToken);
        }

        var ids = listed.Select(j => j.Id).ToHashSet();
        foreach (var gone in (await monitoring.GetJobsAsync(repository.Id, cancellationToken))
            .Where(j => j.UserId == acting.Id && j.DeviceId == command.DeviceId && !ids.Contains(j.JobId)))
        {
            monitoring.Remove(gone);
        }

        await monitoring.SaveChangesAsync(cancellationToken);
        return AccountResult.Success;
    }
}

/// <summary>A problem as the web interface shows it.</summary>
public sealed record ProblemInfo(Guid Id, ProblemKind Kind, ProblemFacts Facts, DateTimeOffset OpenedAt);

/// <summary>
/// The open problems the user may see (of one repository, or all): administrators all of them,
/// others those of their repositories, of their own computers and of their own quota.
/// </summary>
public sealed record GetProblemsQuery([property: Required] string ActingUserId, Guid? RepositoryId = null) : IQuery<IReadOnlyList<ProblemInfo>>;

internal sealed class GetProblemsQueryHandler(StorageContext storage, IMonitoringStore monitoring) : IQueryHandler<GetProblemsQuery, IReadOnlyList<ProblemInfo>>
{
    public async Task<IReadOnlyList<ProblemInfo>> HandleAsync(GetProblemsQuery query, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(query.ActingUserId, cancellationToken);
        var repositories = (await storage.Store.GetRepositoriesAsync(cancellationToken)).Where(r => !r.IsDeleted).ToDictionary(r => r.Id);
        bool Visible(Problem problem)
        {
            if (query.RepositoryId is { } only && problem.RepositoryId != only)
            {
                return false;
            }

            if (acting.IsAdministrator)
            {
                return true;
            }

            return problem.Kind switch
            {
                ProblemKind.DatastoreStorage => false,
                ProblemKind.UserStorage => problem.Facts.UserId == acting.Id,
                _ => problem.RepositoryId is { } id && repositories.TryGetValue(id, out var repository)
                    && (StorageContext.CanManage(acting, repository)
                        || (problem.Facts.UserId == acting.Id && repository.AccessFor(acting.Id) is not null)),
            };
        }

        return [.. (await monitoring.GetOpenProblemsAsync(cancellationToken))
            .Where(Visible)
            .OrderBy(p => p.OpenedAt)
            .Select(p => new ProblemInfo(p.Id, p.Kind, p.Facts, p.OpenedAt))];
    }
}

/// <summary>A job of an app, as the repository's page lists it.</summary>
public sealed record ReportedJobInfo(
    string Device,
    string UserName,
    string Name,
    DateTimeOffset? NextRunAt,
    int OverdueDays,
    DateTimeOffset? LastRunAt,
    AppReportOutcome? LastOutcome,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset UpdatedAt,
    bool Overdue);

/// <summary>How the server watches a repository's backups.</summary>
/// <param name="LastBackupAt">The last backup by any client.</param>
public sealed record RepositoryMonitoring(
    bool CanManage,
    int ToleranceHours,
    int? AlertAfterDays,
    DateTimeOffset? LastBackupAt,
    IReadOnlyList<ReportedJobInfo> Jobs);

public sealed record GetRepositoryMonitoringQuery([property: Required] string ActingUserId, Guid RepositoryId) : IQuery<RepositoryMonitoring?>;

internal sealed class GetRepositoryMonitoringQueryHandler(StorageContext storage, IMonitoringStore monitoring)
    : IQueryHandler<GetRepositoryMonitoringQuery, RepositoryMonitoring?>
{
    public async Task<RepositoryMonitoring?> HandleAsync(GetRepositoryMonitoringQuery query, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(query.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(query.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !StorageContext.CanSee(acting, repository))
        {
            return null;
        }

        var users = await storage.UsersByIdAsync(cancellationToken);
        var now = storage.Now;
        var jobs = (await monitoring.GetJobsAsync(repository.Id, cancellationToken))
            .OrderBy(j => j.By, StringComparer.OrdinalIgnoreCase)
            .ThenBy(j => j.Name, StringComparer.OrdinalIgnoreCase)
            .Select(j => new ReportedJobInfo(
                j.By,
                users.TryGetValue(j.UserId, out var user) ? user.UserName : "?",
                j.Name,
                j.NextRunAt,
                j.OverdueDays,
                j.LastRunAt,
                j.LastOutcome,
                j.LastSuccessAt,
                j.UpdatedAt,
                j.OverdueAt(now, repository.OverdueTolerance) is not null))
            .ToList();
        var lastBackups = await monitoring.GetLastBackupsAsync(cancellationToken);
        return new RepositoryMonitoring(
            StorageContext.CanManage(acting, repository),
            (int)repository.OverdueTolerance.TotalHours,
            repository.AlertAfterDays,
            lastBackups.TryGetValue(repository.Id, out var last) ? last : null,
            jobs);
    }
}

/// <summary>How late backups into the repository may be, and after how many days without any to tell (<c>null</c>: never).</summary>
public sealed record SetRepositoryMonitoringCommand(
    [property: Required] string ActingUserId, Guid RepositoryId, int ToleranceHours, int? AlertAfterDays) : ICommand<AccountResult>;

internal sealed class SetRepositoryMonitoringCommandHandler(StorageContext storage, INotificationTexts texts)
    : ICommandHandler<SetRepositoryMonitoringCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(SetRepositoryMonitoringCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var repository = await storage.RequireManagedAsync(acting, command.RepositoryId, cancellationToken);
        if (command.ToleranceHours is < 1 or > Domain.Storage.BackupRepository.MaxOverdueToleranceHours
            || command.AlertAfterDays is < 1 or > Domain.Storage.BackupRepository.MaxAlertAfterDays)
        {
            return AccountResult.Failed(texts.MonitoringOutOfRange);
        }

        repository.SetMonitoring(command.ToleranceHours, command.AlertAfterDays);
        await storage.Store.SaveChangesAsync(cancellationToken);
        return AccountResult.Success;
    }
}
