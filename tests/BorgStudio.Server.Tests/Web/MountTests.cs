using BorgStudio.Server.Application.Abstractions.Shares;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Maintenance;
using BorgStudio.Server.Application.Shares;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Application.Users;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Maintenance;
using BorgStudio.Server.Domain.Storage;
using BorgStudio.Server.Domain.Users;

namespace BorgStudio.Server.Tests.Web;

/// <summary>Mounting repositories and archives, SMB shares and passwords, and unmounting what nobody uses.</summary>
public sealed class MountTests
{
    private static readonly string FirstId = new('a', 64);

    private static async Task<Guid> RepositoryAsync(TestServer server, string ownerId)
    {
        var id = await Run.CreateRepositoryAsync(server, ownerId, "laptop");
        server.Borg.Add(id, "secret", [new ArchiveFacts(FirstId, "laptop-2026-11-30", server.Clock.GetUtcNow()) { OriginalBytes = 1 }]);
        Assert.True((await Run.SendAsync(server, new StoreRepositoryKeyCommand(ownerId, id, "secret", null))).Succeeded);
        return id;
    }

    [Fact]
    public async Task Mounting_SharesForTheUsersWithAnSmbPassword_AndUnmountsWhenUnused()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var bobId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "bob", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        var carolId = (await Run.SendAsync(server, new CreateUserCommand(adminId, "carol", null, Roles.User, NewUserAccess.TemporaryPassword, 7, "http://localhost/"))).Value!.UserId;
        var id = await RepositoryAsync(server, adminId);
        await Run.SendAsync(server, new ShareRepositoryCommand(adminId, id, "bob", RepositoryAccess.Full));
        await Run.SendAsync(server, new ShareRepositoryCommand(adminId, id, "carol", RepositoryAccess.AppendOnly));

        // SMB passwords: short ones are refused.
        Assert.False((await Run.SendAsync(server, new SetSmbPasswordCommand(bobId, "short"))).Succeeded);
        Assert.True((await Run.SendAsync(server, new SetSmbPasswordCommand(bobId, "bob-smb-pass"))).Succeeded);
        Assert.True((await Run.SendAsync(server, new SetSmbPasswordCommand(carolId, "carol-smb-pass"))).Succeeded);
        Assert.Equal("bob-smb-pass", server.Shares.Passwords["bob"]);
        Assert.True((await Run.QueryAsync(server, new GetSmbAccessQuery(bobId))).HasPassword);

        // The whole repository, shared: only users who may see the contents and have a password get in.
        Assert.True((await Run.SendAsync(server, new MountArchiveCommand(adminId, id, null, Share: true))).Succeeded);
        var mount = Assert.Single((await Run.QueryAsync(server, new GetMountsQuery(adminId, id)))!.Mounts);
        Assert.Equal(("admin-laptop", (string?)null), (mount.ShareName, mount.ArchiveName));
        var mounted = Assert.Single(server.Shares.Mounted.Values);
        Assert.Equal((null, "secret"), (mounted.Archive, mounted.Passphrase));
        Assert.EndsWith(Path.Combine("repositories", "admin", "laptop"), mounted.Location, StringComparison.Ordinal);
        Assert.Equal(["bob"], server.Shares.Shares["admin-laptop"].Users);

        // The admin sets a password later: the share lets them in too.
        await Run.SendAsync(server, new SetSmbPasswordCommand(adminId, "admin-smb-pass"));
        Assert.Equal(["admin", "bob"], server.Shares.Shares["admin-laptop"].Users);

        // One archive, not shared; asking again changes nothing.
        Assert.True((await Run.SendAsync(server, new MountArchiveCommand(bobId, id, FirstId, Share: false))).Succeeded);
        Assert.True((await Run.SendAsync(server, new MountArchiveCommand(bobId, id, FirstId, Share: false))).Succeeded);
        Assert.Equal(2, server.Shares.Mounted.Count);
        Assert.Contains(server.Shares.Mounted.Values, m => m.Archive == "laptop-2026-11-30");

        // Append only may not mount.
        Assert.False((await Run.SendAsync(server, new MountArchiveCommand(carolId, id, null, Share: true))).Succeeded);
        Assert.False((await Run.QueryAsync(server, new GetMountsQuery(carolId, id)))!.CanMount);

        // Maintenance waits while mounted.
        await Run.SendAsync(server, new StartMaintenanceCommand(adminId, id, MaintenanceKind.Compact));
        await Run.SendAsync(server, new RunMaintenanceCommand());
        var waiting = (await Run.QueryAsync(server, new GetMaintenanceQuery(adminId, id)))!.Active!;
        Assert.Equal((MaintenanceState.Waiting, RunMaintenanceCommand.WaitingForMount), (waiting.State, waiting.Message));

        // In use over SMB: it stays; unused past the idle time: unmounted.
        server.Shares.Active.Add("admin-laptop");
        server.Clock.Advance(TimeSpan.FromMinutes(61));
        await Run.SendAsync(server, new RunMountsCommand());
        Assert.Equal(["admin-laptop"], (await Run.QueryAsync(server, new GetMountsQuery(adminId, id)))!.Mounts.Select(m => m.ShareName ?? "-"));
        server.Shares.Active.Clear();
        server.Clock.Advance(TimeSpan.FromMinutes(61));
        await Run.SendAsync(server, new RunMountsCommand());
        Assert.Empty((await Run.QueryAsync(server, new GetMountsQuery(adminId, id)))!.Mounts);
        Assert.Empty(server.Shares.Mounted);
        Assert.Empty(server.Shares.Shares);

