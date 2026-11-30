using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Domain.Maintenance;

namespace BorgStudio.Server.Application.Abstractions.Maintenance;

/// <summary>The repositories' maintenance policies and their maintenance jobs (queue and history).</summary>
public interface IMaintenanceStore
{
    /// <summary>The repository's policy, tracked; <c>null</c> if it has none yet (defaults apply).</summary>
    Task<MaintenancePolicy?> GetPolicyAsync(Guid repositoryId, CancellationToken cancellationToken);

    Task<IReadOnlyList<MaintenancePolicy>> GetPoliciesAsync(CancellationToken cancellationToken);

    /// <summary>The repository's jobs, newest first, tracked.</summary>
    Task<IReadOnlyList<MaintenanceRun>> GetRunsAsync(Guid repositoryId, int limit, CancellationToken cancellationToken);

    /// <summary>Jobs not done yet (all repositories), oldest first, tracked.</summary>
    Task<IReadOnlyList<MaintenanceRun>> GetActiveRunsAsync(CancellationToken cancellationToken);

    /// <summary>The newest finished job of each kind for the repository.</summary>
    Task<IReadOnlyDictionary<MaintenanceKind, MaintenanceRun>> GetLastFinishedAsync(Guid repositoryId, CancellationToken cancellationToken);

    /// <summary>A running job of the repository, read fresh (the SSH service asks while the web server works).</summary>
    Task<MaintenanceRun?> GetRunningAsync(Guid repositoryId, CancellationToken cancellationToken);

    void Add(MaintenancePolicy policy);

    void Add(MaintenanceRun run);

    Task SaveChangesAsync(CancellationToken cancellationToken);
}

/// <summary>What a check found.</summary>
/// <param name="Problems">borg's error lines (damage found); empty when the repository is fine.</param>
public sealed record BorgCheckResult(bool Ok, IReadOnlyList<string> Problems);

/// <summary>
/// The server's borg changing or checking a repository: each needs borg's exclusive lock, so callers
/// hold the repository's gate and start only when no client is connected.
/// </summary>
public interface IBorgMaintenance
{
    /// <exception cref="BorgReadException">borg could not run the check (not: it found damage).</exception>
    Task<BorgCheckResult> CheckAsync(BorgTarget target, BorgSecrets secrets, bool verifyData, IProgress<double>? progress, CancellationToken cancellationToken);

    /// <summary>Deletes what <paramref name="rule"/> does not keep; returns the names of the deleted archives.</summary>
    /// <exception cref="BorgReadException">borg failed.</exception>
    Task<IReadOnlyList<string>> PruneAsync(BorgTarget target, BorgSecrets secrets, PruneRule rule, CancellationToken cancellationToken);

    /// <exception cref="BorgReadException">borg failed.</exception>
    Task DeleteAsync(BorgTarget target, BorgSecrets secrets, IReadOnlyList<string> archives, CancellationToken cancellationToken);

    /// <summary>Frees the space of deleted archives; returns the bytes freed (if borg says).</summary>
    /// <exception cref="BorgReadException">borg failed.</exception>
    Task<long?> CompactAsync(BorgTarget target, BorgSecrets secrets, IProgress<double>? progress, CancellationToken cancellationToken);
}
