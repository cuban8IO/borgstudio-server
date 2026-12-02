using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Globalization;

using BorgStudio.Server.Application.Abstractions.Access;
using BorgStudio.Server.Application.Abstractions.Accounts;
using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Maintenance;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Abstractions.Statistics;
using BorgStudio.Server.Application.Access;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Maintenance;
using BorgStudio.Server.Domain.Statistics;
using BorgStudio.Server.Domain.Storage;

using Microsoft.Extensions.Logging;

namespace BorgStudio.Server.Application.Maintenance;

/// <summary>
/// The maintenance running right now (cancellation) and the wake-up for the worker (singleton).
/// </summary>
public sealed class MaintenanceRunner
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> running = new();
    private readonly SemaphoreSlim wake = new(0);

    public void Wake()
    {
        if (wake.CurrentCount == 0)
        {
            wake.Release();
        }
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) => wake.WaitAsync(timeout, cancellationToken);

    public bool IsRunning(Guid runId) => running.ContainsKey(runId);

    internal CancellationTokenSource Register(Guid runId, CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        running[runId] = source;
        return source;
    }

    internal void Unregister(Guid runId)
    {
        if (running.TryRemove(runId, out var source))
        {
            source.Dispose();
        }
    }

    internal bool Cancel(Guid runId)
    {
        if (!running.TryGetValue(runId, out var source))
        {
            return false;
        }

        source.Cancel();
        return true;
    }
}

/// <summary>What borg's prune would keep and delete, worked out like borg does it (for the preview).</summary>
public static class PrunePlanner
{
    /// <param name="Rule">Why it is kept, e.g. "daily #2"; <c>null</c> when it is deleted (or no rule is about it).</param>
    public sealed record Decision(string BorgId, string Name, DateTimeOffset Start, bool Keep, string? Rule, bool Concerned);

    public static IReadOnlyList<Decision> Plan(IEnumerable<(string BorgId, string Name, DateTimeOffset Start)> archives, IReadOnlyList<PruneRule> rules)
    {
        var all = archives.OrderByDescending(a => a.Start).ToList();
        var decisions = all.ToDictionary(a => a.BorgId, a => new Decision(a.BorgId, a.Name, a.Start, true, null, false), StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules.Where(r => r.KeepsSomething))
        {
            // Checkpoints are not pruned by rules (borg keeps them apart).
            var concerned = all.Where(a => a.Name.StartsWith(rule.Prefix, StringComparison.Ordinal) && !a.Name.EndsWith(".checkpoint", StringComparison.Ordinal)).ToList();
            var kept = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (rule.WithinDays > 0 && concerned.Count > 0)
            {
                var since = concerned[0].Start.AddDays(-rule.WithinDays);
                foreach (var a in concerned.Where(a => a.Start > since))
                {
                    kept[a.BorgId] = "within";
                }
            }

            Split(concerned, kept, "last", rule.Last, a => a.Start.UtcTicks.ToString(CultureInfo.InvariantCulture));
            Split(concerned, kept, "hourly", rule.Hourly, a => a.Start.ToLocalTime().ToString("yyyy-MM-dd HH", CultureInfo.InvariantCulture));
            Split(concerned, kept, "daily", rule.Daily, a => a.Start.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Split(concerned, kept, "weekly", rule.Weekly, a => $"{ISOWeek.GetYear(a.Start.LocalDateTime)}-{ISOWeek.GetWeekOfYear(a.Start.LocalDateTime)}");
            Split(concerned, kept, "monthly", rule.Monthly, a => a.Start.ToLocalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture));
            Split(concerned, kept, "yearly", rule.Yearly, a => a.Start.ToLocalTime().ToString("yyyy", CultureInfo.InvariantCulture));
            foreach (var a in concerned)
            {
                decisions[a.BorgId] = decisions[a.BorgId] with
                {
                    Keep = kept.ContainsKey(a.BorgId),
                    Rule = kept.GetValueOrDefault(a.BorgId),
                    Concerned = true,
                };
            }
        }

        return [.. all.Select(a => decisions[a.BorgId])];
    }

