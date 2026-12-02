using System.Net;

using BorgStudio.Server.Application.Abstractions.Maintenance;
using BorgStudio.Server.Application.Access;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Maintenance;
using BorgStudio.Server.Application.Statistics;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Application.Users;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Maintenance;
using BorgStudio.Server.Domain.Statistics;
using BorgStudio.Server.Domain.Storage;
using BorgStudio.Server.Domain.Users;
using BorgStudio.Server.Tests.Domain;

using Microsoft.Extensions.DependencyInjection;

namespace BorgStudio.Server.Tests.Web;

/// <summary>The server's maintenance: checks, prune with rules, deleting archives, compact – and clients waiting for it.</summary>
public sealed class MaintenanceTests
{
    private static string Id(char c) => new(c, 64);

    /// <summary>A repository the server reads, with archives of a laptop (three days) and a desktop.</summary>
    private static async Task<Guid> RepositoryAsync(TestServer server, string ownerId)
    {
        var id = await Run.CreateRepositoryAsync(server, ownerId, "laptop");
        var now = server.Clock.GetUtcNow();
        server.Borg.Add(id, "secret",
        [
            new ArchiveFacts(Id('a'), "laptop-1", now.AddDays(-2)) { OriginalBytes = 1 },
            new ArchiveFacts(Id('b'), "laptop-2", now.AddDays(-1)) { OriginalBytes = 1 },
            new ArchiveFacts(Id('c'), "laptop-3", now) { OriginalBytes = 1 },
            new ArchiveFacts(Id('d'), "desktop-1", now.AddDays(-3)) { OriginalBytes = 1 },
        ]);
        Assert.True((await Run.SendAsync(server, new StoreRepositoryKeyCommand(ownerId, id, "secret", null))).Succeeded);
        return id;
    }

    private static Task<IReadOnlyList<Guid>> RunMaintenanceAsync(TestServer server) => Run.SendAsync(server, new RunMaintenanceCommand());

    private static async Task<MaintenanceItem> LastRunAsync(TestServer server, string userId, Guid id) =>
        (await Run.QueryAsync(server, new GetMaintenanceQuery(userId, id)))!.Runs[0];

