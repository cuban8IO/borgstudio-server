using BorgStudio.Server.Application.Monitoring;
using BorgStudio.Server.Domain.Monitoring;
using BorgStudio.Server.Domain.Statistics;

namespace BorgStudio.Server.Tests.Domain;

/// <summary>When a reported job is overdue, and when storage counts as running low.</summary>
public sealed class ReportedJobTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tolerance = TimeSpan.FromHours(6);

    private static ReportedJob Job(DateTimeOffset? nextRunAt, int overdueDays = 0)
    {
        var job = ReportedJob.Create(Guid.NewGuid(), "user", Guid.NewGuid(), "laptop", "job-1", Now.AddDays(-10));
        job.Update("Documents", nextRunAt, overdueDays, "laptop", Now.AddDays(-10));
        return job;
    }

    [Fact]
    public void AScheduledTime_IsOverdueAfterTheTolerance_UnlessABackupCoveredIt()
    {
        var job = Job(Now.AddHours(-7));
        Assert.Equal(OverdueReason.MissedSchedule, job.OverdueAt(Now, Tolerance));
        Assert.Null(job.OverdueAt(Now.AddHours(-2), Tolerance));

        // A run that started a few minutes early counts for its time.
        job.Record(AppReportOutcome.Succeeded, Now.AddHours(-7).AddMinutes(-3));
        Assert.Null(job.OverdueAt(Now, Tolerance));
    }

    [Fact]
    public void AMissedTime_StaysWhenTheAppReportsLaterOnes_ButNotWhenItWasMet()
    {
        var job = Job(Now.AddHours(-7));
        job.Update("Documents", Now.AddDays(1), 0, "laptop", Now);
        Assert.Equal(Now.AddHours(-7), job.NextRunAt);

        // The job no longer runs by itself: nothing to wait for.
        job.Update("Documents", null, 0, "laptop", Now);
        Assert.Null(job.NextRunAt);

        var met = Job(Now.AddHours(-7));
        met.Record(AppReportOutcome.Warnings, Now.AddHours(-7));
        met.Update("Documents", Now.AddDays(1), 0, "laptop", Now);
        Assert.Equal(Now.AddDays(1), met.NextRunAt);
    }

    [Fact]
    public void FailedAndCancelledRuns_DoNotCountAsBackups()
    {
        var job = Job(null, overdueDays: 2);
        job.Record(AppReportOutcome.Succeeded, Now.AddDays(-3));
        job.Record(AppReportOutcome.Failed, Now.AddDays(-1));
        job.Record(AppReportOutcome.Cancelled, Now.AddHours(-1));
        Assert.Equal(Now.AddDays(-3), job.LastSuccessAt);
        Assert.Equal(AppReportOutcome.Failed, job.LastOutcome);
        Assert.Equal(OverdueReason.NoBackupForDays, job.OverdueAt(Now, Tolerance));

        // An older report arriving late changes nothing.
        job.Record(AppReportOutcome.Succeeded, Now.AddDays(-5));
        Assert.Equal(Now.AddDays(-3), job.LastSuccessAt);
    }

    [Theory]
    [InlineData(0.89, null, false, false)]
    [InlineData(0.90, null, false, true)]
    [InlineData(0.86, null, true, true)]
    [InlineData(0.84, null, true, false)]
    [InlineData(0.50, 10, false, true)]
    [InlineData(0.50, 20, false, false)]
    [InlineData(0.50, 20, true, true)]
    [InlineData(0.50, 30, true, false)]
    public void Storage_IsLowFrom90Percent_OrFullWithin14Days_AndStaysUntil85And21(double fill, int? fullInDays, bool open, bool low)
    {
        var today = new DateOnly(2026, 12, 3);
        Assert.Equal(low, StorageLimits.IsLow(fill, fullInDays is { } days ? today.AddDays(days) : null, today, open));
    }
}
