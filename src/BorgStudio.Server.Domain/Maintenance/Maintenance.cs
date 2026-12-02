namespace BorgStudio.Server.Domain.Maintenance;

/// <summary>What the server does to a repository it reads (with its stored passphrase).</summary>
public enum MaintenanceKind
{
    /// <summary><c>borg check</c>: repository and archive metadata.</summary>
    Check = 0,

    /// <summary><c>borg check --verify-data</c>: also reads and decrypts every chunk (slow).</summary>
    VerifyData = 1,

    /// <summary><c>borg prune</c> with the repository's rules.</summary>
    Prune = 2,

    /// <summary><c>borg delete</c> of archives chosen in the web interface.</summary>
    Delete = 3,

    /// <summary><c>borg compact</c>: frees the space of deleted archives.</summary>
    Compact = 4,
}

public enum MaintenanceState
{
    Queued = 0,

    /// <summary>A client uses the repository; it starts when the connection ends.</summary>
    Waiting = 1,

    Running = 2,

    Done = 3,
}

public enum MaintenanceOutcome
{
    Succeeded = 0,

    /// <summary>Done, but borg warned (or a check repaired nothing but found something to mention).</summary>
    Warnings = 1,

    /// <summary>Did not work – or the check found damage.</summary>
    Failed = 2,

    Cancelled = 3,
}

/// <summary>
/// One maintenance job of a repository: queued (by a user or the schedule), waiting for clients to
/// finish, running, or done with its outcome. Kept as the repository's maintenance history.
/// </summary>
public sealed class MaintenanceRun
{
    public const int MessageMaxLength = 2000;

    private MaintenanceRun()
    {
    }

    public Guid Id { get; private set; }

    public Guid RepositoryId { get; private set; }

    public MaintenanceKind Kind { get; private set; }

    public MaintenanceState State { get; private set; }

    public MaintenanceOutcome? Outcome { get; private set; }

    /// <summary>Who asked for it; <c>null</c> for the schedule.</summary>
    public string? RequestedByUserId { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? EndedAt { get; private set; }

    /// <summary>How far it is (0–1), while running; <c>null</c> when borg does not say.</summary>
    public double? Progress { get; private set; }

    /// <summary>What borg said: why it failed, the check's findings, or what prune deleted.</summary>
    public string? Message { get; private set; }

    /// <summary>For <see cref="MaintenanceKind.Delete"/>: the archives (borg ids, comma-separated).</summary>
    public string? Archives { get; private set; }

    /// <summary>Archives deleted (prune, delete) and space freed (compact).</summary>
    public int? DeletedArchives { get; private set; }

    public long? FreedBytes { get; private set; }

    public bool IsActive => State != MaintenanceState.Done;

    public static MaintenanceRun Queue(Guid repositoryId, MaintenanceKind kind, string? userId, DateTimeOffset now, IEnumerable<string>? archives = null) => new()
    {
        Id = Guid.NewGuid(),
        RepositoryId = repositoryId,
        Kind = kind,
        State = MaintenanceState.Queued,
        RequestedByUserId = userId,
        RequestedAt = now,
        Archives = archives is null ? null : string.Join(',', archives),
    };

    public IReadOnlyList<string> ArchiveIds => string.IsNullOrEmpty(Archives) ? [] : Archives.Split(',');

    public void Wait(string reason)
    {
        State = MaintenanceState.Waiting;
        Message = Cut(reason);
    }

    public void Start(DateTimeOffset now)
    {
        State = MaintenanceState.Running;
        StartedAt = now;
        Progress = null;
        Message = null;
    }

    public void Report(double? progress) => Progress = progress is { } p ? Math.Clamp(p, 0, 1) : null;

    public void Finish(DateTimeOffset now, MaintenanceOutcome outcome, string? message, int? deletedArchives = null, long? freedBytes = null)
    {
        State = MaintenanceState.Done;
        EndedAt = now;
        StartedAt ??= now;
        Outcome = outcome;
        Message = Cut(message);
        DeletedArchives = deletedArchives;
        FreedBytes = freedBytes;
        Progress = null;
    }

    private static string? Cut(string? text) => text is { Length: > MessageMaxLength } ? text[..MessageMaxLength] : text;
}

/// <summary>
/// Which archives prune keeps for archives whose names start with <see cref="Prefix"/> (empty: all),
/// like <c>borg prune --glob-archives 'prefix*' --keep-…</c>. A rule with nothing to keep is invalid.
/// </summary>
/// <param name="CreatedByUserId">
/// Who set the rule up (e.g. a full share's app for its own backup job): that user may change it
/// besides owners and administrators. <c>null</c> for rules of older versions.
/// </param>
public sealed record PruneRule(
    string Prefix,
    int Last = 0,
    int Daily = 0,
    int Weekly = 0,
    int Monthly = 0,
    int Yearly = 0,
    int WithinDays = 0,
    string? CreatedByUserId = null,
    int Hourly = 0)
{
    public const int PrefixMaxLength = 100;

    public bool KeepsSomething => Last + Hourly + Daily + Weekly + Monthly + Yearly + WithinDays > 0;

    /// <summary>Keeps the same archives as <paramref name="other"/> (who set them up does not matter).</summary>
    public bool KeepsLike(PruneRule other) => this with { CreatedByUserId = null } == other with { CreatedByUserId = null };

    /// <summary>borg's glob for the archives the rule is about.</summary>
    public string Glob => EscapeGlob(Prefix) + "*";

    private static string EscapeGlob(string text) =>
        string.Concat(text.Select(c => c is '*' or '?' or '[' or ']' ? $"[{c}]" : c.ToString()));
}

/// <summary>
/// When the server checks a repository and how it cleans it up. Only for repositories the server
/// reads; set by owners and administrators.
/// </summary>
public sealed class MaintenancePolicy
{
    private MaintenancePolicy()
    {
    }