    [Fact]
    public async Task ACheck_IsRecorded_ForThePage_TheStatistics_TheOverviewAndTheApp()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);

        Assert.True((await Run.SendAsync(server, new StartMaintenanceCommand(adminId, id, MaintenanceKind.Check))).Succeeded);
        // Asked twice: one job.
        await Run.SendAsync(server, new StartMaintenanceCommand(adminId, id, MaintenanceKind.Check));
        Assert.Equal(MaintenanceState.Queued, Assert.Single((await Run.QueryAsync(server, new GetMaintenanceQuery(adminId, id)))!.Runs).State);

        server.Borg.Calls.Clear();
        Assert.Empty(await RunMaintenanceAsync(server));
        Assert.Equal([(id, "check")], server.Borg.Calls);
        var ok = await LastRunAsync(server, adminId, id);
        Assert.Equal((MaintenanceState.Done, MaintenanceOutcome.Succeeded, "admin"), (ok.State, ok.Outcome, ok.RequestedBy));

        // Damage found: a failed check everywhere it shows.
        server.Clock.Advance(TimeSpan.FromHours(1));
        server.Borg.CheckProblems.Add("segment 12: checksum mismatch");
        await Run.SendAsync(server, new StartMaintenanceCommand(adminId, id, MaintenanceKind.VerifyData));
        await RunMaintenanceAsync(server);
        var failed = await LastRunAsync(server, adminId, id);
        Assert.Equal((MaintenanceKind.VerifyData, MaintenanceOutcome.Failed), (failed.Kind, failed.Outcome));
        Assert.Contains("checksum mismatch", failed.Message, StringComparison.Ordinal);

        var reported = (await Run.QueryAsync(server, new GetRepositoryStatisticsQuery(adminId, id)))!.Reported!;
        Assert.Equal((AppReportOutcome.Failed, RunMaintenanceCommandHandler.ServerBy), (reported.LastCheck!.Outcome, reported.LastCheck.By));
        var row = Assert.Single((await Run.QueryAsync(server, new GetOverviewStatisticsQuery(adminId))).Rows);
        Assert.Equal(OverviewReason.CheckFailed, row.Reason);
        var stats = Assert.Single(await Run.QueryAsync(server, new GetRepositoryStatsQuery(adminId, null, id)));
        Assert.Equal(("failed", true), (stats.LastServerCheck!.Outcome, stats.LastServerCheck.VerifiedData));
        Assert.Null(stats.MaintenanceRunning);
    }

    [Fact]
    public async Task Maintenance_WaitsForClients_AndClientsWaitForIt()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);
        await Run.SendAsync(server, new AddSshKeyCommand(adminId, id, "laptop", AccessRulesTests.PublicKey));
        var key = Assert.Single(await Run.QueryAsync(server, new GetSshKeysQuery(adminId, id)));

        // A backup is connected: the check waits for it.
        var backup = await Run.SendAsync(server, new OpenBorgSessionCommand(key.Id, Environment.ProcessId));
        await Run.SendAsync(server, new StartMaintenanceCommand(adminId, id, MaintenanceKind.Check));
        await RunMaintenanceAsync(server);
        var waiting = await LastRunAsync(server, adminId, id);
        Assert.Equal(MaintenanceState.Waiting, waiting.State);
        Assert.Equal("laptop", waiting.Message);
        await Run.SendAsync(server, new CloseBorgSessionCommand(backup.SessionId, 10, 10, 0));

        // The check runs (held open here); a backup starting now is told to wait.
        server.Borg.HoldCheck = new TaskCompletionSource();
        var running = RunMaintenanceAsync(server);
        for (var i = 0; i < 100 && (await LastRunAsync(server, adminId, id)).State != MaintenanceState.Running; i++)
        {
            await Task.Delay(50);
        }

        var plan = await Run.SendAsync(server, new OpenBorgSessionCommand(key.Id, Environment.ProcessId));
        Assert.Contains("maintenance of the repository is running (check", plan.Waiting, StringComparison.Ordinal);
        Assert.Equal(Guid.Empty, plan.SessionId);
        Assert.Equal("check", Assert.Single(await Run.QueryAsync(server, new GetRepositoryStatsQuery(adminId, null, id))).MaintenanceRunning!.Kind);

        server.Borg.HoldCheck.SetResult();
        await running;
        Assert.Equal(MaintenanceOutcome.Succeeded, (await LastRunAsync(server, adminId, id)).Outcome);
        Assert.Null((await Run.SendAsync(server, new OpenBorgSessionCommand(key.Id, Environment.ProcessId))).Waiting);
    }

    [Fact]
    public async Task Prune_FollowsTheRules_DeleteTakesTheChosen_AndBothCompact()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);

        Assert.False((await Run.SendAsync(server, new StartMaintenanceCommand(adminId, id, MaintenanceKind.Prune))).Succeeded);
        Assert.False((await Run.SendAsync(server, new SetMaintenancePolicyCommand(adminId, id, null, null, [new PruneRule("laptop-")], true, null, null))).Succeeded);
        PruneRule rule = new("laptop-", Last: 1);
        Assert.True((await Run.SendAsync(server, new SetMaintenancePolicyCommand(adminId, id, null, null, [rule], true, 1, 6))).Succeeded);

        var preview = (await Run.QueryAsync(server, new PreviewPruneQuery(adminId, id, [rule])))!;
        Assert.Equal(["laptop-3"], preview.Where(d => d.Concerned && d.Keep).Select(d => d.Name));
        Assert.Equal(["laptop-2", "laptop-1"], preview.Where(d => d.Concerned && !d.Keep).Select(d => d.Name));
        Assert.False(preview.Single(d => d.Name == "desktop-1").Concerned);

        await Run.SendAsync(server, new StartMaintenanceCommand(adminId, id, MaintenanceKind.Prune));
        server.Borg.Calls.Clear();
        Assert.Equal([id], await RunMaintenanceAsync(server));
        Assert.Equal([(id, "prune laptop-*"), (id, "compact")], server.Borg.Calls);
        var pruned = await LastRunAsync(server, adminId, id);
        Assert.Equal((2, 1_500_000L), (pruned.DeletedArchives!.Value, pruned.FreedBytes!.Value));
        Assert.Equal("laptop-2, laptop-1", pruned.Message);

        // The worker reads the archives again afterwards.
        await Run.SendAsync(server, new ReadRepositoryArchivesCommand(null, id));
        var archives = (await Run.QueryAsync(server, new GetRepositoryArchivesQuery(adminId, id)))!.Archives;
        Assert.Equal(["laptop-3", "desktop-1"], archives.Select(a => a.Name));

        // Archives chosen on the page.
        Assert.False((await Run.SendAsync(server, new DeleteArchivesCommand(adminId, id, [Id('z')]))).Succeeded);
        Assert.True((await Run.SendAsync(server, new DeleteArchivesCommand(adminId, id, [Id('d')]))).Succeeded);
        server.Borg.Calls.Clear();
        await RunMaintenanceAsync(server);
        Assert.Equal([(id, "delete desktop-1"), (id, "compact")], server.Borg.Calls);

        // An app pruned: the server compacts.
        await Run.SendAsync(server, new AddAppReportCommand(adminId, "laptop", id, AppReportKind.Prune, AppReportOutcome.Succeeded,
            server.Clock.GetUtcNow(), 3, null, null, null, null, null, null, null, null, null, null));
        server.Borg.Calls.Clear();
        await RunMaintenanceAsync(server);
        Assert.Contains((id, "compact"), server.Borg.Calls);
    }

    [Fact]
    public async Task Schedules_QueueWhatIsDue_InTheirWindow()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);
        var hour = server.Clock.GetUtcNow().Hour;

        // Outside the window nothing starts.
        await Run.SendAsync(server, new SetMaintenancePolicyCommand(adminId, id, 7, null, [new PruneRule("laptop-", Daily: 7)], true, (hour + 2) % 24, (hour + 3) % 24));
        server.Borg.Calls.Clear();
        await RunMaintenanceAsync(server);
        Assert.Empty(server.Borg.Calls);

        // In it: the check and the prune, once.
        await Run.SendAsync(server, new SetMaintenancePolicyCommand(adminId, id, 7, null, [new PruneRule("laptop-", Daily: 7)], true, null, null));
        await RunMaintenanceAsync(server);
        Assert.Contains((id, "check"), server.Borg.Calls);
        Assert.Contains((id, "prune laptop-*"), server.Borg.Calls);
        server.Borg.Calls.Clear();
        await RunMaintenanceAsync(server);
        Assert.Empty(server.Borg.Calls);
        Assert.All((await Run.QueryAsync(server, new GetMaintenanceQuery(adminId, id)))!.Runs, r => Assert.Null(r.RequestedBy));

        // A week later the check is due again; verifying data comes instead when that is due too.
        server.Clock.Advance(TimeSpan.FromDays(8));
        await Run.SendAsync(server, new SetMaintenancePolicyCommand(adminId, id, 7, 30, [], true, null, null));
        server.Borg.Calls.Clear();
        await RunMaintenanceAsync(server);
        Assert.Equal([(id, "check --verify-data")], server.Borg.Calls);
    }

    [Fact]
    public async Task OnlyFullAccess_RunsMaintenance_AndOnlyOwnersAndAdministratorsSetRules()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var aliceId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "alice", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        var bobId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "bob", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        var carolId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "carol", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        var id = await RepositoryAsync(server, aliceId);
        await Run.SendAsync(server, new ShareRepositoryCommand(aliceId, id, "bob", RepositoryAccess.Full));
        await Run.SendAsync(server, new ShareRepositoryCommand(aliceId, id, "carol", RepositoryAccess.AppendOnly));

        var bob = (await Run.QueryAsync(server, new GetMaintenanceQuery(bobId, id)))!;
        Assert.Equal((true, false), (bob.CanRun, bob.CanConfigure));
        Assert.True((await Run.SendAsync(server, new StartMaintenanceCommand(bobId, id, MaintenanceKind.Check))).Succeeded);
        Assert.False((await Run.SendAsync(server, new SetMaintenancePolicyCommand(bobId, id, 7, null, [], true, null, null))).Succeeded);

        var carol = (await Run.QueryAsync(server, new GetMaintenanceQuery(carolId, id)))!;
        Assert.Equal((false, false), (carol.CanRun, carol.CanConfigure));
        Assert.False((await Run.SendAsync(server, new StartMaintenanceCommand(carolId, id, MaintenanceKind.Compact))).Succeeded);
        Assert.False((await Run.SendAsync(server, new DeleteArchivesCommand(carolId, id, [Id('a')]))).Succeeded);

        // Cancelled before it started: it never runs.
        var queued = (await Run.QueryAsync(server, new GetMaintenanceQuery(aliceId, id)))!.Active!;
        await Run.SendAsync(server, new CancelMaintenanceCommand(aliceId, id, queued.Id));
        server.Borg.Calls.Clear();
        await RunMaintenanceAsync(server);
        Assert.Empty(server.Borg.Calls);
        Assert.Equal(MaintenanceOutcome.Cancelled, (await LastRunAsync(server, aliceId, id)).Outcome);
    }

    [Fact]
    public async Task AJobRunningWhenTheServerStopped_Failed()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);
        using (var scope = server.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IMaintenanceStore>();
            var run = MaintenanceRun.Queue(id, MaintenanceKind.Compact, adminId, server.Clock.GetUtcNow());
            run.Start(server.Clock.GetUtcNow());
            store.Add(run);
            await store.SaveChangesAsync(CancellationToken.None);
        }

        await RunMaintenanceAsync(server);
        var failed = await LastRunAsync(server, adminId, id);
        Assert.Equal((MaintenanceState.Done, MaintenanceOutcome.Failed), (failed.State, failed.Outcome));
    }

    [Fact]
    public async Task ThePage_ShowsMaintenance()
    {
        using var server = new TestServer();
        using var admin = await SignInTests.CompleteSetupAsync(server, twoFactor: false);
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);
        await Run.SendAsync(server, new StartMaintenanceCommand(adminId, id, MaintenanceKind.Check));
        await RunMaintenanceAsync(server);

        var page = (await new Browser(admin.Client, "de-DE").GetAsync($"/repositories/{id}")).Text;
        Assert.Contains("Wartung am Server", page);
        Assert.Contains("Jetzt prüfen", page);
        Assert.Contains("Keine Probleme gefunden.", page);
        Assert.Contains("Zeitplan und Regeln", page);
    }

    [Theory]
    [InlineData(0, 0, 2, 0, new[] { "c4", "c3" })]
    [InlineData(0, 0, 0, 2, new[] { "c4", "b2" })]
    [InlineData(1, 1, 0, 0, new[] { "c4", "c3" })]
    public void PrunePlanner_KeepsLikeBorg(int last, int daily, int weekly, int monthly, string[] kept)
    {
        // Two archives on 1 November, one each on 8 and 15 November (weeks apart), one in October.
        var archives = new (string, string, DateTimeOffset)[]
        {
            ("a1", "a1", new DateTimeOffset(2026, 10, 20, 10, 0, 0, TimeSpan.Zero)),
            ("b2", "b2", new DateTimeOffset(2026, 10, 30, 10, 0, 0, TimeSpan.Zero)),
            ("c3", "c3", new DateTimeOffset(2026, 11, 8, 10, 0, 0, TimeSpan.Zero)),
            ("c4", "c4", new DateTimeOffset(2026, 11, 15, 10, 0, 0, TimeSpan.Zero)),
            ("c4.checkpoint", "c4.checkpoint", new DateTimeOffset(2026, 11, 15, 9, 0, 0, TimeSpan.Zero)),
        };
        var plan = PrunePlanner.Plan(archives, [new PruneRule(string.Empty, Last: last, Daily: daily, Weekly: weekly, Monthly: monthly)]);
        Assert.Equal(kept, plan.Where(d => d.Concerned && d.Keep).Select(d => d.Name));
        Assert.False(plan.Single(d => d.Name == "c4.checkpoint").Concerned);
    }

    [Fact]
    public void PrunePlanner_KeepsTheNewestOfEachHour()
    {
        // Rules taken over from apps can keep hourly archives (borg's --keep-hourly).
        var start = new DateTimeOffset(2026, 11, 15, 10, 5, 0, TimeSpan.Zero);
        var archives = new (string, string, DateTimeOffset)[]
        {
            ("h1", "h1", start),
            ("h2", "h2", start.AddMinutes(30)),
            ("h3", "h3", start.AddHours(1)),
            ("h4", "h4", start.AddHours(2)),
        };
        var plan = PrunePlanner.Plan(archives, [new PruneRule(string.Empty, Hourly: 2)]);
        Assert.Equal(["h4", "h3"], plan.Where(d => d.Keep).Select(d => d.Name));
    }
}
