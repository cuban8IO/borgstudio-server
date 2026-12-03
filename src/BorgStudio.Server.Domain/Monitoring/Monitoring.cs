using BorgStudio.Server.Domain.Maintenance;
using BorgStudio.Server.Domain.Notifications;
using BorgStudio.Server.Domain.Statistics;

namespace BorgStudio.Server.Domain.Monitoring;

/// <summary>
/// A backup job of a BorgStudio app that writes into a repository here: when it runs next and how
/// long it may go without a backup. The server watches it, so it notices when a computer stops
/// backing up – also when the computer is off and cannot say so itself.
/// </summary>
public sealed class ReportedJob
{
    public const int MaxJobIdLength = 100;

    public const int MaxNameLength = 100;

    public const int MaxOverdueDays = 365;

    /// <summary>How early a run may start and still count for its scheduled time (like the app).</summary>
    public static readonly TimeSpan OnTime = TimeSpan.FromMinutes(5);

    private ReportedJob()
    {
    }

    public Guid Id { get; private set; }

    public Guid RepositoryId { get; private set; }

    /// <summary>The user whose app (or token) reported the job.</summary>
    public string UserId { get; private set; } = string.Empty;

    /// <summary>The paired app; <c>null</c> for an API token.</summary>
    public Guid? DeviceId { get; private set; }

    /// <summary>The computer's name (or the token's user).</summary>
    public string By { get; private set; } = string.Empty;

    /// <summary>The app's id of the job.</summary>
    public string JobId { get; private set; } = string.Empty;

    public string Name { get; private set; } = string.Empty;

    /// <summary>
    /// The scheduled time the job has to back up by next; <c>null</c>: started by hand only. A
    /// time that passed without a backup stays until one comes, even when the app reports later ones.
    /// </summary>
    public DateTimeOffset? NextRunAt { get; private set; }

    /// <summary>Tell when the job has not backed up for this many days; 0: never.</summary>
    public int OverdueDays { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>When the last backup that worked (with or without warnings) started.</summary>
    public DateTimeOffset? LastSuccessAt { get; private set; }

    public DateTimeOffset? LastRunAt { get; private set; }

    public AppReportOutcome? LastOutcome { get; private set; }

    public static ReportedJob Create(Guid repositoryId, string userId, Guid? deviceId, string by, string jobId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        RepositoryId = repositoryId,
        UserId = userId,
        DeviceId = deviceId,
        By = Cut(by, 100),
        JobId = Cut(jobId, MaxJobIdLength),
        UpdatedAt = now,
    };

    /// <summary>What the app says about the job now.</summary>
    public void Update(string name, DateTimeOffset? nextRunAt, int overdueDays, string by, DateTimeOffset now)
    {
        Name = Cut(name, MaxNameLength);
        By = Cut(by, 100);
        OverdueDays = Math.Clamp(overdueDays, 0, MaxOverdueDays);
        UpdatedAt = now;

        // A scheduled time that passed without a backup is kept: an app that starts again later
        // reports its next time from then on, which must not hide the one it missed.
        var missed = NextRunAt is { } due && due <= now && !Covered(due);
        if (!(missed && nextRunAt is { } next && next > NextRunAt))
        {
            NextRunAt = nextRunAt;
        }
    }

    /// <summary>A run of the job ended (cancelled ones do not count).</summary>
    public void Record(AppReportOutcome outcome, DateTimeOffset startedAt)
    {
        if (outcome == AppReportOutcome.Cancelled || (LastRunAt is { } last && startedAt < last))
        {
            return;
        }

        LastRunAt = startedAt;
        LastOutcome = outcome;
        if (outcome is AppReportOutcome.Succeeded or AppReportOutcome.Warnings && !(LastSuccessAt > startedAt))
        {
            LastSuccessAt = startedAt;
        }
    }

    /// <summary>Whether a backup that worked started at (or a little before) <paramref name="due"/> or later.</summary>
    public bool Covered(DateTimeOffset due) => LastSuccessAt is { } success && success >= due - OnTime;

    /// <summary>Why the job is overdue at <paramref name="now"/>; <c>null</c>: it is not.</summary>
    public OverdueReason? OverdueAt(DateTimeOffset now, TimeSpan tolerance)
    {
        if (OverdueDays > 0 && LastSuccessAt is { } success && now - success > TimeSpan.FromDays(OverdueDays))
        {
            return OverdueReason.NoBackupForDays;
        }

        return NextRunAt is { } due && now > due + tolerance && !Covered(due) ? OverdueReason.MissedSchedule : null;
    }

    private static string Cut(string value, int max) => value.Length > max ? value[..max] : value;
}

public enum OverdueReason
{
    /// <summary>A scheduled time passed (plus the tolerance) without a backup.</summary>
    MissedSchedule = 0,