    /// <summary>borg's prune_split: the newest archive of each new period, until <paramref name="count"/> are kept.</summary>
    private static void Split(
        List<(string BorgId, string Name, DateTimeOffset Start)> archives,
        Dictionary<string, string> kept,
        string rule,
        int count,
        Func<(string BorgId, string Name, DateTimeOffset Start), string> period)
    {
        if (count <= 0)
        {
            return;
        }

        string? last = null;
        var number = 0;
        foreach (var archive in archives)
        {
            var current = period(archive);
            if (current == last)
            {
                continue;
            }

            last = current;
            if (!kept.ContainsKey(archive.BorgId))
            {
                kept[archive.BorgId] = $"{rule} #{++number}";
                if (number == count)
                {
                    break;
                }
            }
        }
    }
}

internal static class MaintenanceRights
{
    /// <summary>Running maintenance and deleting archives: owners, administrators and full shares (they could with borg too).</summary>
    public static bool CanRun(AccountInfo acting, BackupRepository repository) => ArchiveAccess.CanReadContents(acting, repository);

    /// <summary>The schedule and the rules: owners and administrators.</summary>
    public static bool CanConfigure(AccountInfo acting, BackupRepository repository) => StorageContext.CanManage(acting, repository);

    /// <summary>One rule: owners and administrators any, full shares the ones they set up (from their app).</summary>
    public static bool CanEditRule(AccountInfo acting, BackupRepository repository, PruneRule rule) =>
        CanConfigure(acting, repository) || (CanRun(acting, repository) && rule.CreatedByUserId == acting.Id);
}

/// <summary>The owner (or an administrator) sets when the server checks the repository and how it prunes.</summary>
public sealed record SetMaintenancePolicyCommand(
    [property: Required] string ActingUserId,
    Guid RepositoryId,
    int? CheckEveryDays,
    int? VerifyDataEveryDays,
    IReadOnlyList<PruneRule> PruneRules,
    bool CompactAfterDeleting,
    int? WindowStartHour,
    int? WindowEndHour) : ICommand<AccountResult>;

internal sealed class SetMaintenancePolicyCommandHandler(StorageContext storage, IMaintenanceStore maintenance, IMaintenanceTexts texts)
    : ICommandHandler<SetMaintenancePolicyCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(SetMaintenancePolicyCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !MaintenanceRights.CanConfigure(acting, repository))
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        var errors = new List<string>();
        if (command.CheckEveryDays is < 1 or > 365 || command.VerifyDataEveryDays is < 1 or > 365)
        {
            errors.Add(texts.IntervalInvalid);
        }

        if (command.WindowStartHour is < 0 or > 23 || command.WindowEndHour is < 0 or > 23)
        {
            errors.Add(texts.WindowInvalid);
        }

        errors.AddRange(command.PruneRules.SelectMany(rule => RuleErrors(rule, texts)));

        if (command.PruneRules.GroupBy(r => r.Prefix, StringComparer.Ordinal).Any(g => g.Count() > 1))
        {
            errors.Add(texts.RuleDuplicate);
        }

        if (errors.Count > 0)
        {
            return AccountResult.Failed([.. errors]);
        }

        var policy = await maintenance.GetPolicyAsync(repository.Id, cancellationToken);
        if (policy is null)
        {
            policy = MaintenancePolicy.Default(repository.Id);
            maintenance.Add(policy);
        }

        // Who set a rule up stays (an app's rule edited on the page is still the app user's); new ones are the editor's.
        var creators = policy.PruneRules.ToDictionary(r => r.Prefix, r => r.CreatedByUserId, StringComparer.Ordinal);
        policy.Set(command.CheckEveryDays, command.VerifyDataEveryDays,
            command.PruneRules.Select(r =>
            {
                var prefix = r.Prefix.Trim();
                return r with { Prefix = prefix, CreatedByUserId = creators.TryGetValue(prefix, out var creator) ? creator : acting.Id };
            }),
            command.CompactAfterDeleting, command.WindowStartHour, command.WindowEndHour);
        await maintenance.SaveChangesAsync(cancellationToken);
        return AccountResult.Success;
    }

    /// <summary>Errors of one rule (empty: fine).</summary>
    internal static IEnumerable<string> RuleErrors(PruneRule rule, IMaintenanceTexts texts)
    {
        if (!rule.KeepsSomething || rule.Prefix.Length > PruneRule.PrefixMaxLength
            || new[] { rule.Last, rule.Hourly, rule.Daily, rule.Weekly, rule.Monthly, rule.Yearly, rule.WithinDays }.Any(n => n is < 0 or > 10_000))
        {
            yield return string.Format(CultureInfo.CurrentCulture, texts.RuleInvalid, rule.Prefix.Length == 0 ? "*" : rule.Prefix + "*");
        }
    }
}

