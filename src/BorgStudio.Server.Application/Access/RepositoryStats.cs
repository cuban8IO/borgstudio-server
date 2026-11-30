using System.ComponentModel.DataAnnotations;

using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Abstractions.Settings;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Domain.Storage;

namespace BorgStudio.Server.Application.Access;

/// <summary>What the app shows about a repository it can use.</summary>
/// <param name="DatastoreFreeBytes">Free space on the disk of its datastore.</param>
/// <param name="OwnerQuota">The owner's storage, if the owner has a quota.</param>
public sealed record RepositoryStats(
    Guid Id,
    string OwnerName,
    string Name,
    RepositoryAccess Access,
    bool IsOwner,
    string Url,
    long UsedBytes,
    long? QuotaBytes,
    DateTimeOffset? UsageMeasuredAt,
    string DatastoreName,
    long? DatastoreFreeBytes,
    StorageAllowance? OwnerQuota,
    RepositoryLastAccess? LastAccess,
    IReadOnlyList<RepositoryParticipant> Participants,
    bool IsMoving,
    bool ParticipantsHidden = false,
    bool ServerReads = false,
    bool CanManageServerReading = false,
    ServerCheck? LastServerCheck = null,
    ServerMaintenanceRunning? MaintenanceRunning = null)
{
    public string FullName => $"{OwnerName}/{Name}";
}

/// <summary>The server's last check of the repository.</summary>
/// <param name="Outcome">"succeeded", "warnings" or "failed".</param>
public sealed record ServerCheck(DateTimeOffset At, string Outcome, bool VerifiedData, string? Message);

/// <summary>Maintenance the server runs on the repository right now (backups wait meanwhile).</summary>
/// <param name="Kind">"check", "verifyData", "prune", "delete" or "compact".</param>
public sealed record ServerMaintenanceRunning(string Kind, DateTimeOffset StartedAt, double? Progress);

/// <param name="By">The paired app or key name that connected.</param>
public sealed record RepositoryLastAccess(DateTimeOffset At, string UserName, string By);

public sealed record RepositoryParticipant(string UserName, RepositoryAccess Access, bool IsOwner);

/// <summary>
/// The repositories a user can back up to (own and shared; administrators only see theirs too),
/// for the interface. <paramref name="RepositoryId"/> narrows it to one.
/// </summary>
public sealed record GetRepositoryStatsQuery(
    [property: Required] string UserId,
    string? RequestHost,
    Guid? RepositoryId = null) : IQuery<IReadOnlyList<RepositoryStats>>;

/// <summary>How the interface names maintenance kinds and outcomes.</summary>
public static class MaintenanceNames
{
    public static string KindName(Domain.Maintenance.MaintenanceKind kind) =>
        kind == Domain.Maintenance.MaintenanceKind.VerifyData ? "verifyData" : kind.ToString().ToLowerInvariant();

    public static string OutcomeName(Domain.Maintenance.MaintenanceOutcome outcome) => outcome.ToString().ToLowerInvariant();
}