    /// <summary>No backup for longer than the job's (or the repository's) days.</summary>
    NoBackupForDays = 1,
}

/// <summary>What went wrong; each kind belongs to one <see cref="NotificationEvent"/>.</summary>
public enum ProblemKind
{
    /// <summary>A reported job missed its schedule or its days.</summary>
    JobOverdue = 0,

    /// <summary>Nothing backed up into the repository for its days (any client).</summary>
    RepositoryOverdue = 1,

    /// <summary>The last backup of a job (or computer) failed.</summary>
    BackupFailed = 2,

    /// <summary>The server's last check, prune, delete or compact of the repository failed.</summary>
    MaintenanceFailed = 3,

    /// <summary>The repository's quota is nearly used up.</summary>
    RepositoryStorage = 4,

    /// <summary>A user's quota is nearly used up.</summary>
    UserStorage = 5,

    /// <summary>A datastore is nearly full.</summary>
    DatastoreStorage = 6,
}

/// <summary>What a problem is about, kept up to date while it lasts; messages are worded from it.</summary>
/// <param name="Subject">The repository ("owner/name"), the user or the datastore, as it was called.</param>
/// <param name="UserId">The computer's user (backups) or the user whose quota it is.</param>
/// <param name="LastSuccessAt">The last backup that worked (overdue, failed backups).</param>
/// <param name="DueAt">The scheduled time that passed without a backup.</param>
/// <param name="Days">The days without a backup that make it overdue.</param>
/// <param name="FullOn">When the forecast says it is full.</param>
/// <param name="At">When it went wrong (failed runs).</param>
public sealed record ProblemFacts(
    string Subject,
    Guid? RepositoryId = null,
    Guid? DatastoreId = null,
    string? UserId = null,
    string? Device = null,
    string? Job = null,
    OverdueReason? Reason = null,
    MaintenanceKind? Maintenance = null,
    DateTimeOffset? LastSuccessAt = null,
    DateTimeOffset? DueAt = null,
    int? Days = null,
    long? UsedBytes = null,
    long? LimitBytes = null,
    DateOnly? FullOn = null,
    DateTimeOffset? At = null,
    string? Message = null)
{
    public const int MaxMessageLength = 1000;

    /// <summary>How full it is (0–1+), when there is a limit.</summary>
    public double? Fill => UsedBytes is { } used && LimitBytes is { } limit && limit > 0 ? (double)used / limit : null;

    public ProblemFacts Trimmed() => Message is { Length: > MaxMessageLength } ? this with { Message = Message[..MaxMessageLength] } : this;
}

/// <summary>
/// Something that went wrong and was told: open while it lasts (the daily summary repeats it), then
/// resolved – with a "works again" message, or silently when what it was about is gone.
/// </summary>
public sealed class Problem
{
    public const int MaxKeyLength = 200;

    private Problem()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>What it is about, e.g. <c>overdue:job:…</c>; one open problem per key.</summary>
    public string Key { get; private set; } = string.Empty;

    public ProblemKind Kind { get; private set; }

    public Guid? RepositoryId { get; private set; }

    public ProblemFacts Facts { get; private set; } = new(string.Empty);

    public DateTimeOffset OpenedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public DateTimeOffset? ResolvedAt { get; private set; }

    /// <summary>Closed because what it was about is gone (no "works again" message).</summary>
    public bool ResolvedSilently { get; private set; }

    public bool IsOpen => ResolvedAt is null;

    public NotificationEvent Event => EventOf(Kind);

    public static NotificationEvent EventOf(ProblemKind kind) => kind switch
    {
        ProblemKind.JobOverdue or ProblemKind.RepositoryOverdue => NotificationEvent.Overdue,
        ProblemKind.BackupFailed => NotificationEvent.BackupFailed,
        ProblemKind.MaintenanceFailed => NotificationEvent.MaintenanceFailed,
        _ => NotificationEvent.StorageLow,
    };

    public static Problem Open(string key, ProblemKind kind, ProblemFacts facts, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        Key = key.Length > MaxKeyLength ? key[..MaxKeyLength] : key,
        Kind = kind,
        RepositoryId = facts.RepositoryId,
        Facts = facts.Trimmed(),
        OpenedAt = now,
        UpdatedAt = now,
    };

    /// <returns>Whether anything changed.</returns>
    public bool Refresh(ProblemFacts facts, DateTimeOffset now)
    {
        var trimmed = facts.Trimmed();
        if (trimmed == Facts)
        {
            return false;
        }

        Facts = trimmed;
        UpdatedAt = now;
        return true;
    }

    public void Resolve(DateTimeOffset now, bool silently)
    {
        ResolvedAt = now;
        UpdatedAt = now;
        ResolvedSilently = silently;
    }
}