/// <summary>
/// An app sets the rule for the archives of one of its backup jobs (by their prefix), e.g. when the
/// server takes over cleaning up. Owners and administrators may set any rule; full shares new ones
/// and the ones they set up themselves.
/// </summary>
public sealed record SetPruneRuleCommand([property: Required] string ActingUserId, Guid RepositoryId, PruneRule Rule) : ICommand<AccountResult>;

internal sealed class SetPruneRuleCommandHandler(StorageContext storage, IMaintenanceStore maintenance, IMaintenanceTexts texts)
    : ICommandHandler<SetPruneRuleCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(SetPruneRuleCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !MaintenanceRights.CanRun(acting, repository))
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        var rule = command.Rule with { Prefix = command.Rule.Prefix.Trim() };
        var errors = SetMaintenancePolicyCommandHandler.RuleErrors(rule, texts).ToArray();
        if (errors.Length > 0)
        {
            return AccountResult.Failed(errors);
        }

        var policy = await maintenance.GetPolicyAsync(repository.Id, cancellationToken);
        var existing = policy?.PruneRules.FirstOrDefault(r => r.Prefix == rule.Prefix);
        if (existing is not null && !MaintenanceRights.CanEditRule(acting, repository, existing))
        {
            return AccountResult.Failed(texts.RuleOfSomeoneElse);
        }

        if (policy is null)
        {
            policy = MaintenancePolicy.Default(repository.Id);
            maintenance.Add(policy);
        }

        policy.SetRule(rule with { CreatedByUserId = existing?.CreatedByUserId ?? acting.Id });
        await maintenance.SaveChangesAsync(cancellationToken);
        return AccountResult.Success;
    }
}

/// <summary>An app removes the rule of a backup job (its archives are then kept unless another rule matches).</summary>
public sealed record RemovePruneRuleCommand([property: Required] string ActingUserId, Guid RepositoryId, string Prefix) : ICommand<AccountResult>;

internal sealed class RemovePruneRuleCommandHandler(StorageContext storage, IMaintenanceStore maintenance, IMaintenanceTexts texts)
    : ICommandHandler<RemovePruneRuleCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(RemovePruneRuleCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !MaintenanceRights.CanRun(acting, repository))
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        var policy = await maintenance.GetPolicyAsync(repository.Id, cancellationToken);
        var prefix = command.Prefix.Trim();
        if (policy?.PruneRules.FirstOrDefault(r => r.Prefix == prefix) is not { } existing)
        {
            return AccountResult.Success;
        }

        if (!MaintenanceRights.CanEditRule(acting, repository, existing))
        {
            return AccountResult.Failed(texts.RuleOfSomeoneElse);
        }

        policy.RemoveRule(prefix);
        await maintenance.SaveChangesAsync(cancellationToken);
        return AccountResult.Success;
    }
}

/// <summary>How often the server checks the repository by itself – e.g. the interval an app used before the server took over.</summary>
public sealed record SetCheckScheduleCommand([property: Required] string ActingUserId, Guid RepositoryId, int? CheckEveryDays, int? VerifyDataEveryDays)
    : ICommand<AccountResult>;

internal sealed class SetCheckScheduleCommandHandler(StorageContext storage, IMaintenanceStore maintenance, IMaintenanceTexts texts)
    : ICommandHandler<SetCheckScheduleCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(SetCheckScheduleCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !MaintenanceRights.CanConfigure(acting, repository))
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        if (command.CheckEveryDays is < 1 or > 365 || command.VerifyDataEveryDays is < 1 or > 365)
        {
            return AccountResult.Failed(texts.IntervalInvalid);
        }

        var policy = await maintenance.GetPolicyAsync(repository.Id, cancellationToken);
        if (policy is null)
        {
            policy = MaintenancePolicy.Default(repository.Id);
            maintenance.Add(policy);
        }

        policy.SetChecks(command.CheckEveryDays, command.VerifyDataEveryDays);
        await maintenance.SaveChangesAsync(cancellationToken);
        return AccountResult.Success;
    }
}