internal sealed class GetRepositoryStatsQueryHandler(
    StorageContext storage,
    SshEndpoints endpoints,
    IServerSettingsStore settings,
    IArchiveListStore archives,
    IBorgReader borg,
    Abstractions.Maintenance.IMaintenanceStore maintenance)
    : IQueryHandler<GetRepositoryStatsQuery, IReadOnlyList<RepositoryStats>>
{
    public async Task<IReadOnlyList<RepositoryStats>> HandleAsync(GetRepositoryStatsQuery query, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(query.UserId, cancellationToken);
        var all = await storage.Store.GetRepositoriesAsync(cancellationToken);
        var users = await storage.UsersByIdAsync(cancellationToken);
        var datastores = await storage.DatastoresByIdAsync(cancellationToken);
        var policies = (await storage.Store.GetPoliciesAsync(cancellationToken)).ToDictionary(p => p.UserId);
        var endpoint = await endpoints.GetAsync(query.RequestHost, cancellationToken);
        var serverShows = (await settings.GetAsync(cancellationToken)).ShowParticipantsInApps;
        var free = new Dictionary<Guid, long?>();
        var reads = (await archives.GetKeysAsync(cancellationToken)).Select(k => k.RepositoryId).ToHashSet();

        string NameOf(string id) => users.TryGetValue(id, out var user) ? user.UserName : "?";

        var visible = all
            .Where(r => !r.IsDeleted && r.AccessFor(acting.Id) is not null && (query.RepositoryId is null || r.Id == query.RepositoryId))
            .ToList();
        var checks = new Dictionary<Guid, ServerCheck>();
        var running = new Dictionary<Guid, ServerMaintenanceRunning>();
        foreach (var repository in visible.Where(r => reads.Contains(r.Id)))
        {
            var last = await maintenance.GetLastFinishedAsync(repository.Id, cancellationToken);
            var check = new[] { last.GetValueOrDefault(Domain.Maintenance.MaintenanceKind.Check), last.GetValueOrDefault(Domain.Maintenance.MaintenanceKind.VerifyData) }
                .Where(r => r is { Outcome: not Domain.Maintenance.MaintenanceOutcome.Cancelled })
                .MaxBy(r => r!.EndedAt);
            if (check is { EndedAt: { } at, Outcome: { } outcome })
            {
                checks[repository.Id] = new ServerCheck(at, MaintenanceNames.OutcomeName(outcome), check.Kind == Domain.Maintenance.MaintenanceKind.VerifyData, check.Message);
            }

            if (await maintenance.GetRunningAsync(repository.Id, cancellationToken) is { StartedAt: { } started } now)
            {
                running[repository.Id] = new ServerMaintenanceRunning(MaintenanceNames.KindName(now.Kind), started, now.Progress);
            }
        }

        return visible
            .OrderBy(r => RepositoryViews.OwnerName(r, users), StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r =>
            {
                var datastore = datastores[r.DatastoreId];
                if (!free.TryGetValue(datastore.Id, out var freeBytes))
                {
                    free[datastore.Id] = freeBytes = storage.SpaceOf(datastore)?.FreeBytes;
                }

                StorageAllowance? ownerQuota = null;
                if (r.OwnerId is { } ownerId && policies.TryGetValue(ownerId, out var policy) && policy.QuotaBytes is not null)
                {
                    ownerQuota = new StorageAllowance(policy.MayCreateRepositories, StorageContext.UsedBy(all, ownerId), policy.QuotaBytes);
                }

                var participants = new List<RepositoryParticipant> { new(RepositoryViews.OwnerName(r, users), RepositoryAccess.Full, true) };
                participants.AddRange(r.Shares
                    .Select(s => new RepositoryParticipant(NameOf(s.UserId), s.Access, false))
                    .OrderBy(p => p.UserName, StringComparer.OrdinalIgnoreCase));

                // Switched off on the server or for the repository: the app only learns its own access.
                var hidden = !serverShows || !r.ShowParticipantsInApps;
                return new RepositoryStats(
                    r.Id,
                    RepositoryViews.OwnerName(r, users),
                    r.Name,
                    r.AccessFor(acting.Id)!.Value,
                    r.OwnerId == acting.Id,
                    endpoint.UrlFor(r.Id),
                    r.UsedBytes,
                    r.QuotaBytes,
                    r.UsageMeasuredAt,
                    datastore.Name,
                    freeBytes,
                    ownerQuota,
                    !hidden && r.LastAccessAt is { } at ? new RepositoryLastAccess(at, NameOf(r.LastAccessUserId ?? string.Empty), r.LastAccessBy ?? string.Empty) : null,
                    hidden ? [] : participants,
                    r.IsMoving,
                    hidden,
                    reads.Contains(r.Id),
                    borg.IsAvailable && StorageContext.CanManage(acting, r),
                    checks.GetValueOrDefault(r.Id),
                    running.GetValueOrDefault(r.Id));
            })
            .ToList();
    }
}
