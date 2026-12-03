using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

using BorgStudio.Server.Application.Abstractions.Maintenance;
using BorgStudio.Server.Application.Abstractions.Notifications;
using BorgStudio.Server.Application.Access;
using BorgStudio.Server.Application.Monitoring;
using BorgStudio.Server.Application.Notifications;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Application.Users;
using BorgStudio.Server.Domain.Maintenance;
using BorgStudio.Server.Domain.Monitoring;
using BorgStudio.Server.Domain.Notifications;
using BorgStudio.Server.Domain.Storage;
using BorgStudio.Server.Domain.Users;

using Microsoft.Extensions.DependencyInjection;

namespace BorgStudio.Server.Tests.Web;

/// <summary>How the server notices backups that stop, fail or run out of space, and whom it tells.</summary>
public sealed class MonitoringTests
{
    private static async Task<(TestServer Server, string AdminId)> ServerAsync()
    {
        var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        return (server, await SignInTests.AdminIdAsync(server));
    }

    private static async Task<string> UserAsync(TestServer server, string adminId, string name) =>
        (await Run.SendAsync(server, new CreateUserCommand(adminId, name, null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;

    private static async Task<HttpClient> PairedAppAsync(TestServer server, string userId, string name)
    {
        var started = await Run.SendAsync(server, new StartPairingCommand(name, "Linux", "0.7.0"));
        await Run.SendAsync(server, new DecidePairingCommand(userId, started.UserCode, true));
        var token = (await Run.SendAsync(server, new CompletePairingCommand(started.PairingCode))).Token;
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>The user hears about everything through a webhook named after them.</summary>
    private static async Task HookAsync(TestServer server, string userId, string name) =>
        Assert.True((await Run.SendAsync(server, new SaveWebhookCommand(userId, null, name, WebhookFormat.Json, $"https://hooks.example.org/{name}", null, null))).Succeeded);

    private static IReadOnlyList<NotificationMessage> To(TestServer server, string name, NotificationKind? kind = null)
    {
        lock (server.Notifications)
        {
            return [.. server.Notifications.Posts
                .Where(p => p.Url == $"https://hooks.example.org/{name}" && (kind is null ? p.Message.Kind != NotificationKind.Summary : p.Message.Kind == kind))
                .Select(p => p.Message)];
        }
    }

    private static Task MonitorAsync(TestServer server) => Run.SendAsync(server, new RunMonitoringCommand());

    private static async Task PutJobsAsync(HttpClient app, Guid repositoryId, params object[] jobs)
    {
        using var response = await app.PutAsJsonAsync($"/api/v1/repositories/{repositoryId}/jobs", new { jobs });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task ReportAsync(HttpClient app, Guid repositoryId, string outcome, DateTimeOffset startedAt, object? job, string? message = null)
    {
        using var response = await app.PostAsJsonAsync($"/api/v1/repositories/{repositoryId}/reports", new
        {
            kind = "backup",
            outcome,
            startedAt,
            durationSeconds = 60,
            message,
            job,
        });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task AJobThatMissesItsSchedule_IsOverdue_UntilItBacksUpAgain()
    {
        var (server, adminId) = await ServerAsync();
        using var _ = server;
        await HookAsync(server, adminId, "admin");
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        using var app = await PairedAppAsync(server, adminId, "laptop");
        var now = server.Clock.GetUtcNow();

        await PutJobsAsync(app, id, new { id = "job-1", name = "Documents", nextRunAt = now.AddHours(1), overdueDays = 0 });
        await MonitorAsync(server);
        Assert.Empty(To(server, "admin"));
        Assert.Empty(await Run.QueryAsync(server, new GetProblemsQuery(adminId)));

        // Within the tolerance of 6 hours it is still on time.
        server.Clock.Advance(TimeSpan.FromHours(6.5));
        await MonitorAsync(server);
        Assert.Empty(To(server, "admin"));

        server.Clock.Advance(TimeSpan.FromHours(1));
        await MonitorAsync(server);
        var told = Assert.Single(To(server, "admin"));
        Assert.Equal(NotificationKind.Problem, told.Kind);
        Assert.Equal(NotificationEvent.Overdue, told.Event);
        Assert.Equal("Overdue: Documents on laptop", told.Title);
        Assert.StartsWith("laptop should have backed up “Documents” into admin/laptop at ", told.Body);
        Assert.EndsWith("No backup yet.", told.Body);
        Assert.Equal(("Documents", "laptop", "admin/laptop", id), (told.Job, told.Device, told.Repository, told.RepositoryId));

        // Told once; an app that starts again later reports a later time – the missed one stays.
        await PutJobsAsync(app, id, new { id = "job-1", name = "Documents", nextRunAt = server.Clock.GetUtcNow().AddDays(1), overdueDays = 0 });
        await MonitorAsync(server);
        Assert.Single(To(server, "admin"));
        var problem = Assert.Single(await Run.QueryAsync(server, new GetProblemsQuery(adminId, id)));
        Assert.Equal(ProblemKind.JobOverdue, problem.Kind);
        var monitoring = (await Run.QueryAsync(server, new GetRepositoryMonitoringQuery(adminId, id)))!;
        Assert.True(Assert.Single(monitoring.Jobs).Overdue);

        // A backup that works ends it.
        await ReportAsync(app, id, "succeeded", server.Clock.GetUtcNow(),
            new { id = "job-1", name = "Documents", nextRunAt = server.Clock.GetUtcNow().AddDays(1), overdueDays = 0 });
        await MonitorAsync(server);
        var recovered = To(server, "admin")[^1];
        Assert.Equal(NotificationKind.Recovered, recovered.Kind);
        Assert.Equal("OK again: Documents on laptop", recovered.Title);
        Assert.Empty(await Run.QueryAsync(server, new GetProblemsQuery(adminId)));
        Assert.False(Assert.Single((await Run.QueryAsync(server, new GetRepositoryMonitoringQuery(adminId, id)))!.Jobs).Overdue);

        // Its days without a backup count as well.
        await PutJobsAsync(app, id, new { id = "job-1", name = "Documents", nextRunAt = (DateTimeOffset?)null, overdueDays = 3 });
        server.Clock.Advance(TimeSpan.FromDays(3.5));
        await MonitorAsync(server);
        var days = To(server, "admin")[^1];
        Assert.Equal(NotificationKind.Problem, days.Kind);
        Assert.StartsWith("laptop has not backed up “Documents” into admin/laptop for more than 3 days. Last backup: ", days.Body);

        // A job the app no longer has is forgotten, silently.
        await PutJobsAsync(app, id);
        await MonitorAsync(server);
        Assert.Equal(NotificationKind.Problem, To(server, "admin")[^1].Kind);
        Assert.Empty(await Run.QueryAsync(server, new GetProblemsQuery(adminId)));

        using var invalid = await app.PutAsJsonAsync($"/api/v1/repositories/{id}/jobs", new { jobs = new[] { new { id = "", name = "x" } } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task FailedBackups_AndFailedMaintenance_AreTold_AndTheirRecovery()
    {
        var (server, adminId) = await ServerAsync();
        using var _ = server;
        await HookAsync(server, adminId, "admin");
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        using var app = await PairedAppAsync(server, adminId, "laptop");
        var job = new { id = "job-1", name = "Documents", nextRunAt = server.Clock.GetUtcNow().AddDays(1), overdueDays = 0 };

        await ReportAsync(app, id, "failed", server.Clock.GetUtcNow(), job, "Connection closed by remote host");
        await MonitorAsync(server);
        var failed = Assert.Single(To(server, "admin"));
        Assert.Equal(NotificationEvent.BackupFailed, failed.Event);
        Assert.Equal("Backup failed: Documents on laptop", failed.Title);
        Assert.EndsWith("\n\nConnection closed by remote host", failed.Body);

        // Warnings and skipped runs say nothing new; a backup that works ends it.
        await ReportAsync(app, id, "skipped", server.Clock.GetUtcNow().AddMinutes(1), job);
        await MonitorAsync(server);
        Assert.Single(To(server, "admin"));
        await ReportAsync(app, id, "warnings", server.Clock.GetUtcNow().AddMinutes(2), job);
        await MonitorAsync(server);
        Assert.Equal("OK again: Documents on laptop", To(server, "admin")[^1].Title);

        // Apps that do not name their job yet: per computer.
        await ReportAsync(app, id, "failed", server.Clock.GetUtcNow().AddMinutes(3), null);
        await MonitorAsync(server);
        Assert.Equal("Backup failed: laptop into admin/laptop", To(server, "admin")[^1].Title);

        // The server's own maintenance.
        using (var scope = server.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IMaintenanceStore>();
            var run = MaintenanceRun.Queue(id, MaintenanceKind.Check, null, server.Clock.GetUtcNow());
            run.Finish(server.Clock.GetUtcNow(), MaintenanceOutcome.Failed, "Index object count mismatch.");
            store.Add(run);
            await store.SaveChangesAsync(CancellationToken.None);
        }

        await MonitorAsync(server);
        var maintenance = To(server, "admin")[^1];
        Assert.Equal(NotificationEvent.MaintenanceFailed, maintenance.Event);
        Assert.Equal("Check failed: admin/laptop", maintenance.Title);
        Assert.Contains("Index object count mismatch.", maintenance.Body);
        Assert.Equal(2, (await Run.QueryAsync(server, new GetProblemsQuery(adminId, id))).Count);

        using (var scope = server.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IMaintenanceStore>();
            server.Clock.Advance(TimeSpan.FromMinutes(5));
            var run = MaintenanceRun.Queue(id, MaintenanceKind.VerifyData, null, server.Clock.GetUtcNow());
            run.Finish(server.Clock.GetUtcNow(), MaintenanceOutcome.Succeeded, null);
            store.Add(run);
            await store.SaveChangesAsync(CancellationToken.None);
        }

        await MonitorAsync(server);
        Assert.Equal("OK again: admin/laptop", To(server, "admin")[^1].Title);
    }

    [Fact]
    public async Task StorageRunningLow_IsToldAt90Percent_AndOverBelow85()
    {
        var (server, adminId) = await ServerAsync();
        using var _ = server;
        await HookAsync(server, adminId, "admin");
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        Assert.True((await Run.SendAsync(server, new UpdateRepositoryCommand(adminId, id, "laptop", 10_000))).Succeeded);
        var segment = Path.Combine(server.DataDirectory, "repositories", "admin", "laptop", "segment");

        async Task FillAsync(int bytes)
        {
            File.WriteAllBytes(segment, new byte[bytes]);
            await Run.SendAsync(server, new MeasureRepositoryCommand(adminId, id));
            await MonitorAsync(server);
        }

        await FillAsync(8_900);
        Assert.Empty(To(server, "admin"));

        await FillAsync(9_500);
        var low = Assert.Single(To(server, "admin"));
        Assert.Equal(NotificationEvent.StorageLow, low.Event);
        Assert.Equal("Storage running low: admin/laptop", low.Title);
        Assert.StartsWith("admin/laptop uses ", low.Body);

        await FillAsync(8_800);
        Assert.Single(To(server, "admin"));

        await FillAsync(8_000);
        Assert.Equal("OK again: admin/laptop", To(server, "admin")[^1].Title);
    }

    [Fact]
    public async Task OwnersAndAdministratorsHear_AndThoseWithSharesAboutTheirComputersIfTheyAsk()
    {
        var (server, adminId) = await ServerAsync();
        using var _ = server;
        var aliceId = await UserAsync(server, adminId, "alice");
        var bobId = await UserAsync(server, adminId, "bob");
        var carolId = await UserAsync(server, adminId, "carol");
        foreach (var (userId, name) in new[] { (adminId, "admin"), (aliceId, "alice"), (bobId, "bob"), (carolId, "carol") })
        {
            await HookAsync(server, userId, name);
        }

        var id = await Run.CreateRepositoryAsync(server, aliceId, "photos");
        await Run.SendAsync(server, new ShareRepositoryCommand(aliceId, id, "bob", RepositoryAccess.Full));
        using var bobs = await PairedAppAsync(server, bobId, "bobs-pc");

        await ReportAsync(bobs, id, "failed", server.Clock.GetUtcNow(), new { id = "j", name = "Pictures", overdueDays = 0 });
        await MonitorAsync(server);
        Assert.Equal("Backup failed: Pictures on bobs-pc", Assert.Single(To(server, "alice")).Title);
        Assert.Single(To(server, "admin"));
        Assert.Empty(To(server, "bob"));
        Assert.Empty(To(server, "carol"));

        // Bob sees it on the pages anyway (his computer), Carol does not.
        Assert.Single(await Run.QueryAsync(server, new GetProblemsQuery(bobId)));
        Assert.Empty(await Run.QueryAsync(server, new GetProblemsQuery(carolId)));

        // Bob asks for messages about shared repositories; the administrator only wants their own.
        Assert.True((await Run.SendAsync(server, new SaveNotificationSettingsCommand(
            bobId, true, null, NotificationSettings.AllEvents, NotificationSettings.DefaultSummaryTime, true, true, "en"))).Succeeded);
        Assert.True((await Run.SendAsync(server, new SaveNotificationSettingsCommand(
            adminId, true, null, NotificationSettings.AllEvents, NotificationSettings.DefaultSummaryTime, false, false, "en"))).Succeeded);
        await ReportAsync(bobs, id, "succeeded", server.Clock.GetUtcNow().AddMinutes(1), new { id = "j", name = "Pictures", overdueDays = 0 });
        await MonitorAsync(server);
        Assert.Equal("OK again: Pictures on bobs-pc", Assert.Single(To(server, "bob")).Title);
        Assert.Equal(2, To(server, "alice").Count);
        Assert.Single(To(server, "admin"));

        // Alice does not want to hear about failed backups.
        Assert.True((await Run.SendAsync(server, new SaveNotificationSettingsCommand(
            aliceId, true, null, [NotificationEvent.Overdue], NotificationSettings.DefaultSummaryTime, true, false, "en"))).Succeeded);
        await ReportAsync(bobs, id, "failed", server.Clock.GetUtcNow().AddMinutes(2), new { id = "j", name = "Pictures", overdueDays = 0 });
        await MonitorAsync(server);
        Assert.Equal(2, To(server, "alice").Count);
        Assert.Equal(2, To(server, "bob").Count);
    }

    [Fact]
    public async Task TheDailySummary_ComesOnceADay_InTheUsersLanguage_WhileProblemsLast()
    {
        var (server, adminId) = await ServerAsync();
        using var _ = server;
        await HookAsync(server, adminId, "admin");
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        Assert.True((await Run.SendAsync(server, new SetRepositoryMonitoringCommand(adminId, id, 6, 2))).Succeeded);

        // The summary is due from its time on.
        async Task SummaryNowAsync()
        {
            var local = TimeZoneInfo.ConvertTime(server.Clock.GetUtcNow(), server.Clock.LocalTimeZone);
            Assert.True((await Run.SendAsync(server, new SaveNotificationSettingsCommand(
                adminId, true, null, NotificationSettings.AllEvents, TimeOnly.FromDateTime(local.DateTime), true, false, "de"))).Succeeded);
        }

        // Nothing wrong: no summary.
        await SummaryNowAsync();
        await MonitorAsync(server);
        Assert.Empty(To(server, "admin", NotificationKind.Summary));

        server.Clock.Advance(TimeSpan.FromDays(2.1));
        await SummaryNowAsync();
        await MonitorAsync(server);
        var problem = Assert.Single(To(server, "admin"));
        Assert.Equal("Überfällig: admin/laptop", problem.Title);
        Assert.Equal("In admin/laptop wurde seit mehr als 2 Tagen nichts gesichert. Noch keine Sicherung.", problem.Body);
        var summary = Assert.Single(To(server, "admin", NotificationKind.Summary));
        Assert.Equal("Test Server: 1 offenes Problem", summary.Title);
        Assert.StartsWith("• Überfällig: admin/laptop (seit ", summary.Body);

        await MonitorAsync(server);
        Assert.Single(To(server, "admin", NotificationKind.Summary));
        server.Clock.Advance(TimeSpan.FromDays(1));
        await MonitorAsync(server);
        Assert.Equal(2, To(server, "admin", NotificationKind.Summary).Count);
    }

    [Fact]
    public async Task OwnersSetTheToleranceAndTheDays_OthersCannot()
    {
        var (server, adminId) = await ServerAsync();
        using var _ = server;
        var aliceId = await UserAsync(server, adminId, "alice");
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        await Run.SendAsync(server, new ShareRepositoryCommand(adminId, id, "alice", RepositoryAccess.Full));

        var defaults = (await Run.QueryAsync(server, new GetRepositoryMonitoringQuery(adminId, id)))!;
        Assert.Equal((true, 6, (int?)null), (defaults.CanManage, defaults.ToleranceHours, defaults.AlertAfterDays));
        Assert.False((await Run.QueryAsync(server, new GetRepositoryMonitoringQuery(aliceId, id)))!.CanManage);

        Assert.Equal("The tolerance can be 1 to 168 hours, the days 1 to 365.",
            Assert.Single((await Run.SendAsync(server, new SetRepositoryMonitoringCommand(adminId, id, 0, null))).Errors));
        Assert.True((await Run.SendAsync(server, new SetRepositoryMonitoringCommand(adminId, id, 12, 7))).Succeeded);
        var changed = (await Run.QueryAsync(server, new GetRepositoryMonitoringQuery(adminId, id)))!;
        Assert.Equal((12, (int?)7), (changed.ToleranceHours, changed.AlertAfterDays));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run.SendAsync(server, new SetRepositoryMonitoringCommand(aliceId, id, 6, null)));
    }

    [Fact]
    public async Task ThePages_ShowOpenProblemsAndTheReportedJobs()
    {
        using var server = new TestServer();
        using var admin = await SignInTests.CompleteSetupAsync(server, twoFactor: false);
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        using var app = await PairedAppAsync(server, adminId, "laptop");
        await ReportAsync(app, id, "failed", server.Clock.GetUtcNow(), new { id = "job-1", name = "Dokumente", overdueDays = 0 }, "Permission denied");
        await MonitorAsync(server);
        var german = new Browser(admin.Client, "de-DE");

        var overview = await german.GetAsync("/");
        Assert.Contains("Offene Probleme", overview.Text);
        Assert.Contains("Sicherung fehlgeschlagen: Dokumente auf laptop", overview.Text);

        var page = await german.GetAsync($"/repositories/{id}");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Sicherung fehlgeschlagen: Dokumente auf laptop", page.Text);
        Assert.Contains("Permission denied", page.Text);
        Assert.Contains("Überwachung der Sicherungen", page.Text);
        Assert.Contains("von Hand", page.Text);
        Assert.Contains("Toleranz (Stunden)", page.Text);
    }
}
