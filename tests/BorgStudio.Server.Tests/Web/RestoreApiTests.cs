using System.Formats.Tar;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

using BorgStudio.Server.Application.Access;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Application.Users;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Storage;
using BorgStudio.Server.Domain.Users;

namespace BorgStudio.Server.Tests.Web;

/// <summary>The app restores through the server: archives, folders, search, files as tar, and SMB mounts.</summary>
public sealed class RestoreApiTests
{
    private static readonly string FirstId = new('a', 64);
    private static readonly string SecondId = new('b', 64);

    /// <summary>A repository the server reads, with two archives of a documents folder.</summary>
    private static async Task<Guid> RepositoryAsync(TestServer server, string ownerId)
    {
        var id = await Run.CreateRepositoryAsync(server, ownerId, "laptop");
        var now = server.Clock.GetUtcNow();
        server.Borg.Add(id, "secret",
        [
            new ArchiveFacts(FirstId, "laptop-1", now.AddDays(-1)) { OriginalBytes = 1 },
            new ArchiveFacts(SecondId, "laptop-2", now) { OriginalBytes = 2, Hostname = "laptop" },
        ]);
        server.Borg.SetContents(id, "laptop-1", ("home/me/Documents", null), ("home/me/Documents/letter.txt", "Dear Sir"));
        server.Borg.SetContents(id, "laptop-2",
            ("home/me/Documents", null), ("home/me/Documents/letter.txt", "Dear Madam"), ("home/me/Documents/Photos", null),
            ("home/me/Documents/Photos/cat.jpg", "meow"));
        Assert.True((await Run.SendAsync(server, new StoreRepositoryKeyCommand(ownerId, id, "secret", null))).Succeeded);
        return id;
    }

    private static async Task<HttpClient> AppAsync(TestServer server, string userId, string device)
    {
        var started = await Run.SendAsync(server, new StartPairingCommand(device, "Windows", "0.7.0"));
        await Run.SendAsync(server, new DecidePairingCommand(userId, started.UserCode, true));
        var token = (await Run.SendAsync(server, new CompletePairingCommand(started.PairingCode))).Token;
        var app = server.CreateClient();
        app.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return app;
    }

    private static async Task<(string Admin, string Bob)> UsersAsync(TestServer server)
    {
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var bobId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "bob", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        return (adminId, bobId);
    }

    private static async Task<List<(string Name, string? Content)>> ReadTarAsync(HttpResponseMessage response)
    {
        var items = new List<(string, string?)>();
        await using var tar = new TarReader(await response.Content.ReadAsStreamAsync());
        while (await tar.GetNextEntryAsync() is { } entry)
        {
            string? content = null;
            if (entry.DataStream is { } data)
            {
                using var reader = new StreamReader(data, Encoding.UTF8);
                content = await reader.ReadToEndAsync();
            }

            items.Add((entry.Name.TrimEnd('/'), entry.EntryType == TarEntryType.Directory ? null : content));
        }

        return items;
    }

    [Fact]
    public async Task TheOwnersApp_ListsBrowsesSearchesAndRestores()
    {
        using var server = new TestServer();
        var (adminId, _) = await UsersAsync(server);
        var id = await RepositoryAsync(server, adminId);
        using var app = await AppAsync(server, adminId, "laptop");

        var list = await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}/archives");
        Assert.True(list.GetProperty("serverReads").GetBoolean());
        Assert.True(list.GetProperty("canReadContents").GetBoolean());
        Assert.Equal(["laptop-2", "laptop-1"], list.GetProperty("archives").EnumerateArray().Select(a => a.GetProperty("name").GetString()));
        var newest = list.GetProperty("archives")[0];
        Assert.Equal((SecondId, "laptop", 2L), (newest.GetProperty("id").GetString(), newest.GetProperty("hostname").GetString(), newest.GetProperty("originalSize").GetInt64()));

