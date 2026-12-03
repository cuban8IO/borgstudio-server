using BorgStudio.Server.Application.Abstractions.Notifications;
using BorgStudio.Server.Application.Notifications;
using BorgStudio.Server.Application.Users;
using BorgStudio.Server.Domain.Notifications;
using BorgStudio.Server.Domain.Users;
using BorgStudio.Server.Infrastructure.Persistence;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BorgStudio.Server.Tests.Web;

/// <summary>Where notifications go: the mail server administrators set up, and each user's address and webhooks.</summary>
public sealed class NotificationTests
{
    private static async Task<string> UserAsync(TestServer server, string adminId, string name, string? email) =>
        (await Run.SendAsync(server, new CreateUserCommand(adminId, name, email, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;

    private static async Task<(TestServer Server, string AdminId)> ServerAsync()
    {
        var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        return (server, await SignInTests.AdminIdAsync(server));
    }

    private static async Task<T> ReadAsync<T>(TestServer server, Func<AppDbContext, Task<T>> read)
    {
        using var scope = server.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static Task SetUpMailAsync(TestServer server, string adminId) =>
        Run.SendAsync(server, new SetMailServerCommand(adminId, "smtp.example.org", 465, SmtpSecurity.SslOnConnect, "backup", "mail-secret",
            "BorgStudio <backup@example.org>"));

    [Fact]
    public async Task Administrators_SetUpTheMailServer_WithTheirPasswordEncrypted()
    {
        var (server, adminId) = await ServerAsync();
        using var _ = server;
        Assert.Null(await Run.QueryAsync(server, new GetMailServerQuery(adminId)));

        var invalid = await Run.SendAsync(server, new SetMailServerCommand(adminId, "smtp.example.org", 0, SmtpSecurity.Auto, null, null, "nobody"));
        Assert.Equal(2, invalid.Errors.Count);

        Assert.True((await Run.SendAsync(server, new SetMailServerCommand(
            adminId, " smtp.example.org ", 465, SmtpSecurity.SslOnConnect, "backup", "mail-secret", "BorgStudio <backup@example.org>"))).Succeeded);
        var mail = await Run.QueryAsync(server, new GetMailServerQuery(adminId));
        Assert.Equal(new MailServerInfo("smtp.example.org", 465, SmtpSecurity.SslOnConnect, "backup", true, "BorgStudio <backup@example.org>"), mail);
        var stored = await ReadAsync(server, db => db.ServerSettings.AsNoTracking().SingleAsync());
        Assert.NotNull(stored.Mail!.ProtectedPassword);
        Assert.DoesNotContain("mail-secret", stored.Mail.ProtectedPassword);

        // An empty password field keeps the password; a changed port is saved.
        Assert.True((await Run.SendAsync(server, new SetMailServerCommand(
            adminId, "smtp.example.org", 587, SmtpSecurity.StartTls, "backup", null, "backup@example.org"))).Succeeded);
        Assert.True((await Run.QueryAsync(server, new GetMailServerQuery(adminId)))!.HasPassword);

        // The test goes through the stored server, with the password decrypted.
        Assert.True((await Run.SendAsync(server, new SendTestMailCommand(adminId, "admin@example.org"))).Succeeded);
        var sent = Assert.Single(server.Notifications.Mails);
        Assert.Equal("mail-secret", sent.Password);
        Assert.Equal(587, sent.Server.Port);
        Assert.Equal(["admin@example.org"], sent.Recipients);
        Assert.Equal(NotificationKind.Test, sent.Message.Kind);
        Assert.Contains("Test Server", sent.Message.Title);

        server.Notifications.Failure = "Login failed: 535 wrong password";
        Assert.Equal(["Login failed: 535 wrong password"], (await Run.SendAsync(server, new SendTestMailCommand(adminId, "admin@example.org"))).Errors);

        // Only administrators see and change it.
        var userId = await UserAsync(server, adminId, "anna", null);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run.QueryAsync(server, new GetMailServerQuery(userId)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run.SendAsync(server,
            new SetMailServerCommand(userId, "evil.example.org", 25, SmtpSecurity.None, null, null, "x@example.org")));

        // No host: no mail server.
        Assert.True((await Run.SendAsync(server, new SetMailServerCommand(adminId, " ", 587, SmtpSecurity.Auto, null, null, null))).Succeeded);
        Assert.Null(await Run.QueryAsync(server, new GetMailServerQuery(adminId)));
    }

    [Fact]
    public async Task Users_GetEmailToTheirAccountsAddress_AboutEverything_ByDefault()
    {
        var (server, adminId) = await ServerAsync();
        using var _ = server;
        var userId = await UserAsync(server, adminId, "anna", "anna@example.org");

        var defaults = await Run.QueryAsync(server, new GetNotificationSettingsQuery(userId));
        Assert.True(defaults.EmailEnabled);
        Assert.Null(defaults.EmailAddress);
        Assert.Equal("anna@example.org", defaults.AccountEmail);
        Assert.False(defaults.MailServerConfigured);
        Assert.Equal(NotificationSettings.AllEvents, defaults.Events);
        Assert.Equal(new TimeOnly(8, 0), defaults.SummaryTime);
        Assert.False(defaults.SharedRepositories);
        Assert.False(defaults.IsAdministrator);
        Assert.True((await Run.QueryAsync(server, new GetNotificationSettingsQuery(adminId))).AllRepositories);

        // Without a mail server the test says so.
        Assert.Equal(["No mail server is set up yet. An administrator sets it up under Settings."],
            (await Run.SendAsync(server, new SendTestNotificationCommand(userId, null))).Errors);

        await SetUpMailAsync(server, adminId);
        Assert.True((await Run.SendAsync(server, new SendTestNotificationCommand(userId, null))).Succeeded);
        Assert.Equal(["anna@example.org"], Assert.Single(server.Notifications.Mails).Recipients);

        // Her own address is not copied (it follows the account); another one is kept.
        Assert.True((await Run.SendAsync(server, new SaveNotificationSettingsCommand(
            userId, true, "ANNA@example.org", [NotificationEvent.Overdue, NotificationEvent.BackupFailed, NotificationEvent.Overdue],
            new TimeOnly(18, 30, 15), false, true, "de"))).Succeeded);
        var saved = await Run.QueryAsync(server, new GetNotificationSettingsQuery(userId));
        Assert.Null(saved.EmailAddress);
        Assert.Equal([NotificationEvent.Overdue, NotificationEvent.BackupFailed], saved.Events);
        Assert.Equal(new TimeOnly(18, 30), saved.SummaryTime);
        Assert.True(saved.SharedRepositories);
        Assert.Equal("de", (await ReadAsync(server, db => db.NotificationSettings.AsNoTracking().SingleAsync(s => s.UserId == userId))).Language);

        Assert.Equal(["This is not a valid e-mail address."], (await Run.SendAsync(server, new SaveNotificationSettingsCommand(
            userId, true, "anna(at)example", [], new TimeOnly(8, 0), true, false, "en"))).Errors);
        Assert.True((await Run.SendAsync(server, new SaveNotificationSettingsCommand(
            userId, true, "backups@example.org", [], new TimeOnly(8, 0), true, false, "en"))).Succeeded);
        Assert.True((await Run.SendAsync(server, new SendTestNotificationCommand(userId, null))).Succeeded);
        Assert.Equal(["backups@example.org"], server.Notifications.Mails[^1].Recipients);

        // An account without an address and none entered: nowhere to send to.
        var bob = await UserAsync(server, adminId, "bob", null);
        Assert.Equal(["There is no e-mail address: enter one here or in your account."],
            (await Run.SendAsync(server, new SendTestNotificationCommand(bob, null))).Errors);
    }

    [Fact]
    public async Task Webhooks_KeepTheirUrlAndTokenEncrypted_AndGetTheTest()
    {
        var (server, adminId) = await ServerAsync();
        using var _ = server;

        var noTopic = await Run.SendAsync(server, new SaveWebhookCommand(adminId, null, "Phone", WebhookFormat.Ntfy, "https://ntfy.sh/", null, null));
        Assert.Equal(["The ntfy URL needs the topic at its end, e.g. https://ntfy.sh/my-backups."], noTopic.Errors);
        var invalid = await Run.SendAsync(server, new SaveWebhookCommand(adminId, null, " ", WebhookFormat.Json, "ftp://x", "Bad Header", null));
        Assert.Equal(3, invalid.Errors.Count);

        var added = await Run.SendAsync(server, new SaveWebhookCommand(
            adminId, null, "Phone", WebhookFormat.Ntfy, "https://ntfy.example.org/backups-7f3a", "Authorization", "Bearer tk_secret"));
        Assert.True(added.Succeeded);
        var webhook = Assert.Single((await Run.QueryAsync(server, new GetNotificationSettingsQuery(adminId))).Webhooks);
        Assert.Equal(new WebhookInfo(added.Value, "Phone", WebhookFormat.Ntfy, "https://ntfy.example.org/backups-7f3a", "Authorization", true, true), webhook);

        var stored = Assert.Single((await ReadAsync(server, db => db.NotificationSettings.AsNoTracking().SingleAsync(s => s.UserId == adminId))).Webhooks);
        Assert.DoesNotContain("backups-7f3a", stored.ProtectedUrl);
        Assert.DoesNotContain("tk_secret", stored.ProtectedHeaderValue);

        // Changed without a new token: the token stays.
        Assert.True((await Run.SendAsync(server, new SaveWebhookCommand(
            adminId, added.Value, "Phone", WebhookFormat.Ntfy, "https://ntfy.example.org/backups-new", "Authorization", null))).Succeeded);
        Assert.True((await Run.SendAsync(server, new SendTestNotificationCommand(adminId, added.Value))).Succeeded);
        var post = Assert.Single(server.Notifications.Posts);
        Assert.Equal(("https://ntfy.example.org/backups-new", "Authorization", "Bearer tk_secret"), (post.Url, post.HeaderName, post.HeaderValue));
        Assert.Equal(NotificationKind.Test, post.Message.Kind);

        server.Notifications.Failure = "404 Not Found";
        Assert.Equal(["Phone: 404 Not Found"], (await Run.SendAsync(server, new SendTestNotificationCommand(adminId, added.Value))).Errors);

        Assert.True((await Run.SendAsync(server, new RemoveWebhookCommand(adminId, added.Value))).Succeeded);
        Assert.Empty((await Run.QueryAsync(server, new GetNotificationSettingsQuery(adminId))).Webhooks);
    }

    [Fact]
    public async Task ThePages_ShowTheMailServerAndTheUsersChannels()
    {
        using var server = new TestServer();
        using var admin = await SignInTests.CompleteSetupAsync(server, twoFactor: false);
        var adminId = await SignInTests.AdminIdAsync(server);
        await SetUpMailAsync(server, adminId);
        await Run.SendAsync(server, new SaveWebhookCommand(adminId, null, "Mein Handy", WebhookFormat.Ntfy, "https://ntfy.sh/backups-7f3a", null, null));
        var german = new Browser(admin.Client, "de-DE");

        var settings = await german.GetAsync("/settings");
        Assert.Equal(System.Net.HttpStatusCode.OK, settings.Status);
        Assert.Contains("E-Mail-Versand", settings.Text);
        Assert.Contains("smtp.example.org", settings.Html);
        Assert.DoesNotContain("mail-secret", settings.Html);

        var page = await german.GetAsync("/notifications");
        Assert.Equal(System.Net.HttpStatusCode.OK, page.Status);
        Assert.Contains("Überfällige Sicherungen", page.Text);
        Assert.Contains("Alle Repositories auf diesem Server", page.Text);
        Assert.Contains("Mein Handy", page.Text);
    }

    [Fact]
    public async Task Messages_GoToEveryChannelTheUserSwitchedOn()
    {
        var (server, adminId) = await ServerAsync();
        using var _ = server;
        var userId = await UserAsync(server, adminId, "anna", "anna@example.org");
        await SetUpMailAsync(server, adminId);
        await Run.SendAsync(server, new SaveWebhookCommand(userId, null, "Chat", WebhookFormat.Discord, "https://discord.example.org/api/webhooks/1/x", null, null));
        await Run.SendAsync(server, new SaveWebhookCommand(userId, null, "Off", WebhookFormat.Json, "https://hooks.example.org/off", null, null, Enabled: false));

        using var scope = server.Services.CreateScope();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        var message = new NotificationMessage(NotificationKind.Problem, "Backup failed", "laptop: Documents failed.", server.Clock.GetUtcNow())
        {
            Event = NotificationEvent.BackupFailed,
        };
        Assert.Empty(await notifier.SendAsync(userId, message, CancellationToken.None));
        Assert.Equal(["anna@example.org"], Assert.Single(server.Notifications.Mails).Recipients);
        Assert.Equal(WebhookFormat.Discord, Assert.Single(server.Notifications.Posts).Format);

        server.Notifications.Failure = "unreachable";
        Assert.Equal(["unreachable", "Chat: unreachable"], await notifier.SendAsync(userId, message, CancellationToken.None));
    }
}