/// <summary>Messages of the maintenance use cases, in the user's language.</summary>
public interface IMaintenanceTexts
{
    string IntervalInvalid { get; }

    string WindowInvalid { get; }

    /// <summary>{0}: the archives the rule is about.</summary>
    string RuleInvalid { get; }

    string RuleDuplicate { get; }

    /// <summary>A full share may only change the rules it set up itself.</summary>
    string RuleOfSomeoneElse { get; }

    string NoRules { get; }

    string NoArchivesChosen { get; }

    string ServerCannotRead { get; }

    string Restarted { get; }
}

/// <summary>Someone starts a check, prune or compact of the repository now (it waits for running connections).</summary>
public sealed record StartMaintenanceCommand([property: Required] string ActingUserId, Guid RepositoryId, MaintenanceKind Kind) : ICommand<AccountResult>;

internal sealed class StartMaintenanceCommandHandler(
    StorageContext storage,
    IMaintenanceStore maintenance,
    IArchiveListStore archives,
    MaintenanceRunner runner,
    IMaintenanceTexts texts) : ICommandHandler<StartMaintenanceCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(StartMaintenanceCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !MaintenanceRights.CanRun(acting, repository) || command.Kind == MaintenanceKind.Delete)
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        if (await archives.GetKeyAsync(repository.Id, cancellationToken) is null)
        {
            return AccountResult.Failed(texts.ServerCannotRead);
        }

        if (command.Kind == MaintenanceKind.Prune && (await maintenance.GetPolicyAsync(repository.Id, cancellationToken))?.PruneRules is not { Count: > 0 })
        {
            return AccountResult.Failed(texts.NoRules);
        }

        await MaintenanceQueue.QueueAsync(maintenance, repository.Id, command.Kind, acting.Id, storage.Now, cancellationToken);
        runner.Wake();
        return AccountResult.Success;
    }
}

/// <summary>Archives chosen on the repository page are deleted by the server (then compacted, if the policy says so).</summary>
public sealed record DeleteArchivesCommand([property: Required] string ActingUserId, Guid RepositoryId, IReadOnlyList<string> BorgIds) : ICommand<AccountResult>;

internal sealed class DeleteArchivesCommandHandler(
    StorageContext storage,
    IMaintenanceStore maintenance,
    IArchiveListStore archives,
    MaintenanceRunner runner,
    IMaintenanceTexts texts) : ICommandHandler<DeleteArchivesCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(DeleteArchivesCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !MaintenanceRights.CanRun(acting, repository))
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        if (await archives.GetKeyAsync(repository.Id, cancellationToken) is null)
        {
            return AccountResult.Failed(texts.ServerCannotRead);
        }

        var known = (await archives.GetArchivesAsync(repository.Id, cancellationToken)).Select(a => a.BorgId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chosen = command.BorgIds.Where(known.Contains).Select(id => id.ToLowerInvariant()).Distinct().ToList();
        if (chosen.Count == 0)
        {
            return AccountResult.Failed(texts.NoArchivesChosen);
        }

        maintenance.Add(MaintenanceRun.Queue(repository.Id, MaintenanceKind.Delete, acting.Id, storage.Now, chosen));
        await maintenance.SaveChangesAsync(cancellationToken);
        runner.Wake();
        return AccountResult.Success;
    }
}

/// <summary>Stops a maintenance job: a waiting one does not start, a running one is stopped (borg rolls back).</summary>
public sealed record CancelMaintenanceCommand([property: Required] string ActingUserId, Guid RepositoryId, Guid RunId) : ICommand<AccountResult>;

