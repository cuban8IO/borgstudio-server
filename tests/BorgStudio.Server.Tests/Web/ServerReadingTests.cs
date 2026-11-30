using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using BorgStudio.Server.Application.Abstractions.Accounts;
using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Access;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Application.Users;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Storage;
using BorgStudio.Server.Domain.Users;
using BorgStudio.Server.Tests.Domain;

using Microsoft.Extensions.DependencyInjection;

namespace BorgStudio.Server.Tests.Web;

/// <summary>The server reading repositories itself with a passphrase their owner or an administrator stored.</summary>
public sealed class ServerReadingTests
{
    private static readonly string FirstId = new('a', 64);
    private static readonly string SecondId = new('b', 64);
    private static readonly string ThirdId = new('c', 64);

    [Fact]
    public async Task StoringThePassphrase_ChecksIt_ThenTheServerListsTheArchivesWithDetails()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        var now = server.Clock.GetUtcNow();
        server.Borg.Add(id, "secret",
        [
            new(FirstId, "laptop-1", now.AddDays(-1)) { Hostname = "laptop", Username = "me", OriginalBytes = 9_000, CompressedBytes = 5_000, Files = 11, DurationSeconds = 60 },
            new(SecondId, "laptop-2", now.AddHours(-1)) { Hostname = "laptop", Username = "me", Comment = "before the update", OriginalBytes = 10_000, Files = 12 },
        ]);

        var off = (await Run.QueryAsync(server, new GetServerReadingQuery(adminId, id)))!;
        Assert.False(off.Enabled);
        Assert.True(off.CanManage);

        var wrong = await Run.SendAsync(server, new StoreRepositoryKeyCommand(adminId, id, "guess", null));
        Assert.Contains("passphrase", Assert.Single(wrong.Errors), StringComparison.OrdinalIgnoreCase);
        Assert.False((await Run.QueryAsync(server, new GetServerReadingQuery(adminId, id)))!.Enabled);

        server.Borg.Calls.Clear();
        Assert.True((await Run.SendAsync(server, new StoreRepositoryKeyCommand(adminId, id, "secret", null))).Succeeded);

        var on = (await Run.QueryAsync(server, new GetServerReadingQuery(adminId, id)))!;
        Assert.True(on.Enabled);
        Assert.Equal("admin", on.StoredBy);
        Assert.NotNull(on.LastReadAt);
        Assert.Null(on.LastError);

        var archives = (await Run.QueryAsync(server, new GetRepositoryArchivesQuery(adminId, id)))!;
        Assert.True(archives.ReadByServer);
        Assert.Equal(["laptop-2", "laptop-1"], archives.Archives.Select(a => a.Name));
        Assert.Equal(("before the update", "laptop", 10_000L), (archives.Archives[0].Comment, archives.Archives[0].Hostname, archives.Archives[0].OriginalBytes));
        Assert.Equal((60.0, 11L), (archives.Archives[1].DurationSeconds!.Value, archives.Archives[1].Files!.Value));
        // borg list, then borg info for the newest archives without details.
        Assert.Equal([(id, "list"), (id, "info 2")], server.Borg.Calls);

        // Stored encrypted: the database never holds the passphrase itself.
        using (var scope = server.Services.CreateScope())
        {
            var key = (await scope.ServiceProvider.GetRequiredService<IArchiveListStore>().GetKeyAsync(id, CancellationToken.None))!;
            Assert.DoesNotContain("secret", key.ProtectedPassphrase, StringComparison.Ordinal);
            Assert.Equal("secret", scope.ServiceProvider.GetRequiredService<IRepositoryKeyProtector>().Unprotect(key.ProtectedPassphrase));
        }