        // Exported over NFS too, to the networks given; refused when they are not addresses.
        Assert.False((await Run.SendAsync(server, new MountArchiveCommand(adminId, id, null, Share: false, NfsClients: "192.168.1.0/24 rw,no_root_squash"))).Succeeded);
        Assert.True((await Run.SendAsync(server, new MountArchiveCommand(adminId, id, null, Share: false, NfsClients: "192.168.1.0/24, fd00::/8"))).Succeeded);
        var exported = Assert.Single((await Run.QueryAsync(server, new GetMountsQuery(adminId, id)))!.Mounts);
        Assert.Equal("192.168.1.0/24 fd00::/8", exported.NfsClients);
        Assert.Equal(["192.168.1.0/24", "fd00::/8"], Assert.Single(server.Shares.Exports).Value);
        await Run.SendAsync(server, new UnmountArchiveCommand(adminId, id, exported.Id));
        Assert.Empty(server.Shares.Exports);
        server.Shares.Status = new ShareHelperStatus(true, true, true, Nfs: false);
        Assert.False((await Run.SendAsync(server, new MountArchiveCommand(adminId, id, null, Share: false, NfsClients: "10.0.0.5"))).Succeeded);

        // Removing the password removes the account.
        await Run.SendAsync(server, new RemoveSmbPasswordCommand(bobId));
        Assert.DoesNotContain("bob", server.Shares.Passwords.Keys);
    }

    [Fact]
    public async Task WithoutTheHelper_OrThePassphrase_NothingIsMounted()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);

        server.Shares.Status = ShareHelperStatus.Unreachable;
        Assert.False((await Run.SendAsync(server, new MountArchiveCommand(adminId, id, null, Share: false))).Succeeded);
        Assert.False((await Run.QueryAsync(server, new GetMountsQuery(adminId, id)))!.MountAvailable);

        server.Shares.Status = new ShareHelperStatus(true, true, Smb: false);
        Assert.False((await Run.SendAsync(server, new MountArchiveCommand(adminId, id, null, Share: true))).Succeeded);
        server.Shares.MountError = "fuse: device not found";
        var failed = await Run.SendAsync(server, new MountArchiveCommand(adminId, id, null, Share: false));
        Assert.Contains("fuse: device not found", Assert.Single(failed.Errors), StringComparison.Ordinal);
        Assert.True((await Run.SendAsync(server, new MountArchiveCommand(adminId, id, null, Share: false))).Succeeded);

        // The passphrase deleted: unmounted at once.
        await Run.SendAsync(server, new RemoveRepositoryKeyCommand(adminId, id));
        Assert.Empty(server.Shares.Mounted);

        // After a restart, everything left over is cleaned up.
        await Run.SendAsync(server, new ResetMountsCommand());
        Assert.Equal(1, server.Shares.Resets);
    }

    [Fact]
    public async Task IdleTime_IsAnAdministratorsSetting_AndShareNamesStayUnique()
    {
        using var server = new TestServer();
        (await SignInTests.CompleteSetupAsync(server, twoFactor: false)).Dispose();
        var adminId = await SignInTests.AdminIdAsync(server);
        Assert.Equal(60, (await Run.QueryAsync(server, new GetMountSettingsQuery())).IdleMinutes);
        Assert.False((await Run.SendAsync(server, new SetMountIdleCommand(adminId, 2))).Succeeded);
        Assert.True((await Run.SendAsync(server, new SetMountIdleCommand(adminId, 15))).Succeeded);
        Assert.Equal(15, (await Run.QueryAsync(server, new GetMountSettingsQuery())).IdleMinutes);

        Assert.Equal("alice-laptop", Mounting.ShareName("alice", "Laptop", null, []));
        Assert.Equal("alice-laptop-2", Mounting.ShareName("alice", "laptop", null, ["alice-laptop"]));
        Assert.Equal("alice-my-pc-pc-2026-11-30t10-00-00", Mounting.ShareName("alice", "My PC", "pc-2026-11-30T10:00:00", []));
        Assert.True(Mounting.ShareName("a", new string('x', 100), null, []).Length <= 63);
    }

    [Fact]
    public async Task Pages_ShowMountsAndSmbAccess()
    {
        using var server = new TestServer();
        using var admin = await SignInTests.CompleteSetupAsync(server, twoFactor: false);
        var adminId = await SignInTests.AdminIdAsync(server);
        var id = await RepositoryAsync(server, adminId);
        await Run.SendAsync(server, new MountArchiveCommand(adminId, id, null, Share: true));
        var german = new Browser(admin.Client, "de-DE");

        var repository = (await german.GetAsync($"/repositories/{id}")).Text;
        Assert.Contains("Einhängen und freigeben", repository);
        Assert.Contains(@"\admin-laptop", repository);
        Assert.Contains("SMB-Passwort", repository);
        Assert.Contains("SMB-Zugang", (await german.GetAsync("/account")).Text);
        Assert.Contains("Aushängen nach", (await german.GetAsync("/settings")).Text);
    }
}
