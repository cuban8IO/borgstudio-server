using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using BorgStudio.Server.Application.Access;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Maintenance;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Application.Users;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Maintenance;
using BorgStudio.Server.Domain.Storage;
using BorgStudio.Server.Domain.Users;

namespace BorgStudio.Server.Tests.Web;

/// <summary>The app's side of the server's maintenance: rules of its backup jobs, the check schedule and checks.</summary>
public sealed class MaintenanceApiTests
{
    private static async Task<Guid> ReadRepositoryAsync(TestServer server, string ownerId)
    {
        var id = await Run.CreateRepositoryAsync(server, ownerId, "laptop");
        server.Borg.Add(id, "secret", [new ArchiveFacts(new string('a', 64), "Documents-laptop-1", server.Clock.GetUtcNow())]);
        Assert.True((await Run.SendAsync(server, new StoreRepositoryKeyCommand(ownerId, id, "secret", null))).Succeeded);
        return id;
    }

    private static async Task<HttpClient> AppAsync(TestServer server, string userId, string device)
    {
        var started = await Run.SendAsync(server, new StartPairingCommand(device, "Linux", "0.7.0"));
        await Run.SendAsync(server, new DecidePairingCommand(userId, started.UserCode, true));
        var token = (await Run.SendAsync(server, new CompletePairingCommand(started.PairingCode))).Token;
        var app = server.CreateClient();
        app.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return app;
    }

    private static async Task<string> UserAsync(TestServer server, string adminId, string name) =>
        (await Run.SendAsync(server, new CreateUserCommand(adminId, name, null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;

    private static Task<HttpResponseMessage> SetRuleAsync(HttpClient app, Guid id, string prefix, int daily) =>
        app.PutAsJsonAsync($"/api/v1/repositories/{id}/maintenance/rules", new { prefix, last = 0, daily, weekly = 4, monthly = 0, yearly = 0, withinDays = 0 });

    [Fact]
    public async Task TheOwnersApp_HandsItsRulesAndChecksToTheServer()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await ReadRepositoryAsync(server, adminId);
        using var app = await AppAsync(server, adminId, "laptop");

        var before = await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}/maintenance");
        Assert.True(before.GetProperty("serverMaintains").GetBoolean());
        Assert.True(before.GetProperty("canConfigure").GetBoolean());
        Assert.Equal(0, before.GetProperty("rules").GetArrayLength());

        // The job's rule, set twice: one rule, the newer one.
        using (var first = await SetRuleAsync(app, id, "Documents-laptop-", 7))
        {
            Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        }

        using (await SetRuleAsync(app, id, "Documents-laptop-", 14))
        {
        }

        using (var checks = await app.PutAsJsonAsync($"/api/v1/repositories/{id}/maintenance/checks", new { checkEveryDays = 7, verifyDataEveryDays = (int?)null }))
        {
            Assert.Equal(HttpStatusCode.NoContent, checks.StatusCode);
        }

        var after = await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}/maintenance");
        var rule = Assert.Single(after.GetProperty("rules").EnumerateArray());
        Assert.Equal(("Documents-laptop-", 14, 4, TestServer.AdminName, true),
            (rule.GetProperty("prefix").GetString(), rule.GetProperty("daily").GetInt32(), rule.GetProperty("weekly").GetInt32(),
                rule.GetProperty("createdBy").GetString(), rule.GetProperty("canEdit").GetBoolean()));
        Assert.Equal(7, after.GetProperty("checkEveryDays").GetInt32());

        // Edited on the page, the rule stays the app user's.
        Assert.True((await Run.SendAsync(server, new SetMaintenancePolicyCommand(adminId, id, 7, null,
            [new PruneRule("Documents-laptop-", Daily: 30)], true, null, null))).Succeeded);
        Assert.Equal(adminId, Assert.Single((await Run.QueryAsync(server, new GetMaintenanceQuery(adminId, id)))!.Rules).Rule.CreatedByUserId);

        // A check from the app is queued like one from the page.
        using (var check = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/maintenance/runs", new { kind = "check" }))
        {
            Assert.Equal(HttpStatusCode.NoContent, check.StatusCode);
        }

        var run = Assert.Single((await Run.QueryAsync(server, new GetMaintenanceQuery(adminId, id)))!.Runs);
        Assert.Equal((MaintenanceKind.Check, MaintenanceState.Queued), (run.Kind, run.State));
        using (var unknown = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/maintenance/runs", new { kind = "delete" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        }

        // Removed by the app: the server no longer prunes these archives.
        using (var removed = await app.DeleteAsync($"/api/v1/repositories/{id}/maintenance/rules?prefix=Documents-laptop-"))
        {
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        }

        Assert.Empty((await Run.QueryAsync(server, new GetMaintenanceQuery(adminId, id)))!.Rules);
    }

    [Fact]
    public async Task FullShares_SetTheirOwnRules_AppendOnlySharesNone()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var aliceId = await UserAsync(server, adminId, "alice");
        var bobId = await UserAsync(server, adminId, "bob");
        var carolId = await UserAsync(server, adminId, "carol");
        var id = await ReadRepositoryAsync(server, aliceId);
        await Run.SendAsync(server, new ShareRepositoryCommand(aliceId, id, "bob", RepositoryAccess.Full));
        await Run.SendAsync(server, new ShareRepositoryCommand(aliceId, id, "carol", RepositoryAccess.AppendOnly));
        using var alice = await AppAsync(server, aliceId, "alice-pc");
        using var bob = await AppAsync(server, bobId, "bob-pc");
        using var carol = await AppAsync(server, carolId, "carol-pc");

        using (await SetRuleAsync(alice, id, "Photos-alice-pc-", 7))
        {
        }

        using (var own = await SetRuleAsync(bob, id, "Documents-bob-pc-", 7))
        {
            Assert.Equal(HttpStatusCode.NoContent, own.StatusCode);
        }

        // Bob may not change Alice's rule, nor the schedule.
        using (var others = await SetRuleAsync(bob, id, "Photos-alice-pc-", 1))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, others.StatusCode);
        }

        using (var removeOthers = await bob.DeleteAsync($"/api/v1/repositories/{id}/maintenance/rules?prefix=Photos-alice-pc-"))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, removeOthers.StatusCode);
        }

        using (var schedule = await bob.PutAsJsonAsync($"/api/v1/repositories/{id}/maintenance/checks", new { checkEveryDays = 1 }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, schedule.StatusCode);
        }

        var seenByBob = await bob.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}/maintenance");
        Assert.Equal(
            [("Photos-alice-pc-", "alice", false), ("Documents-bob-pc-", "bob", true)],
            seenByBob.GetProperty("rules").EnumerateArray()
                .Select(r => (r.GetProperty("prefix").GetString(), r.GetProperty("createdBy").GetString(), r.GetProperty("canEdit").GetBoolean())));

        // Carol (append only) cannot prune with borg, so no rules either.
        using (var appendOnly = await SetRuleAsync(carol, id, "Documents-carol-pc-", 7))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, appendOnly.StatusCode);
        }

        // Alice, the owner, may change Bob's rule; it stays Bob's.
        using (await SetRuleAsync(alice, id, "Documents-bob-pc-", 30))
        {
        }

        var bobs = (await Run.QueryAsync(server, new GetMaintenanceQuery(aliceId, id)))!.Rules.Single(r => r.Rule.Prefix == "Documents-bob-pc-");
        Assert.Equal((30, "bob"), (bobs.Rule.Daily, bobs.CreatedBy));
    }
}
