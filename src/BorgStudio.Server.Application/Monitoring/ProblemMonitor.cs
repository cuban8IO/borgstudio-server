using BorgStudio.Server.Application.Abstractions.Accounts;
using BorgStudio.Server.Application.Abstractions.Maintenance;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Abstractions.Monitoring;
using BorgStudio.Server.Application.Abstractions.Notifications;
using BorgStudio.Server.Application.Abstractions.Settings;
using BorgStudio.Server.Application.Abstractions.Statistics;
using BorgStudio.Server.Application.Abstractions.Storage;
using BorgStudio.Server.Application.Notifications;
using BorgStudio.Server.Application.Statistics;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Domain.Maintenance;
using BorgStudio.Server.Domain.Monitoring;
using BorgStudio.Server.Domain.Statistics;
using BorgStudio.Server.Domain.Storage;

using Microsoft.Extensions.Logging;

namespace BorgStudio.Server.Application.Monitoring;

/// <summary>
/// Looks for problems (every minute, from the background worker): opens and tells new ones, tells
/// when they are over, and sends each user their daily summary.
/// </summary>
public sealed record RunMonitoringCommand : ICommand;

internal sealed class RunMonitoringCommandHandler(ProblemMonitor monitor) : ICommandHandler<RunMonitoringCommand>
{
    public Task HandleAsync(RunMonitoringCommand command, CancellationToken cancellationToken) => monitor.RunAsync(cancellationToken);
}

/// <summary>Thresholds of "storage running low".</summary>
internal static class StorageLimits
{
    /// <summary>Opens at this fill …</summary>
    public const double Open = 0.9;

    /// <summary>… and is over below this one (so it does not come and go).</summary>
    public const double Close = 0.85;

    /// <summary>Also opens when the forecast says full within these days, and stays while it says within <see cref="CloseDays"/>.</summary>
    public const int OpenDays = 14;

    public const int CloseDays = 21;

    public static bool IsLow(double? fill, DateOnly? fullOn, DateOnly today, bool open) => open
        ? fill >= Close || fullOn <= today.AddDays(CloseDays)
        : fill >= Open || fullOn <= today.AddDays(OpenDays);
}

/// <summary>The keys problems are found by; one open problem per key.</summary>
internal static class ProblemKeys
{
    public static string JobOverdue(ReportedJob job) => $"overdue:job:{job.Id}";

    public static string RepositoryOverdue(Guid repositoryId) => $"overdue:repository:{repositoryId}";

    public static string JobFailed(ReportedJob job) => $"failed:job:{job.Id}";

    public static string ComputerFailed(AppReport report) => $"failed:{report.RepositoryId}:{report.UserId}:{report.By}";

    public static string Maintenance(Guid repositoryId, string group) => $"maintenance:{repositoryId}:{group}";

    public static string RepositoryStorage(Guid repositoryId) => $"storage:repository:{repositoryId}";

    public static string UserStorage(string userId) => $"storage:user:{userId}";

    public static string DatastoreStorage(Guid datastoreId) => $"storage:datastore:{datastoreId}";
}

