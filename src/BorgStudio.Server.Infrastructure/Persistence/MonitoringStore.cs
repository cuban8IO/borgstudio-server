using BorgStudio.Server.Application.Abstractions.Monitoring;
using BorgStudio.Server.Domain.Monitoring;
using BorgStudio.Server.Domain.Statistics;

using Microsoft.EntityFrameworkCore;

namespace BorgStudio.Server.Infrastructure.Persistence;

internal sealed class MonitoringStore(AppDbContext db) : IMonitoringStore
{
    public async Task<IReadOnlyList<ReportedJob>> GetJobsAsync(Guid? repositoryId, CancellationToken cancellationToken) =>
        await db.ReportedJobs.Where(j => repositoryId == null || j.RepositoryId == repositoryId).ToListAsync(cancellationToken);

    public void Add(ReportedJob job) => db.ReportedJobs.Add(job);

    public void Remove(ReportedJob job) => db.ReportedJobs.Remove(job);

    public async Task<IReadOnlyList<Problem>> GetOpenProblemsAsync(CancellationToken cancellationToken) =>
        await db.Problems.Where(p => p.ResolvedAt == null).ToListAsync(cancellationToken);

    public void Add(Problem problem) => db.Problems.Add(problem);

    public Task PruneResolvedAsync(DateTimeOffset before, CancellationToken cancellationToken) =>
        db.Problems.Where(p => p.ResolvedAt != null && p.ResolvedAt < before).ExecuteDeleteAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, DateTimeOffset>> GetLastBackupsAsync(CancellationToken cancellationToken)
    {
        var reported = await db.AppReports.AsNoTracking()
            .Where(r => r.Kind == AppReportKind.Backup && (r.Outcome == AppReportOutcome.Succeeded || r.Outcome == AppReportOutcome.Warnings))
            .GroupBy(r => r.RepositoryId)
            .Select(g => new { RepositoryId = g.Key, At = g.Max(r => r.StartedAt) })
            .ToListAsync(cancellationToken);
        var written = await db.ConnectionRecords.AsNoTracking()
            .Where(c => c.UsedAfter > c.UsedBefore)
            .GroupBy(c => c.RepositoryId)
            .Select(g => new { RepositoryId = g.Key, At = g.Max(c => c.EndedAt) })
            .ToListAsync(cancellationToken);
        return reported.Concat(written)
            .GroupBy(x => x.RepositoryId)
            .ToDictionary(g => g.Key, g => g.Max(x => x.At));
    }

    public async Task<IReadOnlyList<AppReport>> GetLatestBackupResultsAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
        await db.AppReports.AsNoTracking()
            .Where(r => r.Kind == AppReportKind.Backup && r.StartedAt >= since
                && (r.Outcome == AppReportOutcome.Succeeded || r.Outcome == AppReportOutcome.Warnings || r.Outcome == AppReportOutcome.Failed))
            .GroupBy(r => new { r.RepositoryId, r.UserId, r.By, r.JobId })
            .Select(g => g.OrderByDescending(r => r.StartedAt).First())
            .ToListAsync(cancellationToken);

    public Task SaveChangesAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);
}
