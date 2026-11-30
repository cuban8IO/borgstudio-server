using BorgStudio.Server.Application.Abstractions.Maintenance;
using BorgStudio.Server.Domain.Maintenance;

using Microsoft.EntityFrameworkCore;

namespace BorgStudio.Server.Infrastructure.Persistence;

internal sealed class MaintenanceStore(AppDbContext db) : IMaintenanceStore
{
    public Task<MaintenancePolicy?> GetPolicyAsync(Guid repositoryId, CancellationToken cancellationToken) =>
        db.MaintenancePolicies.FirstOrDefaultAsync(p => p.RepositoryId == repositoryId, cancellationToken);

    public async Task<IReadOnlyList<MaintenancePolicy>> GetPoliciesAsync(CancellationToken cancellationToken) =>
        await db.MaintenancePolicies.AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<MaintenanceRun>> GetRunsAsync(Guid repositoryId, int limit, CancellationToken cancellationToken) =>
        await db.MaintenanceRuns.Where(r => r.RepositoryId == repositoryId).OrderByDescending(r => r.RequestedAt).Take(limit).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<MaintenanceRun>> GetActiveRunsAsync(CancellationToken cancellationToken) =>
        await db.MaintenanceRuns.Where(r => r.State != MaintenanceState.Done).OrderBy(r => r.RequestedAt).ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<MaintenanceKind, MaintenanceRun>> GetLastFinishedAsync(Guid repositoryId, CancellationToken cancellationToken) =>
        (await db.MaintenanceRuns.AsNoTracking()
            .Where(r => r.RepositoryId == repositoryId && r.State == MaintenanceState.Done)
            .ToListAsync(cancellationToken))
        .GroupBy(r => r.Kind)
        .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.EndedAt).First());

    public Task<MaintenanceRun?> GetRunningAsync(Guid repositoryId, CancellationToken cancellationToken) =>
        db.MaintenanceRuns.AsNoTracking().FirstOrDefaultAsync(r => r.RepositoryId == repositoryId && r.State == MaintenanceState.Running, cancellationToken);

    public void Add(MaintenancePolicy policy) => db.MaintenancePolicies.Add(policy);

    public void Add(MaintenanceRun run) => db.MaintenanceRuns.Add(run);

    public Task SaveChangesAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);
}