internal sealed class CancelMaintenanceCommandHandler(StorageContext storage, IMaintenanceStore maintenance, MaintenanceRunner runner)
    : ICommandHandler<CancelMaintenanceCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(CancelMaintenanceCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || !MaintenanceRights.CanRun(acting, repository))
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        var run = (await maintenance.GetRunsAsync(repository.Id, 100, cancellationToken)).FirstOrDefault(r => r.Id == command.RunId && r.IsActive);
        if (run is null)
        {
            return AccountResult.Success;
        }

        if (!runner.Cancel(run.Id))
        {
            run.Finish(storage.Now, MaintenanceOutcome.Cancelled, null);
            await maintenance.SaveChangesAsync(cancellationToken);
        }

        return AccountResult.Success;
    }
}

internal static class MaintenanceQueue
{
    /// <summary>Queues a job unless one of the same kind is queued, waiting or running already.</summary>
    public static async Task<bool> QueueAsync(
        IMaintenanceStore maintenance, Guid repositoryId, MaintenanceKind kind, string? userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var active = await maintenance.GetActiveRunsAsync(cancellationToken);
        if (active.Any(r => r.RepositoryId == repositoryId && r.Kind == kind))
        {
            return false;
        }

        maintenance.Add(MaintenanceRun.Queue(repositoryId, kind, userId, now));
        await maintenance.SaveChangesAsync(cancellationToken);
        return true;
    }
}

/// <summary>
/// The worker's step: queues what the schedules say is due, then runs the queued jobs one at a time –
/// each when no client uses its repository (else it waits). Returns the repositories whose archives
/// changed (to be read again).
/// </summary>
public sealed record RunMaintenanceCommand : ICommand<IReadOnlyList<Guid>>
{
    /// <summary>What a waiting job's message says when the repository is mounted (the page puts it into words).</summary>
    public const string WaitingForMount = "@mounted";
}