    public Guid RepositoryId { get; private set; }

    /// <summary>Run <c>borg check</c> this often (days); <c>null</c>: never by itself.</summary>
    public int? CheckEveryDays { get; private set; }

    /// <summary>Run <c>borg check --verify-data</c> this often (days); <c>null</c>: never by itself.</summary>
    public int? VerifyDataEveryDays { get; private set; }

    /// <summary>Prune daily with these rules (none: the server does not prune by itself).</summary>
    public List<PruneRule> PruneRules { get; private set; } = [];

    /// <summary>Compact after archives were deleted (here or by an app's prune).</summary>
    public bool CompactAfterDeleting { get; private set; } = true;

    /// <summary>Scheduled work only starts from this hour to <see cref="WindowEndHour"/> (local time); <c>null</c>: any time.</summary>
    public int? WindowStartHour { get; private set; }

    public int? WindowEndHour { get; private set; }

    public static MaintenancePolicy Default(Guid repositoryId) => new() { RepositoryId = repositoryId };

    public void Set(int? checkEveryDays, int? verifyDataEveryDays, IEnumerable<PruneRule> pruneRules, bool compactAfterDeleting, int? windowStartHour, int? windowEndHour)
    {
        CheckEveryDays = checkEveryDays;
        VerifyDataEveryDays = verifyDataEveryDays;
        PruneRules = [.. pruneRules];
        CompactAfterDeleting = compactAfterDeleting;
        (WindowStartHour, WindowEndHour) = windowStartHour is null || windowEndHour is null ? (null, null) : (windowStartHour, windowEndHour);
    }

    /// <summary>Adds the rule, or replaces the one with the same prefix (an app's rule for its backup job).</summary>
    public void SetRule(PruneRule rule) =>
        PruneRules = [.. PruneRules.Where(r => r.Prefix != rule.Prefix), rule];

    /// <returns>Whether there was a rule with that prefix.</returns>
    public bool RemoveRule(string prefix)
    {
        var count = PruneRules.Count;
        PruneRules = [.. PruneRules.Where(r => r.Prefix != prefix)];
        return PruneRules.Count != count;
    }

    /// <summary>How often the server checks by itself (e.g. taken over from an app); <c>null</c>: never.</summary>
    public void SetChecks(int? checkEveryDays, int? verifyDataEveryDays)
    {
        CheckEveryDays = checkEveryDays;
        VerifyDataEveryDays = verifyDataEveryDays;
    }

    /// <summary>Whether scheduled work may start at <paramref name="localHour"/> (a window may pass midnight, e.g. 22–6).</summary>
    public bool InWindow(int localHour) => (WindowStartHour, WindowEndHour) switch
    {
        ({ } start, { } end) when start == end => true,
        ({ } start, { } end) when start < end => localHour >= start && localHour < end,
        ({ } start, { } end) => localHour >= start || localHour < end,
        _ => true,
    };
}