        // Details already known are not asked for again.
        server.Borg.Calls.Clear();
        Assert.Equal(ServerReadOutcome.Read, (await Run.SendAsync(server, new ReadRepositoryArchivesCommand(adminId, id))).Outcome);
        Assert.Equal([(id, "list")], server.Borg.Calls);
    }

    [Fact]
    public async Task AfterAConnectionEnds_TheServerReadsAgain_AndWaitsWhileOneIsOpen()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        var now = server.Clock.GetUtcNow();
        server.Borg.Add(id, "secret", [new(FirstId, "laptop-1", now.AddDays(-1)) { OriginalBytes = 1 }]);
        Assert.True((await Run.SendAsync(server, new StoreRepositoryKeyCommand(adminId, id, "secret", null))).Succeeded);
        Assert.Empty(await Run.QueryAsync(server, new GetRepositoriesToReadQuery()));

        // A backup: while its connection is open, the server does not read.
        await Run.SendAsync(server, new AddSshKeyCommand(adminId, id, "borgmatic", AccessRulesTests.PublicKey));
        var key = Assert.Single(await Run.QueryAsync(server, new GetSshKeysQuery(adminId, id)));
        server.Clock.Advance(TimeSpan.FromMinutes(1));
        var plan = await Run.SendAsync(server, new OpenBorgSessionCommand(key.Id, Environment.ProcessId));
        server.Borg.SetArchives(id, [new(FirstId, "laptop-1", now.AddDays(-1)) { OriginalBytes = 1 }, new(SecondId, "laptop-2", now) { OriginalBytes = 2 }]);
        var busy = await Run.SendAsync(server, new ReadRepositoryArchivesCommand(adminId, id));
        Assert.Equal(ServerReadOutcome.Busy, busy.Outcome);

        server.Clock.Advance(TimeSpan.FromMinutes(2));
        await Run.SendAsync(server, new CloseBorgSessionCommand(plan.SessionId, 100, 10, 0));

        // The connection ended after the last reading: the worker reads the repository again.
        Assert.Equal([id], await Run.QueryAsync(server, new GetRepositoriesToReadQuery()));
        Assert.Equal(ServerReadOutcome.Read, (await Run.SendAsync(server, new ReadRepositoryArchivesCommand(null, id))).Outcome);
        Assert.Equal(["laptop-2", "laptop-1"], (await Run.QueryAsync(server, new GetRepositoryArchivesQuery(adminId, id)))!.Archives.Select(a => a.Name));
        Assert.Empty(await Run.QueryAsync(server, new GetRepositoriesToReadQuery()));

        // Someone (another process) holds the repository's gate: no reading now either.
        await using (await server.Services.GetRequiredService<IRepositoryGate>().EnterAsync(id, TimeSpan.Zero, CancellationToken.None))
        {
            Assert.Equal(ServerReadOutcome.Busy, (await Run.SendAsync(server, new ReadRepositoryArchivesCommand(adminId, id))).Outcome);
        }
    }

    [Fact]
    public async Task OnlyOwnersAndAdministrators_StoreOrDelete_AndAppReportsWaitMeanwhile()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var aliceId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "alice", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        var bobId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "bob", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        var id = await Run.CreateRepositoryAsync(server, aliceId, "laptop");
        await Run.SendAsync(server, new ShareRepositoryCommand(aliceId, id, "bob", RepositoryAccess.Full));
        var now = server.Clock.GetUtcNow();
        server.Borg.Add(id, "secret", [new(FirstId, "laptop-1", now.AddDays(-1)) { OriginalBytes = 1 }]);

        // Bob, with full access, may not; the owner may.
        Assert.False((await Run.SendAsync(server, new StoreRepositoryKeyCommand(bobId, id, "secret", null))).Succeeded);
        Assert.False((await Run.QueryAsync(server, new GetServerReadingQuery(bobId, id)))!.CanManage);
        Assert.True((await Run.SendAsync(server, new StoreRepositoryKeyCommand(aliceId, id, "secret", null))).Succeeded);
        var bobSees = (await Run.QueryAsync(server, new GetServerReadingQuery(bobId, id)))!;
        Assert.True(bobSees.Enabled);
        Assert.Equal("alice", bobSees.StoredBy);
        Assert.Equal(ServerReadOutcome.Read, (await Run.SendAsync(server, new ReadRepositoryArchivesCommand(bobId, id))).Outcome);

        // While the server reads it, an app's list does not replace the server's.
        await Run.SendAsync(server, new ReportArchiveListCommand(bobId, "desktop", id, [new(ThirdId, "desktop-1", now)]));
        Assert.Equal(["laptop-1"], (await Run.QueryAsync(server, new GetRepositoryArchivesQuery(bobId, id)))!.Archives.Select(a => a.Name));

        Assert.False((await Run.SendAsync(server, new RemoveRepositoryKeyCommand(bobId, id))).Succeeded);
        Assert.True((await Run.SendAsync(server, new RemoveRepositoryKeyCommand(adminId, id))).Succeeded);
        Assert.False((await Run.QueryAsync(server, new GetServerReadingQuery(aliceId, id)))!.Enabled);
        Assert.Equal(ServerReadOutcome.NoKey, (await Run.SendAsync(server, new ReadRepositoryArchivesCommand(aliceId, id))).Outcome);

        // Without the passphrase the apps' lists count again.
        await Run.SendAsync(server, new ReportArchiveListCommand(bobId, "desktop", id, [new(ThirdId, "desktop-1", now)]));
        var reported = (await Run.QueryAsync(server, new GetRepositoryArchivesQuery(bobId, id)))!;
        Assert.False(reported.ReadByServer);
        Assert.Equal(["desktop-1"], reported.Archives.Select(a => a.Name));
    }

    [Fact]
    public async Task KeyfileRepositories_NeedTheirKey_AndServersWithoutBorgCannotRead()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        const string Key = "BORG_KEY 0123456789abcdef\nhqlhbGdvcml0aG2mc2hhMjU2\n";
        server.Borg.Add(id, "secret", [new(FirstId, "laptop-1", server.Clock.GetUtcNow()) { OriginalBytes = 1 }], keyFile: Key);

        var missing = await Run.SendAsync(server, new StoreRepositoryKeyCommand(adminId, id, "secret", null));
        Assert.Contains("borg key export", Assert.Single(missing.Errors), StringComparison.Ordinal);
        var invalid = await Run.SendAsync(server, new StoreRepositoryKeyCommand(adminId, id, "secret", "not a key"));
        Assert.Contains("BORG_KEY", Assert.Single(invalid.Errors), StringComparison.Ordinal);
        Assert.True((await Run.SendAsync(server, new StoreRepositoryKeyCommand(adminId, id, "secret", Key))).Succeeded);
        Assert.Equal(ServerReadOutcome.Read, (await Run.SendAsync(server, new ReadRepositoryArchivesCommand(adminId, id))).Outcome);

        server.Borg.IsAvailable = false;
        Assert.False((await Run.QueryAsync(server, new GetServerReadingQuery(adminId, id)))!.Available);
        Assert.Equal(ServerReadOutcome.Failed, (await Run.SendAsync(server, new ReadRepositoryArchivesCommand(adminId, id))).Outcome);
        Assert.False((await Run.SendAsync(server, new StoreRepositoryKeyCommand(adminId, id, "secret", Key))).Succeeded);
    }

    [Fact]
    public async Task TheApp_StoresAndDeletesThePassphrase_ThroughTheInterface()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        server.Borg.Add(id, "secret", [new(FirstId, "laptop-1", server.Clock.GetUtcNow())]);
        var started = await Run.SendAsync(server, new StartPairingCommand("laptop", "Linux", "0.6.0"));
        await Run.SendAsync(server, new DecidePairingCommand(adminId, started.UserCode, true));
        var token = (await Run.SendAsync(server, new CompletePairingCommand(started.PairingCode))).Token;
        using var app = server.CreateClient();
        app.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var before = await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}");
        Assert.False(before.GetProperty("serverReads").GetBoolean());
        Assert.True(before.GetProperty("canManageServerReading").GetBoolean());

        using (var wrong = await app.PutAsJsonAsync($"/api/v1/repositories/{id}/key", new { passphrase = "guess" }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        }

        using (var stored = await app.PutAsJsonAsync($"/api/v1/repositories/{id}/key", new { passphrase = "secret" }))
        {
            Assert.Equal(HttpStatusCode.NoContent, stored.StatusCode);
        }

        Assert.True((await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}")).GetProperty("serverReads").GetBoolean());
        using (var removed = await app.DeleteAsync($"/api/v1/repositories/{id}/key"))
        {
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        }

        Assert.False((await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}")).GetProperty("serverReads").GetBoolean());
    }

    [Fact]
    public async Task ThePage_ShowsWhetherTheServerReads()
    {
        using var server = new TestServer();
        using var admin = await SignInTests.CompleteSetupAsync(server, twoFactor: false);
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        server.Borg.Add(id, "secret", [new(FirstId, "laptop-2026-11-30", server.Clock.GetUtcNow())]);
        var german = new Browser(admin.Client, "de-DE");

        var off = (await german.GetAsync($"/repositories/{id}")).Text;
        Assert.Contains("Server liest mit", off);
        Assert.Contains("Passphrase hinterlegen", off);

        await Run.SendAsync(server, new StoreRepositoryKeyCommand(adminId, id, "secret", null));
        var on = (await german.GetAsync($"/repositories/{id}")).Text;
        Assert.Contains("Passphrase löschen", on);
        Assert.Contains("Vom Server selbst gelesen", on);
        Assert.Contains("laptop-2026-11-30", on);
        Assert.Contains("Aktualisieren", on);
    }
}
