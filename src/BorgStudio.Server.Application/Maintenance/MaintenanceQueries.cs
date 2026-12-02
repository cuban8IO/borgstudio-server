using System.ComponentModel.DataAnnotations;

using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Maintenance;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Domain.Maintenance;

namespace BorgStudio.Server.Application.Maintenance;

/// <summary>One maintenance job for the page.</summary>
/// <param name="RequestedBy">The user who started it; <c>null</c> for the schedule.</param>
public sealed record MaintenanceItem(
    Guid Id,
    MaintenanceKind Kind,
    MaintenanceState State,
    MaintenanceOutcome? Outcome,
    string? RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    double? Progress,
    string? Message,
    int? DeletedArchives,
    long? FreedBytes);

/// <summary>A prune rule with who set it up and whether the user may change it.</summary>
/// <param name="CreatedBy">The user who set it up; <c>null</c> for rules of older versions (or a removed user).</param>
public sealed record PruneRuleItem(PruneRule Rule, string? CreatedBy, bool CanEdit);

/// <summary>A repository's maintenance: its policy, the jobs (newest first) and what the user may do.</summary>
/// <param name="ServerReads">The server has the passphrase (else it cannot maintain the repository).</param>
/// <param name="CanRun">The user may start jobs and delete archives (owners, administrators, full shares).</param>
/// <param name="CanConfigure">The user may change the policy (owners, administrators).</param>
public sealed record RepositoryMaintenance(
    bool ServerReads,
    bool CanRun,
    bool CanConfigure,
    int? CheckEveryDays,
    int? VerifyDataEveryDays,
    IReadOnlyList<PruneRule> PruneRules,
    bool CompactAfterDeleting,
    int? WindowStartHour,
    int? WindowEndHour,
    IReadOnlyList<MaintenanceItem> Runs)
{
    /// <summary>The rules with who set them up and whether the user may change them.</summary>
    public IReadOnlyList<PruneRuleItem> Rules { get; init; } = [];

    public MaintenanceItem? Active => Runs.FirstOrDefault(r => r.State != MaintenanceState.Done);

    public MaintenanceItem? LastCheck => Runs.FirstOrDefault(r => r.Kind is MaintenanceKind.Check or MaintenanceKind.VerifyData && r.State == MaintenanceState.Done
        && r.Outcome != MaintenanceOutcome.Cancelled);
}

/// <summary>A repository's maintenance for its page; <c>null</c> if the user may not see the repository.</summary>
public sealed record GetMaintenanceQuery([property: Required] string ActingUserId, Guid RepositoryId) : IQuery<RepositoryMaintenance?>;

internal sealed class GetMaintenanceQueryHandler(StorageContext storage, IMaintenanceStore maintenance, IArchiveListStore archives)
    : IQueryHandler<GetMaintenanceQuery, RepositoryMaintenance?>
{
    public const int History = 20;

    public async Task<RepositoryMaintenance?> HandleAsync(GetMaintenanceQuery query, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(query.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(query.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !StorageContext.CanSee(acting, repository))
        {
            return null;
        }

        var policy = await maintenance.GetPolicyAsync(repository.Id, cancellationToken) ?? MaintenancePolicy.Default(repository.Id);
        var users = await storage.UsersByIdAsync(cancellationToken);
        var runs = await maintenance.GetRunsAsync(repository.Id, History, cancellationToken);
        return new RepositoryMaintenance(
            await archives.GetKeyAsync(repository.Id, cancellationToken) is not null,
            MaintenanceRights.CanRun(acting, repository),
            MaintenanceRights.CanConfigure(acting, repository),
            policy.CheckEveryDays,
            policy.VerifyDataEveryDays,
            policy.PruneRules,
            policy.CompactAfterDeleting,
            policy.WindowStartHour,
            policy.WindowEndHour,
            [.. runs.Select(r => Item(r, users))])
        {
            Rules = [.. policy.PruneRules.Select(rule => new PruneRuleItem(
                rule,
                rule.CreatedByUserId is { } id && users.TryGetValue(id, out var user) ? user.UserName : null,
                MaintenanceRights.CanEditRule(acting, repository, rule)))],
        };
    }

    internal static MaintenanceItem Item(MaintenanceRun run, IReadOnlyDictionary<string, Abstractions.Accounts.AccountInfo> users) => new(
        run.Id,
        run.Kind,
        run.State,
        run.Outcome,
        run.RequestedByUserId is { } id && users.TryGetValue(id, out var user) ? user.UserName : null,
        run.RequestedAt,
        run.StartedAt,
        run.EndedAt,
        run.Progress,
        run.Message,
        run.DeletedArchives,
        run.FreedBytes);
}

/// <summary>What prune with <see cref="Rules"/> would keep and delete of the repository's archives (as the server knows them).</summary>
public sealed record PreviewPruneQuery([property: Required] string ActingUserId, Guid RepositoryId, IReadOnlyList<PruneRule> Rules)
    : IQuery<IReadOnlyList<PrunePlanner.Decision>?>;

internal sealed class PreviewPruneQueryHandler(StorageContext storage, IArchiveListStore archives)
    : IQueryHandler<PreviewPruneQuery, IReadOnlyList<PrunePlanner.Decision>?>
{
    public async Task<IReadOnlyList<PrunePlanner.Decision>?> HandleAsync(PreviewPruneQuery query, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(query.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(query.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !StorageContext.CanSee(acting, repository))
        {
            return null;
        }

        var listed = await archives.GetArchivesAsync(repository.Id, cancellationToken);
        return PrunePlanner.Plan(listed.Select(a => (a.BorgId, a.Name, a.Start)), query.Rules);
    }
}
