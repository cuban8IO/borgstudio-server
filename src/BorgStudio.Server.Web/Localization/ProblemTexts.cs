using System.Globalization;

using BorgStudio.Server.Domain.Maintenance;
using BorgStudio.Server.Domain.Monitoring;
using BorgStudio.Server.Web.Resources;

namespace BorgStudio.Server.Web.Localization;

/// <summary>How problems read, in messages and on the pages (in the current culture).</summary>
public static class ProblemTexts
{
    /// <summary>E.g. "Overdue: Documents on laptop".</summary>
    public static string Title(ProblemKind kind, ProblemFacts facts) => $"{Label(kind, facts)}: {Subject(kind, facts)}";

    public static string RecoveredTitle(ProblemKind kind, ProblemFacts facts) => $"{Strings.ProblemRecovered}: {Subject(kind, facts)}";

    /// <summary>"Overdue", "Backup failed", "Check failed" …</summary>
    public static string Label(ProblemKind kind, ProblemFacts facts) => kind switch
    {
        ProblemKind.JobOverdue or ProblemKind.RepositoryOverdue => Strings.ProblemOverdue,
        ProblemKind.BackupFailed => Strings.ProblemBackupFailed,
        ProblemKind.MaintenanceFailed => Format(Strings.ProblemMaintenanceFailed, MaintenanceName(facts.Maintenance)),
        _ => Strings.ProblemStorageLow,
    };

    /// <summary>What it is about: the job on its computer, the repository, the quota or the datastore.</summary>
    public static string Subject(ProblemKind kind, ProblemFacts facts) => kind switch
    {
        ProblemKind.JobOverdue => Format(Strings.ProblemSubjectJob, facts.Job, facts.Device),
        ProblemKind.BackupFailed => facts.Job is { } job
            ? Format(Strings.ProblemSubjectJob, job, facts.Device)
            : Format(Strings.ProblemSubjectComputer, facts.Device, facts.Subject),
        ProblemKind.UserStorage => Format(Strings.ProblemSubjectUser, facts.Subject),
        ProblemKind.DatastoreStorage => Format(Strings.ProblemSubjectDatastore, facts.Subject),
        _ => facts.Subject,
    };

    public static string Body(ProblemKind kind, ProblemFacts facts)
    {
        switch (kind)
        {
            case ProblemKind.JobOverdue:
                return Sentences(
                    facts.Reason == OverdueReason.MissedSchedule
                        ? Format(Strings.ProblemBodyMissed, facts.Device, facts.Job, facts.Subject, Formats.When(facts.DueAt))
                        : Format(Strings.ProblemBodyJobDays, facts.Device, facts.Job, facts.Subject, facts.Days),
                    LastBackup(facts.LastSuccessAt));
            case ProblemKind.RepositoryOverdue:
                return Sentences(Format(Strings.ProblemBodyRepositoryDays, facts.Subject, facts.Days), LastBackup(facts.LastSuccessAt));
            case ProblemKind.BackupFailed:
                return Paragraphs(
                    facts.Job is { } job
                        ? Format(Strings.ProblemBodyBackupFailed, job, facts.Device, facts.Subject, Formats.When(facts.At))
                        : Format(Strings.ProblemBodyComputerFailed, facts.Device, facts.Subject, Formats.When(facts.At)),
                    facts.Message);
            case ProblemKind.MaintenanceFailed:
                return Paragraphs(
                    Format(Strings.ProblemBodyMaintenance, MaintenanceName(facts.Maintenance), facts.Subject, Formats.When(facts.At)),
                    facts.Message);
            case ProblemKind.RepositoryStorage:
                return Sentences(Format(Strings.ProblemBodyRepositoryStorage, facts.Subject, Bytes(facts.UsedBytes), Bytes(facts.LimitBytes), Fill(facts)),
                    FullOn(facts));
            case ProblemKind.UserStorage:
                return Sentences(Format(Strings.ProblemBodyUserStorage, facts.Subject, Bytes(facts.UsedBytes), Bytes(facts.LimitBytes), Fill(facts)),
                    FullOn(facts));
            default:
                return Sentences(
                    Format(Strings.ProblemBodyDatastore, facts.Subject, Bytes(facts.LimitBytes - facts.UsedBytes), Bytes(facts.LimitBytes), Fill(facts)),
                    FullOn(facts));
        }
    }

    public static string RecoveredBody(TimeSpan lasted) => lasted >= TimeSpan.FromDays(2)
        ? Format(Strings.ProblemRecoveredBodyDays, (int)lasted.TotalDays)
        : Format(Strings.ProblemRecoveredBody, Formats.Duration(lasted));

    public static string SummaryTitle(string serverName, int count) =>
        count == 1 ? Format(Strings.ProblemSummaryTitleOne, serverName) : Format(Strings.ProblemSummaryTitle, serverName, count);

    public static string SummaryLine(ProblemKind kind, ProblemFacts facts, DateTimeOffset openedAt) =>
        Format(Strings.ProblemSummaryLine, Title(kind, facts), Formats.When(openedAt));

    public static string MaintenanceName(MaintenanceKind? kind) => kind switch
    {
        MaintenanceKind.VerifyData => Strings.MaintenanceKindVerify,
        MaintenanceKind.Prune => Strings.MaintenanceKindPrune,
        MaintenanceKind.Delete => Strings.MaintenanceKindDelete,
        MaintenanceKind.Compact => Strings.MaintenanceKindCompact,
        _ => Strings.MaintenanceKindCheck,
    };

    private static string LastBackup(DateTimeOffset? at) =>
        at is { } value ? Format(Strings.ProblemLastBackup, Formats.When(value)) : Strings.ProblemNoBackupYet;

    private static string? FullOn(ProblemFacts facts) => facts.FullOn is { } day ? Format(Strings.ProblemFullOn, Formats.Day(day)) : null;

    private static string Fill(ProblemFacts facts) => facts.Fill is { } fill ? fill.ToString("0%", CultureInfo.CurrentCulture) : "–";

    private static string Bytes(long? bytes) => bytes is { } value ? ByteSize.Format(Math.Max(0, value)) : "–";

    private static string Sentences(params string?[] parts) => string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    private static string Paragraphs(params string?[] parts) => string.Join("\n\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    private static string Format(string format, params object?[] values) => string.Format(CultureInfo.CurrentCulture, format, values);
}
