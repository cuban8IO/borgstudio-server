using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

using BorgStudio.Server.Application.Access;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Infrastructure.Persistence;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BorgStudio.Server.Tests.Web;

/// <summary>The archive lists apps report, and the repository page that shows them.</summary>
public sealed class ReportedArchivesTests
{
    private static readonly string FirstId = new('a', 64);
    private static readonly string SecondId = new('b', 64);
    private static readonly string ThirdId = new('c', 64);

    [Fact]
    public async Task ArchiveLists_ReplaceTheLastOne_AndKeepDetailsAndBackupFigures()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        using var app = await PairAsync(server, adminId);
        var now = server.Clock.GetUtcNow();

        // Before any report: nothing known.
        var empty = (await Run.QueryAsync(server, new GetRepositoryArchivesQuery(adminId, id)))!;
        Assert.Null(empty.ReportedAt);
        Assert.Empty(empty.Archives);

        // A backup with the list afterwards; the older archive comes with details (the app had loaded them).
        using (var backup = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/reports", new
        {
            kind = "backup",
            outcome = "succeeded",
            startedAt = now.AddMinutes(-5),
            durationSeconds = 240,
            archiveName = "laptop-2",
            originalSize = 10_000L,
            compressedSize = 6_000L,
            deduplicatedSize = 120L,
            files = 12,
            archiveList = new object[]
            {
                new { id = FirstId, name = "laptop-1", start = now.AddDays(-1), hostname = "laptop", username = "me", durationSeconds = 60.0, originalSize = 9_000L, compressedSize = 5_000L, files = 11L },
                new { id = SecondId.ToUpperInvariant(), name = "laptop-2", start = now.AddMinutes(-5), hostname = "laptop", username = "me", comment = "before the update" },
            },
        }))
        {
            Assert.Equal(HttpStatusCode.NoContent, backup.StatusCode);
        }

        var listed = (await Run.QueryAsync(server, new GetRepositoryArchivesQuery(adminId, id)))!;
        Assert.Equal(now.ToUnixTimeMilliseconds(), listed.ReportedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal("laptop", listed.By);
        Assert.Equal("admin", listed.ReportedBy);
        Assert.Equal(["laptop-2", "laptop-1"], listed.Archives.Select(a => a.Name));
        var newest = listed.Archives[0];
        Assert.Equal(("before the update", "laptop", "me"), (newest.Comment, newest.Hostname, newest.Username));
        // From the backup report: what it added, and its sizes where the list had none.
        Assert.Equal((120L, 10_000L, 6_000L, 12L, 240.0), (newest.AddedBytes, newest.OriginalBytes, newest.CompressedBytes, newest.Files, newest.DurationSeconds));
        Assert.Equal((9_000L, 11L, (long?)null), (listed.Archives[1].OriginalBytes, listed.Archives[1].Files, listed.Archives[1].AddedBytes));

        // Later only the list (e.g. after a prune elsewhere): one renamed, one gone, one new; known details stay.
        server.Clock.Advance(TimeSpan.FromHours(1));
        using (var list = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/reports", new
        {
            kind = "archives",
            startedAt = server.Clock.GetUtcNow(),
            archiveList = new object[]
            {
                new { id = SecondId, name = "laptop-2-kept", start = now.AddMinutes(-5) },
                new { id = ThirdId, name = "desktop-1", start = now.AddMinutes(30), hostname = "desktop" },
            },
        }))
        {
            Assert.Equal(HttpStatusCode.NoContent, list.StatusCode);
        }

        var later = (await Run.QueryAsync(server, new GetRepositoryArchivesQuery(adminId, id)))!;
        Assert.Equal(server.Clock.GetUtcNow().ToUnixTimeMilliseconds(), later.ReportedAt!.Value.ToUnixTimeMilliseconds());
        Assert.Equal(["desktop-1", "laptop-2-kept"], later.Archives.Select(a => a.Name));
        var renamed = later.Archives[1];
        Assert.Null(renamed.Comment);
        Assert.Equal("laptop", renamed.Hostname);

        // A list alone is no run: the statistics do not count it.
        var statistics = (await Run.QueryAsync(server, new BorgStudio.Server.Application.Statistics.GetRepositoryStatisticsQuery(adminId, id)))!;
        Assert.Single(statistics.Reported!.Backups);
    }

    [Fact]
    public async Task BrokenLists_AndForeignRepositories_AreRefused()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        using var app = await PairAsync(server, adminId);
        var now = server.Clock.GetUtcNow();

        using (var noList = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/reports", new { kind = "archives", startedAt = now }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, noList.StatusCode);
        }

        using (var badId = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/reports", new
        {
            kind = "archives", startedAt = now, archiveList = new[] { new { id = "not-an-id", name = "x", start = now } },
        }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badId.StatusCode);
        }

        using (var foreign = await app.PostAsJsonAsync($"/api/v1/repositories/{Guid.NewGuid()}/reports", new
        {
            kind = "archives", startedAt = now, archiveList = new[] { new { id = FirstId, name = "x", start = now } },
        }))
        {
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        }

        Assert.Null((await Run.QueryAsync(server, new GetRepositoryArchivesQuery(adminId, id)))!.ReportedAt);
    }

    [Fact]
    public async Task ThePage_ShowsTheArchives_AndTheyGoWithTheRepository()
    {
        using var server = new TestServer();
        using var admin = await SignInTests.CompleteSetupAsync(server, twoFactor: false);
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await Run.CreateRepositoryAsync(server, adminId, "laptop");
        var german = new Browser(admin.Client, "de-DE");

        Assert.Contains("Noch keine Archivliste gemeldet", (await german.GetAsync($"/repositories/{id}")).Text);

        await Run.SendAsync(server, new ReportArchiveListCommand(adminId, "laptop", id,
        [
            new(FirstId, "laptop-2026-11-28", server.Clock.GetUtcNow().AddDays(-1)) { Hostname = "laptop", Comment = "vor dem Umzug" },
        ]));
        var page = (await german.GetAsync($"/repositories/{id}")).Text;
        Assert.Contains("laptop-2026-11-28", page);
        Assert.Contains("vor dem Umzug", page);
        Assert.Contains("So wie die BorgStudio-App sie aufgelistet hat", page);

        await Run.SendAsync(server, new DeleteRepositoryCommand(adminId, id));
        await Run.SendAsync(server, new PurgeRepositoriesCommand(adminId, id));
        using var scope = server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.ReportedArchives.AnyAsync());
        Assert.False(await db.ArchiveLists.AnyAsync());
    }

    private static async Task<HttpClient> PairAsync(TestServer server, string userId)
    {
        var started = await Run.SendAsync(server, new StartPairingCommand("laptop", "Linux", "0.6.0"));
        await Run.SendAsync(server, new DecidePairingCommand(userId, started.UserCode, true));
        var token = (await Run.SendAsync(server, new CompletePairingCommand(started.PairingCode))).Token;
        var app = server.CreateClient();
        app.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return app;
    }
}