internal sealed class ProblemMonitor(
    IStorageStore storageStore,
    IAccountService accounts,
    IMonitoringStore monitoring,
    IMaintenanceStore maintenance,
    IStatisticsStore statistics,
    IServerSettingsStore serverSettings,
    Notifier notifier,
    TimeProvider time,
    ILogger<ProblemMonitor> logger)
{
    /// <summary>Failed backups older than this are not told any more.</summary>
    private static readonly TimeSpan FailedWindow = TimeSpan.FromDays(60);

    /// <summary>Resolved problems are kept this long.</summary>
    private static readonly TimeSpan ResolvedRetention = TimeSpan.FromDays(90);

    /// <summary>The server's maintenance, grouped: a failed check is over when a check (of either kind) works.</summary>
    private static readonly (string Group, MaintenanceKind[] Kinds)[] MaintenanceGroups =
    [
        ("check", [MaintenanceKind.Check, MaintenanceKind.VerifyData]),
        ("prune", [MaintenanceKind.Prune]),
        ("delete", [MaintenanceKind.Delete]),
        ("compact", [MaintenanceKind.Compact]),
    ];

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var context = await LoadAsync(now, cancellationToken);
        var open = await monitoring.GetOpenProblemsAsync(cancellationToken);
        var openByKey = new Dictionary<string, Problem>();
        foreach (var problem in open.OrderBy(p => p.OpenedAt))
        {
            if (!openByKey.TryAdd(problem.Key, problem))
            {
                problem.Resolve(now, silently: true);
            }
        }

        var scan = new Scan(openByKey);
        ScanJobs(context, scan, now);
        ScanRepositoryLimits(context, scan, now);
        await ScanFailedBackupsAsync(context, scan, now, cancellationToken);
        await ScanMaintenanceAsync(context, scan, cancellationToken);
        await ScanStorageAsync(context, scan, now, cancellationToken);

        var opened = new List<Problem>();
        var resolved = new List<Problem>();
        foreach (var (key, (kind, facts)) in scan.Found)
        {
            if (openByKey.TryGetValue(key, out var existing))
            {
                existing.Refresh(facts, now);
            }
            else
            {
                var problem = Problem.Open(key, kind, facts, now);
                monitoring.Add(problem);
                opened.Add(problem);
            }
        }

        foreach (var (key, problem) in openByKey)
        {
            if (!scan.Found.ContainsKey(key))
            {
                // Gone (the repository, job or computer): closed without a "works again" message.
                var silently = !scan.Subjects.Contains(key);
                problem.Resolve(now, silently);
                if (!silently)
                {
                    resolved.Add(problem);
                }
            }
        }

        await monitoring.PruneResolvedAsync(now - ResolvedRetention, cancellationToken);
        await monitoring.SaveChangesAsync(cancellationToken);

        foreach (var problem in opened)
        {
            await TellAsync(context, problem, NotificationKind.Problem, now, cancellationToken);
        }

        foreach (var problem in resolved)
        {
            await TellAsync(context, problem, NotificationKind.Recovered, now, cancellationToken);
        }

        await SendSummariesAsync(context, [.. openByKey.Values.Where(p => p.IsOpen).Concat(opened)], now, cancellationToken);
    }

    /// <summary>Who hears about a problem (before their own choice of events).</summary>
    internal static IEnumerable<string> Audience(
        ProblemKind kind, ProblemFacts facts, Context context, Func<string, Domain.Notifications.NotificationSettings> settingsOf)
    {
        var admins = context.Users.Values.Where(u => u.IsAdministrator && !u.IsDisabled).ToList();
        switch (kind)
        {
            case ProblemKind.DatastoreStorage:
                return admins.Select(a => a.Id);
            case ProblemKind.UserStorage:
                return admins.Where(a => settingsOf(a.Id).AllRepositories).Select(a => a.Id)
                    .Append(facts.UserId ?? string.Empty)
                    .Where(id => id.Length > 0)
                    .Distinct();
        }

        if (facts.RepositoryId is not { } repositoryId || !context.Repositories.TryGetValue(repositoryId, out var repository))
        {
            return [];
        }

        var audience = admins.Where(a => settingsOf(a.Id).AllRepositories || a.Id == repository.OwnerId).Select(a => a.Id).ToList();
        if (repository.OwnerId is { } owner)
        {
            audience.Add(owner);
        }

        // Someone the repository is shared with hears about their own computers' backups, if they asked to.
        if (facts.UserId is { } computerUser && computerUser != repository.OwnerId && repository.AccessFor(computerUser) is not null
            && settingsOf(computerUser).SharedRepositories)
        {
            audience.Add(computerUser);
        }

        return audience.Distinct();
    }

    private async Task TellAsync(Context context, Problem problem, NotificationKind kind, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var userId in Recipients(context, problem.Kind, problem.Facts))
        {
            var settings = context.SettingsOf(userId);
            NotificationMessage message;
            using (notifier.Texts.UseLanguage(settings.Language))
            {
                var texts = notifier.Texts;
                message = kind == NotificationKind.Problem
                    ? new NotificationMessage(kind, texts.ProblemTitle(problem.Kind, problem.Facts), texts.ProblemBody(problem.Kind, problem.Facts), now)
                    : new NotificationMessage(kind, texts.RecoveredTitle(problem.Kind, problem.Facts),
                        texts.RecoveredBody(problem.Kind, problem.Facts, now - problem.OpenedAt), now);
            }

            await SendAsync(userId, Describe(context, message, problem), cancellationToken);
        }
    }

    private static IReadOnlyList<string> Recipients(Context context, ProblemKind kind, ProblemFacts facts)
    {
        var notificationEvent = Problem.EventOf(kind);
        return [.. Audience(kind, facts, context, context.SettingsOf)
            .Where(id => context.Users.TryGetValue(id, out var user) && !user.IsDisabled && context.SettingsOf(id).Wants(notificationEvent))];
    }

    private NotificationMessage Describe(Context context, NotificationMessage message, Problem problem)
    {
        var facts = problem.Facts;
        var link = context.PublicUrl is not { } baseUrl ? null
            : problem.Kind == ProblemKind.DatastoreStorage && facts.DatastoreId is { } datastoreId ? $"{baseUrl}datastores/{datastoreId}"
            : facts.RepositoryId is { } repositoryId ? $"{baseUrl}repositories/{repositoryId}"
            : baseUrl;
        return message with
        {
            Event = problem.Event,
            Server = context.ServerName,
            RepositoryId = facts.RepositoryId,
            Repository = facts.RepositoryId is null ? null : facts.Subject,
            Device = facts.Device,
            Job = facts.Job,
            Link = link,
        };
    }

    private async Task SendSummariesAsync(Context context, IReadOnlyList<Problem> open, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var local = TimeZoneInfo.ConvertTime(now, time.LocalTimeZone);
        var today = DateOnly.FromDateTime(local.DateTime);
        var timeOfDay = TimeOnly.FromDateTime(local.DateTime);
        var due = new List<(string UserId, Domain.Notifications.NotificationSettings Settings)>();
        foreach (var user in context.Users.Values.Where(u => !u.IsDisabled))
        {
            var settings = context.SettingsOf(user.Id);
            if (settings.LastSummaryOn >= today || timeOfDay < settings.SummaryTime)
            {
                continue;
            }

            var tracked = await notifier.GetForChangeAsync(user.Id, cancellationToken);
            tracked.LastSummaryOn = today;
            due.Add((user.Id, tracked));
        }

        if (due.Count == 0)
        {
            return;
        }

        await notifier.SaveAsync(cancellationToken);
        var audiences = open.ToDictionary(p => p.Id, p => Recipients(context, p.Kind, p.Facts));

        foreach (var (userId, settings) in due)
        {
            var mine = open.Where(p => audiences[p.Id].Contains(userId)).OrderBy(p => p.OpenedAt).ToList();
            if (mine.Count == 0)
            {
                continue;
            }

            NotificationMessage message;
            using (notifier.Texts.UseLanguage(settings.Language))
            {
                var texts = notifier.Texts;
                message = new NotificationMessage(
                    NotificationKind.Summary,
                    texts.SummaryTitle(context.ServerName, mine.Count),
                    string.Join("\n", mine.Select(p => texts.SummaryLine(p.Kind, p.Facts, p.OpenedAt))),
                    now)
                {
                    Server = context.ServerName,
                    Link = context.PublicUrl,
                };
            }

            await SendAsync(userId, message, cancellationToken);
        }
    }

    private async Task SendAsync(string userId, NotificationMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await notifier.SendAsync(userId, message, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "A notification could not be sent.");
        }
    }

    // What is wrong now. Each scan says which subjects still exist (Subjects) and which of them have
    // a problem (Found); open problems whose subject is gone close silently.

    private static void ScanJobs(Context context, Scan scan, DateTimeOffset now)
    {
        foreach (var job in context.Jobs)
        {
            if (!context.Repositories.TryGetValue(job.RepositoryId, out var repository))
            {
                continue;
            }

            var key = ProblemKeys.JobOverdue(job);
            scan.Subjects.Add(key);
            if (job.OverdueAt(now, repository.OverdueTolerance) is { } reason)
            {
                scan.Found[key] = (ProblemKind.JobOverdue, new ProblemFacts(
                    context.FullName(repository),
                    RepositoryId: repository.Id,
                    UserId: job.UserId,
                    Device: job.By,
                    Job: job.Name,
                    Reason: reason,
                    LastSuccessAt: job.LastSuccessAt,
                    DueAt: reason == OverdueReason.MissedSchedule ? job.NextRunAt : null,
                    Days: reason == OverdueReason.NoBackupForDays ? job.OverdueDays : null));
            }
        }
    }

    private static void ScanRepositoryLimits(Context context, Scan scan, DateTimeOffset now)
    {
        foreach (var repository in context.Repositories.Values)
        {
            if (repository.AlertAfterDays is not { } days)
            {
                continue;
            }

            var key = ProblemKeys.RepositoryOverdue(repository.Id);
            scan.Subjects.Add(key);
            DateTimeOffset? last = context.LastBackups.TryGetValue(repository.Id, out var at) ? at : null;
            if (now - (last ?? repository.CreatedAt) > TimeSpan.FromDays(days))
            {
                scan.Found[key] = (ProblemKind.RepositoryOverdue, new ProblemFacts(
                    context.FullName(repository),
                    RepositoryId: repository.Id,
                    Reason: OverdueReason.NoBackupForDays,
                    LastSuccessAt: last,
                    Days: days));
            }
        }
    }

    private async Task ScanFailedBackupsAsync(Context context, Scan scan, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var results = await monitoring.GetLatestBackupResultsAsync(now - FailedWindow, cancellationToken);
        foreach (var report in results)
        {
            if (!context.Repositories.TryGetValue(report.RepositoryId, out var repository))
            {
                continue;
            }

            string key;
            ReportedJob? job = null;
            if (report.JobId is { } jobId)
            {
                // A job the app no longer has: nothing more to tell about it.
                job = context.Jobs.Where(j => j.RepositoryId == report.RepositoryId && j.UserId == report.UserId && j.JobId == jobId)
                    .OrderByDescending(j => j.By == report.By)
                    .FirstOrDefault();
                if (job is null)
                {
                    continue;
                }

                key = ProblemKeys.JobFailed(job);
            }
            else
            {
                // Reports without a job from before the app named it: newer ones with a job replace them.
                if (results.Any(r => r.RepositoryId == report.RepositoryId && r.UserId == report.UserId && r.By == report.By
                    && r.JobId is not null && r.StartedAt > report.StartedAt))
                {
                    continue;
                }

                key = ProblemKeys.ComputerFailed(report);
            }

            scan.Subjects.Add(key);
            if (report.Outcome == AppReportOutcome.Failed)
            {
                scan.Found[key] = (ProblemKind.BackupFailed, new ProblemFacts(
                    context.FullName(repository),
                    RepositoryId: repository.Id,
                    UserId: report.UserId,
                    Device: job?.By ?? report.By,
                    Job: job?.Name,
                    LastSuccessAt: job?.LastSuccessAt,
                    At: report.StartedAt,
                    Message: report.Message));
            }
        }
    }

    private async Task ScanMaintenanceAsync(Context context, Scan scan, CancellationToken cancellationToken)
    {
        foreach (var repository in context.Repositories.Values)
        {
            var last = await maintenance.GetLastFinishedAsync(repository.Id, cancellationToken);
            if (last.Count == 0)
            {
                continue;
            }

            foreach (var (group, kinds) in MaintenanceGroups)
            {
                var latest = kinds.Select(k => last.GetValueOrDefault(k)).OfType<MaintenanceRun>().MaxBy(r => r.EndedAt);
                if (latest is null)
                {
                    continue;
                }

                var key = ProblemKeys.Maintenance(repository.Id, group);
                scan.Subjects.Add(key);
                if (latest.Outcome == MaintenanceOutcome.Failed)
                {
                    scan.Found[key] = (ProblemKind.MaintenanceFailed, new ProblemFacts(
                        context.FullName(repository),
                        RepositoryId: repository.Id,
                        Maintenance: latest.Kind,
                        At: latest.EndedAt,
                        Message: latest.Message));
                }
                else if (latest.Outcome == MaintenanceOutcome.Cancelled && scan.Open.TryGetValue(key, out var stillOpen))
                {
                    // Cancelled says nothing new: a failure stays until a run works.
                    scan.Found[key] = (stillOpen.Kind, stillOpen.Facts);
                }
            }
        }
    }

    private async Task ScanStorageAsync(Context context, Scan scan, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var samples = (await statistics.GetStorageSamplesAsync(StorageSubject.Repository, null, today.AddDays(-100), cancellationToken))
            .GroupBy(s => s.SubjectId)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.Day).ToList());

        foreach (var repository in context.Repositories.Values.Where(r => r.QuotaBytes is > 0))
        {
            var key = ProblemKeys.RepositoryStorage(repository.Id);
            scan.Subjects.Add(key);
            var history = samples.GetValueOrDefault(repository.Id)?.Select(s => (s.Day, s.UsedBytes)).ToList() ?? [];
            var fullOn = StorageForecast.FullAt(history, repository.QuotaBytes);
            var facts = new ProblemFacts(
                context.FullName(repository), RepositoryId: repository.Id, UsedBytes: repository.UsedBytes, LimitBytes: repository.QuotaBytes, FullOn: fullOn);
            if (StorageLimits.IsLow(facts.Fill, fullOn, today, scan.Open.ContainsKey(key)))
            {
                scan.Found[key] = (ProblemKind.RepositoryStorage, facts);
            }
        }

        foreach (var policy in context.UserPolicies.Where(p => p.QuotaBytes is > 0 && context.Users.ContainsKey(p.UserId)))
        {
            var key = ProblemKeys.UserStorage(policy.UserId);
            scan.Subjects.Add(key);
            var own = context.Repositories.Values.Where(r => r.OwnerId == policy.UserId).Select(r => r.Id).ToHashSet();
            var history = samples.Where(s => own.Contains(s.Key)).SelectMany(s => s.Value)
                .GroupBy(s => s.Day).OrderBy(g => g.Key).Select(g => (g.Key, g.Sum(s => s.UsedBytes))).ToList();
            var fullOn = StorageForecast.FullAt(history, policy.QuotaBytes);
            var facts = new ProblemFacts(
                context.Users[policy.UserId].UserName,
                UserId: policy.UserId,
                UsedBytes: StorageContext.UsedBy(context.Repositories.Values, policy.UserId),
                LimitBytes: policy.QuotaBytes,
                FullOn: fullOn);
            if (StorageLimits.IsLow(facts.Fill, fullOn, today, scan.Open.ContainsKey(key)))
            {
                scan.Found[key] = (ProblemKind.UserStorage, facts);
            }
        }

        var datastoreSamples = (await statistics.GetStorageSamplesAsync(StorageSubject.Datastore, null, today.AddDays(-100), cancellationToken))
            .Where(s => s.TotalBytes is > 0 && s.FreeBytes is not null)
            .GroupBy(s => s.SubjectId)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.Day).ToList());
        foreach (var datastore in context.Datastores)
        {
            if (!datastoreSamples.TryGetValue(datastore.Id, out var points) || points.Count == 0)
            {
                continue;
            }

            var key = ProblemKeys.DatastoreStorage(datastore.Id);
            scan.Subjects.Add(key);
            var latest = points[^1];
            var total = latest.TotalBytes!.Value;
            var fullOn = StorageForecast.FullAt([.. points.Select(p => (p.Day, p.TotalBytes!.Value - p.FreeBytes!.Value))], total);
            var facts = new ProblemFacts(
                datastore.Name, DatastoreId: datastore.Id, UsedBytes: total - latest.FreeBytes!.Value, LimitBytes: total, FullOn: fullOn);
            if (StorageLimits.IsLow(facts.Fill, fullOn, today, scan.Open.ContainsKey(key)))
            {
                scan.Found[key] = (ProblemKind.DatastoreStorage, facts);
            }
        }
    }

    private async Task<Context> LoadAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = await serverSettings.GetAsync(cancellationToken);
        var users = (await accounts.ListAsync(cancellationToken)).ToDictionary(u => u.Id);
        var notificationSettings = new Dictionary<string, Domain.Notifications.NotificationSettings>();
        foreach (var user in users.Values)
        {
            notificationSettings[user.Id] = await notifier.GetSettingsAsync(user.Id, cancellationToken);
        }

        var repositories = (await storageStore.GetRepositoriesAsync(cancellationToken)).Where(r => !r.IsDeleted).ToDictionary(r => r.Id);
        return new Context(
            settings.ServerName,
            settings.PublicUrl,
            users,
            notificationSettings,
            repositories,
            await storageStore.GetDatastoresAsync(cancellationToken),
            await storageStore.GetPoliciesAsync(cancellationToken),
            await monitoring.GetJobsAsync(null, cancellationToken),
            await monitoring.GetLastBackupsAsync(cancellationToken));
    }

    internal sealed record Context(
        string ServerName,
        string? PublicUrl,
        IReadOnlyDictionary<string, AccountInfo> Users,
        IReadOnlyDictionary<string, Domain.Notifications.NotificationSettings> Settings,
        IReadOnlyDictionary<Guid, BackupRepository> Repositories,
        IReadOnlyList<Datastore> Datastores,
        IReadOnlyList<UserStoragePolicy> UserPolicies,
        IReadOnlyList<ReportedJob> Jobs,
        IReadOnlyDictionary<Guid, DateTimeOffset> LastBackups)
    {
        public Domain.Notifications.NotificationSettings SettingsOf(string userId) =>
            Settings.TryGetValue(userId, out var settings) ? settings : Domain.Notifications.NotificationSettings.Default(userId);

        public string FullName(BackupRepository repository) => $"{RepositoryViews.OwnerName(repository, Users)}/{repository.Name}";
    }

    private sealed class Scan(IReadOnlyDictionary<string, Problem> open)
    {
        public IReadOnlyDictionary<string, Problem> Open => open;

        public HashSet<string> Subjects { get; } = [];

        public Dictionary<string, (ProblemKind Kind, ProblemFacts Facts)> Found { get; } = [];
    }
}