internal sealed class RunMaintenanceCommandHandler(
    StorageContext storage,
    IMaintenanceStore maintenance,
    IArchiveListStore archives,
    IStatisticsStore statistics,
    IBorgMaintenance borg,
    IBorgReader reader,
    IRepositoryGate gate,
    IAccessStore access,
    IProcessInfo processes,
    ArchiveAccess archiveAccess,
    MaintenanceRunner runner,
    IMaintenanceTexts texts,
    TimeProvider timeProvider,
    Abstractions.Shares.IMountStore mounts,
    ILogger<RunMaintenanceCommandHandler> logger) : ICommandHandler<RunMaintenanceCommand, IReadOnlyList<Guid>>
{
    /// <summary>The server's name in the statistics (as an app's computer name would be).</summary>
    public const string ServerBy = "BorgStudio Server";

    private static readonly TimeSpan ProgressSaveInterval = TimeSpan.FromSeconds(3);

    public async Task<IReadOnlyList<Guid>> HandleAsync(RunMaintenanceCommand command, CancellationToken cancellationToken)
    {
        await RecoverAsync(cancellationToken);
        await ScheduleAsync(cancellationToken);
        if (!reader.IsAvailable)
        {
            return [];
        }

        var changed = new List<Guid>();
        foreach (var run in await maintenance.GetActiveRunsAsync(cancellationToken))
        {
            if (run.State == MaintenanceState.Running || cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            if (await ExecuteAsync(run, cancellationToken))
            {
                changed.Add(run.RepositoryId);
            }
        }

        return [.. changed.Distinct()];
    }

    /// <summary>Jobs "running" that no one runs (the server was restarted meanwhile) failed.</summary>
    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        var orphans = (await maintenance.GetActiveRunsAsync(cancellationToken)).Where(r => r.State == MaintenanceState.Running && !runner.IsRunning(r.Id)).ToList();
        foreach (var run in orphans)
        {
            run.Finish(storage.Now, MaintenanceOutcome.Failed, texts.Restarted);
        }

        if (orphans.Count > 0)
        {
            await maintenance.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ScheduleAsync(CancellationToken cancellationToken)
    {
        var keys = (await archives.GetKeysAsync(cancellationToken)).Select(k => k.RepositoryId).ToHashSet();
        var now = storage.Now;
        var hour = TimeZoneInfo.ConvertTime(now, timeProvider.LocalTimeZone).Hour;
        foreach (var policy in await maintenance.GetPoliciesAsync(cancellationToken))
        {
            if (!keys.Contains(policy.RepositoryId) || !policy.InWindow(hour))
            {
                continue;
            }

            var last = await maintenance.GetLastFinishedAsync(policy.RepositoryId, cancellationToken);
            DateTimeOffset? LastOf(params MaintenanceKind[] kinds) =>
                kinds.Select(k => last.GetValueOrDefault(k)?.EndedAt).Where(t => t is not null).DefaultIfEmpty(null).Max();

            if (policy.VerifyDataEveryDays is { } verifyDays && !(LastOf(MaintenanceKind.VerifyData) > now.AddDays(-verifyDays)))
            {
                await MaintenanceQueue.QueueAsync(maintenance, policy.RepositoryId, MaintenanceKind.VerifyData, null, now, cancellationToken);
            }
            else if (policy.CheckEveryDays is { } checkDays && !(LastOf(MaintenanceKind.Check, MaintenanceKind.VerifyData) > now.AddDays(-checkDays)))
            {
                await MaintenanceQueue.QueueAsync(maintenance, policy.RepositoryId, MaintenanceKind.Check, null, now, cancellationToken);
            }

            if (policy.PruneRules.Count > 0 && !(LastOf(MaintenanceKind.Prune) > now.AddHours(-23)))
            {
                await MaintenanceQueue.QueueAsync(maintenance, policy.RepositoryId, MaintenanceKind.Prune, null, now, cancellationToken);
            }
        }
    }

    /// <summary>Runs one job if its repository is free; <c>true</c> if archives may have changed.</summary>
    private async Task<bool> ExecuteAsync(MaintenanceRun run, CancellationToken cancellationToken)
    {
        var repository = await storage.Store.FindRepositoryAsync(run.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || await archiveAccess.SourceAsync(repository, cancellationToken) is not { } source)
        {
            run.Finish(storage.Now, MaintenanceOutcome.Failed, texts.ServerCannotRead);
            await maintenance.SaveChangesAsync(cancellationToken);
            return false;
        }

        await using var entered = await gate.EnterAsync(repository.Id, TimeSpan.Zero, cancellationToken);
        if (entered is null || repository.IsMoving)
        {
            return false;
        }

        // A mount reads the repository without the lock: changing it underneath would break what it shows.
        if ((await mounts.GetMountsAsync(repository.Id, cancellationToken)).Count > 0)
        {
            if (run.State != MaintenanceState.Waiting || run.Message != RunMaintenanceCommand.WaitingForMount)
            {
                run.Wait(RunMaintenanceCommand.WaitingForMount);
                await maintenance.SaveChangesAsync(cancellationToken);
            }

            return false;
        }

        // Clients first: the job starts when the last connection ended (new ones wait for the job meanwhile).
        await OpenBorgSessionCommandHandler.RemoveDeadSessionsAsync(access, processes, repository.Id, cancellationToken);
        await access.SaveChangesAsync(cancellationToken);
        if ((await access.GetSessionsAsync(repository.Id, cancellationToken)).FirstOrDefault() is { } session)
        {
            if (run.State != MaintenanceState.Waiting || run.Message != session.By)
            {
                // Who is connected; the page says it in the viewer's language.
                run.Wait(session.By);
                await maintenance.SaveChangesAsync(cancellationToken);
            }

            return false;
        }

        run.Start(storage.Now);
        await maintenance.SaveChangesAsync(cancellationToken);
        using var stop = runner.Register(run.Id, cancellationToken);
        var lastSaved = DateTimeOffset.MinValue;
        var progress = new SynchronousProgress(fraction =>
        {
            run.Report(fraction);
            if (storage.Now - lastSaved > ProgressSaveInterval)
            {
                lastSaved = storage.Now;
                maintenance.SaveChangesAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
        });

        var policy = await maintenance.GetPolicyAsync(repository.Id, cancellationToken);
        var changed = false;
        try
        {
            switch (run.Kind)
            {
                case MaintenanceKind.Check or MaintenanceKind.VerifyData:
                {
                    var check = await borg.CheckAsync(source.Target, source.Secrets, run.Kind == MaintenanceKind.VerifyData, progress, stop.Token);
                    run.Finish(storage.Now, check.Ok ? MaintenanceOutcome.Succeeded : MaintenanceOutcome.Failed,
                        check.Ok ? null : string.Join(Environment.NewLine, check.Problems));
                    break;
                }

                case MaintenanceKind.Prune:
                {
                    var deleted = new List<string>();
                    foreach (var rule in policy?.PruneRules ?? [])
                    {
                        deleted.AddRange(await borg.PruneAsync(source.Target, source.Secrets, rule, stop.Token));
                    }

                    changed = deleted.Count > 0;
                    var freed = changed && policy?.CompactAfterDeleting != false ? await borg.CompactAsync(source.Target, source.Secrets, progress, stop.Token) : null;
                    run.Finish(storage.Now, MaintenanceOutcome.Succeeded, Names(deleted), deleted.Count, freed);
                    break;
                }

                case MaintenanceKind.Delete:
                {
                    var names = (await archives.GetArchivesAsync(repository.Id, stop.Token))
                        .Where(a => run.ArchiveIds.Contains(a.BorgId, StringComparer.OrdinalIgnoreCase))
                        .Select(a => a.Name)
                        .ToList();
                    await borg.DeleteAsync(source.Target, source.Secrets, names, stop.Token);
                    changed = names.Count > 0;
                    var freed = changed && policy?.CompactAfterDeleting != false ? await borg.CompactAsync(source.Target, source.Secrets, progress, stop.Token) : null;
                    run.Finish(storage.Now, MaintenanceOutcome.Succeeded, Names(names), names.Count, freed);
                    break;
                }

                default:
                {
                    var freed = await borg.CompactAsync(source.Target, source.Secrets, progress, stop.Token);
                    run.Finish(storage.Now, MaintenanceOutcome.Succeeded, null, null, freed);
                    break;
                }
            }
        }
        catch (BorgReadException exception)
        {
            run.Finish(storage.Now, MaintenanceOutcome.Failed, exception.Message);
            changed = run.Kind is MaintenanceKind.Prune or MaintenanceKind.Delete;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            run.Finish(storage.Now, MaintenanceOutcome.Cancelled, null);
            changed = run.Kind is MaintenanceKind.Prune or MaintenanceKind.Delete;
        }
        finally
        {
            runner.Unregister(run.Id);
        }

        logger.LogInformation("Maintenance {Kind} of repository {Name}: {Outcome}", run.Kind, repository.Name, run.Outcome);
        Report(run);
        await maintenance.SaveChangesAsync(CancellationToken.None);
        await statistics.SaveChangesAsync(CancellationToken.None);
        return changed;
    }

    /// <summary>The deleted archives' names (the page adds how many and the space freed, in the viewer's language).</summary>
    private static string? Names(IReadOnlyList<string> deleted) =>
        deleted.Count == 0 ? null : string.Join(", ", deleted.Take(20)) + (deleted.Count > 20 ? ", …" : string.Empty);

    /// <summary>The job in the statistics, like an app's report (checks, prunes and compacts count the same).</summary>
    private void Report(MaintenanceRun run)
    {
        if (run.Outcome == MaintenanceOutcome.Cancelled && run.Kind is not (MaintenanceKind.Check or MaintenanceKind.VerifyData))
        {
            return;
        }

        var kind = run.Kind switch
        {
            MaintenanceKind.Check or MaintenanceKind.VerifyData => AppReportKind.Check,
            MaintenanceKind.Compact => AppReportKind.Compact,
            _ => AppReportKind.Prune,
        };
        var outcome = run.Outcome switch
        {
            MaintenanceOutcome.Succeeded => AppReportOutcome.Succeeded,
            MaintenanceOutcome.Warnings => AppReportOutcome.Warnings,
            MaintenanceOutcome.Cancelled => AppReportOutcome.Cancelled,
            _ => AppReportOutcome.Failed,
        };
        statistics.Add(AppReport.Create(
            run.RepositoryId,
            run.RequestedByUserId ?? string.Empty,
            ServerBy,
            storage.Now,
            kind,
            outcome,
            run.StartedAt ?? storage.Now,
            ((run.EndedAt ?? storage.Now) - (run.StartedAt ?? storage.Now)).TotalSeconds,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            run.Outcome == MaintenanceOutcome.Succeeded ? null : run.Message));
    }

    /// <summary>Reports right away on the reporting thread (borg's progress comes in order).</summary>
    private sealed class SynchronousProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