        // Not read yet: the app asks again until the server knows the contents.
        var waiting = await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}/archives/{SecondId}/folder");
        Assert.False(waiting.GetProperty("indexed").GetBoolean());
        Assert.Equal(0, waiting.GetProperty("entries").GetArrayLength());
        await Run.SendAsync(server, new IndexArchivesCommand());

        var folder = await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}/archives/{SecondId}/folder?path=home/me/Documents");
        Assert.True(folder.GetProperty("indexed").GetBoolean());
        Assert.Equal(("laptop-2", "home/me/Documents"), (folder.GetProperty("archiveName").GetString(), folder.GetProperty("folder").GetString()));
        Assert.Equal([("Photos", "d"), ("letter.txt", "-")],
            folder.GetProperty("entries").EnumerateArray().Select(e => (e.GetProperty("name").GetString(), e.GetProperty("type").GetString())).OrderBy(e => e.Item1, StringComparer.Ordinal));

        var search = await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}/search?q=letter");
        Assert.Equal((2, 2, false), (search.GetProperty("indexed").GetInt32(), search.GetProperty("archives").GetInt32(), search.GetProperty("more").GetBoolean()));
        var hits = search.GetProperty("hits").EnumerateArray().ToList();
        Assert.Equal(2, hits.Count);
        Assert.All(hits, hit => Assert.Equal("home/me/Documents/letter.txt", hit.GetProperty("path").GetString()));
        using (var empty = await app.GetAsync($"/api/v1/repositories/{id}/search?q=%20"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        }

        // Files as tar with their full paths: a file and a folder from different places, and the whole archive.
        using (var tar = await app.GetAsync($"/api/v1/repositories/{id}/archives/{SecondId}/tar?path=home/me/Documents/letter.txt&path=/home/me/Documents/Photos/"))
        {
            Assert.Equal(HttpStatusCode.OK, tar.StatusCode);
            Assert.Equal("application/x-tar", tar.Content.Headers.ContentType!.MediaType);
            var items = await ReadTarAsync(tar);
            Assert.Contains(("home/me/Documents/letter.txt", (string?)"Dear Madam"), items);
            Assert.Contains(("home/me/Documents/Photos/cat.jpg", (string?)"meow"), items);
        }

        using (var whole = await app.GetAsync($"/api/v1/repositories/{id}/archives/{FirstId}/tar"))
        {
            Assert.Contains(("home/me/Documents/letter.txt", (string?)"Dear Sir"), await ReadTarAsync(whole));
        }

        using (var climbing = await app.GetAsync($"/api/v1/repositories/{id}/archives/{SecondId}/tar?path=home/../etc/passwd"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, climbing.StatusCode);
        }

        using (var unknown = await app.GetAsync($"/api/v1/repositories/{id}/archives/{new string('c', 64)}/tar"))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal("not_found", (await unknown.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }

        // borg fails before the first byte (the passphrase changed): the app hears why.
        server.Borg.Add(id, "changed", []);
        using (var broken = await app.GetAsync($"/api/v1/repositories/{id}/archives/{FirstId}/tar"))
        {
            Assert.Equal(HttpStatusCode.BadGateway, broken.StatusCode);
            Assert.Equal("failed", (await broken.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }

        // The app asks the server to read the list now.
        server.Borg.Add(id, "secret", [new ArchiveFacts(SecondId, "laptop-2", server.Clock.GetUtcNow())]);
        using var read = await app.PostAsync($"/api/v1/repositories/{id}/archives/read", null);
        Assert.Equal("read", (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());
        Assert.Equal(1, (await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}/archives")).GetProperty("archives").GetArrayLength());
    }

    [Fact]
    public async Task Contents_ComeFromTheIndex_AsBorgListsThem()
    {
        using var server = new TestServer();
        var (adminId, _) = await UsersAsync(server);
        var id = await RepositoryAsync(server, adminId);
        using var app = await AppAsync(server, adminId, "laptop");

        // Not read yet: the server reads it first, the app asks again.
        using (var pending = await app.GetAsync($"/api/v1/repositories/{id}/archives/{SecondId}/contents"))
        {
            Assert.Equal(HttpStatusCode.Accepted, pending.StatusCode);
            Assert.False((await pending.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("indexed").GetBoolean());
        }

        await Run.SendAsync(server, new IndexArchivesCommand());
        using var contents = await app.GetAsync($"/api/v1/repositories/{id}/archives/{SecondId}/contents");
        Assert.Equal(HttpStatusCode.OK, contents.StatusCode);
        Assert.Equal("application/x-ndjson", contents.Content.Headers.ContentType!.MediaType);
        var lines = (await contents.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement).ToList();
        Assert.Equal(["home", "home/me", "home/me/Documents", "home/me/Documents/Photos", "home/me/Documents/Photos/cat.jpg", "home/me/Documents/letter.txt"],
            lines.Select(line => line.GetProperty("path").GetString()));
        var cat = lines.Single(line => line.GetProperty("path").GetString()!.EndsWith("cat.jpg", StringComparison.Ordinal));
        Assert.Equal(("-", 4L), (cat.GetProperty("type").GetString(), cat.GetProperty("size").GetInt64()));
        Assert.Equal("d", lines[2].GetProperty("type").GetString());
        Assert.True(DateTimeOffset.TryParse(cat.GetProperty("mtime").GetString(), out _));

        using var unknown = await app.GetAsync($"/api/v1/repositories/{id}/archives/{new string('c', 64)}/contents");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task AppendOnlyShares_SeeTheListButNotInside()
    {
        using var server = new TestServer();
        var (adminId, bobId) = await UsersAsync(server);
        var id = await RepositoryAsync(server, adminId);
        await Run.SendAsync(server, new ShareRepositoryCommand(adminId, id, "bob", RepositoryAccess.AppendOnly));
        await Run.SendAsync(server, new IndexArchivesCommand());
        using var app = await AppAsync(server, bobId, "bobs-pc");

        var list = await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}/archives");
        Assert.False(list.GetProperty("canReadContents").GetBoolean());
        Assert.Equal(2, list.GetProperty("archives").GetArrayLength());

        foreach (var path in new[] { $"archives/{SecondId}/folder", $"archives/{SecondId}/contents", $"archives/{SecondId}/tar", "search?q=letter" })
        {
            using var refused = await app.GetAsync($"/api/v1/repositories/{id}/{path}");
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }

        using var mount = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/mounts", new { archiveId = SecondId });
        Assert.Equal(HttpStatusCode.NotFound, mount.StatusCode);
        Assert.Empty(server.Shares.Mounted);

        // Someone else's repository it does not see at all.
        await Run.SendAsync(server, new RemoveShareCommand(adminId, id, bobId));
        using var hidden = await app.GetAsync($"/api/v1/repositories/{id}/archives");
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    [Fact]
    public async Task Mounts_AreSharedOverSmb_KeptAndRemoved()
    {
        using var server = new TestServer();
        var (adminId, _) = await UsersAsync(server);
        var id = await RepositoryAsync(server, adminId);
        using var app = await AppAsync(server, adminId, "laptop");

        // The app sets the user's SMB password and keeps it.
        var smb = await app.GetFromJsonAsync<JsonElement>("/api/v1/smb");
        Assert.Equal((true, false, TestServer.AdminName, "localhost"),
            (smb.GetProperty("available").GetBoolean(), smb.GetProperty("hasPassword").GetBoolean(), smb.GetProperty("user").GetString(), smb.GetProperty("host").GetString()));
        using (var tooShort = await app.PutAsJsonAsync("/api/v1/smb/password", new { password = "short" }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, tooShort.StatusCode);
        }

        using (var set = await app.PutAsJsonAsync("/api/v1/smb/password", new { password = "admin-smb-pass" }))
        {
            Assert.Equal(HttpStatusCode.NoContent, set.StatusCode);
        }

        Assert.Equal("admin-smb-pass", server.Shares.Passwords[TestServer.AdminName]);

        // One archive: mounted and shared; asking again keeps the same mount.
        using var first = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/mounts", new { archiveId = SecondId });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var mount = await first.Content.ReadFromJsonAsync<JsonElement>();
        var share = mount.GetProperty("share").GetString()!;
        Assert.Equal((SecondId, "laptop-2"), (mount.GetProperty("archiveId").GetString(), mount.GetProperty("archiveName").GetString()));
        Assert.Equal(($@"\\localhost\{share}", $"smb://localhost/{share}"), (mount.GetProperty("smbPath").GetString(), mount.GetProperty("smbUrl").GetString()));
        Assert.Equal([TestServer.AdminName], server.Shares.Shares[share].Users);

        server.Clock.Advance(TimeSpan.FromMinutes(30));
        using var again = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/mounts", new { archiveId = SecondId.ToUpperInvariant() });
        var kept = await again.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(mount.GetProperty("id").GetGuid(), kept.GetProperty("id").GetGuid());
        Assert.True(kept.GetProperty("expiresAt").GetDateTimeOffset() > mount.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Single(server.Shares.Mounted);

        // The whole repository is another mount.
        using (var whole = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/mounts", new { archiveId = (string?)null }))
        {
            var repository = await whole.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Null, repository.GetProperty("archiveId").ValueKind);
        }

        var mounts = await app.GetFromJsonAsync<JsonElement>($"/api/v1/repositories/{id}/mounts");
        Assert.True(mounts.GetProperty("canMount").GetBoolean() && mounts.GetProperty("hasSmbPassword").GetBoolean());
        Assert.Equal(2, mounts.GetProperty("mounts").GetArrayLength());

        var mountId = mount.GetProperty("id").GetGuid();
        using (var keep = await app.PostAsync($"/api/v1/repositories/{id}/mounts/{mountId}/keep", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, keep.StatusCode);
        }

        using (var removed = await app.DeleteAsync($"/api/v1/repositories/{id}/mounts/{mountId}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        }

        Assert.DoesNotContain(share, server.Shares.Shares.Keys);
        // Gone already (the server unmounted it when unused): nothing to do.
        using (var gone = await app.DeleteAsync($"/api/v1/repositories/{id}/mounts/{mountId}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, gone.StatusCode);
        }

        // Unknown archives and a server without the helper: a reason for the app.
        using (var unknown = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/mounts", new { archiveId = new string('c', 64) }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        }

        server.Shares.Status = new(false, false, false, false);
        using (var unavailable = await app.PostAsJsonAsync($"/api/v1/repositories/{id}/mounts", new { archiveId = FirstId }))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, unavailable.StatusCode);
        }
    }
}
