using BorgStudio.Server.Infrastructure.Shares;

namespace BorgStudio.Server.Tests.Infrastructure;

/// <summary>The share helper runs as root: everything it is asked is checked first.</summary>
public sealed class ShareHelperTests : IDisposable
{
    private readonly string data = Path.Combine(Path.GetTempPath(), "borgstudio-helper-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(data))
        {
            Directory.Delete(data, recursive: true);
        }
    }

    private ShareHelperDaemon Daemon(string? samba = null) =>
        new(new ShareHelperOptions(data, "borgstudio", "/nonexistent/borg", SambaDirectory: samba ?? Path.Combine(data, "samba")), TextWriter.Null);

    [Fact]
    public void MountFolders_AreOnlyDirectlyInDataMounts()
    {
        var daemon = Daemon();
        var id = Guid.NewGuid().ToString("N");
        var mounts = Path.Combine(data, "mounts");
        Assert.Equal(Path.Combine(mounts, id), daemon.MountPath(Path.Combine(mounts, id)));
        Assert.Null(daemon.MountPath(Path.Combine(mounts, id, "deeper")));
        Assert.Null(daemon.MountPath(Path.Combine(mounts, "..", id)));
        Assert.Null(daemon.MountPath(Path.Combine(mounts, "not-an-id")));
        Assert.Null(daemon.MountPath("relative/" + id));
        Assert.Null(daemon.MountPath(null));
    }

    [Fact]
    public void Names_AndLocations_AreChecked()
    {
        Assert.True(ShareHelperDaemon.IsShareName("alice-laptop"));
        Assert.False(ShareHelperDaemon.IsShareName("global"));
        Assert.False(ShareHelperDaemon.IsShareName("Alice"));
        Assert.False(ShareHelperDaemon.IsShareName("-x"));
        Assert.False(ShareHelperDaemon.IsShareName("a]\n[evil"));

        Assert.True(ShareHelperDaemon.IsUserName("alice.smith@home"));
        Assert.False(ShareHelperDaemon.IsUserName("alice bob"));
        Assert.False(ShareHelperDaemon.IsUserName(""));

        Assert.True(ShareHelperDaemon.IsSshLocation("ssh://u123@u123.your-storagebox.de:23/./0123abcd"));
        Assert.False(ShareHelperDaemon.IsSshLocation("ssh://u123@box:23/./x;rm -rf /"));
        Assert.False(ShareHelperDaemon.IsSshLocation("ssh://-oProxyCommand=evil@box:23/./x"));

        Assert.True(ShareHelperDaemon.IsArchiveName("laptop-2026-11-30T10:00:00"));
        Assert.False(ShareHelperDaemon.IsArchiveName("--help"));
        Assert.False(ShareHelperDaemon.IsArchiveName("a::b"));
        Assert.True(ShareHelperDaemon.IsProgram("borg-1.4"));
        Assert.False(ShareHelperDaemon.IsProgram("borg; reboot"));
    }

    [Fact]
    public void LocalRepositories_HaveBorgsReadme()
    {
        var repository = Path.Combine(data, "repo");
        Directory.CreateDirectory(repository);
        Assert.False(ShareHelperDaemon.IsLocalRepository(repository));
        File.WriteAllText(Path.Combine(repository, "README"), "This is a Borg Backup repository.\nSee https://borgbackup.readthedocs.io/\n");
        Assert.True(ShareHelperDaemon.IsLocalRepository(repository));
        Assert.False(ShareHelperDaemon.IsLocalRepository("relative"));
    }

    [Fact]
    public void SambaAccounts_AndShares_AreWrittenSafely()
    {
        Assert.Equal("bs_alice", ShareHelperDaemon.UnixName("Alice"));
        Assert.Equal("bs_alice_smith_home", ShareHelperDaemon.UnixName("alice.smith@home"));
        Assert.True(ShareHelperDaemon.UnixName(new string('a', 64)).Length <= 32);

        var section = ShareHelperDaemon.ShareSection("alice-laptop", "/opt/borgstudio-server/data/mounts/0123", ["bs_alice", "bs_bob"], "borgstudio");
        Assert.Contains("[alice-laptop]", section, StringComparison.Ordinal);
        Assert.Contains("read only = yes", section, StringComparison.Ordinal);
        Assert.Contains("force user = borgstudio", section, StringComparison.Ordinal);
        Assert.Contains("valid users = bs_alice bs_bob", section, StringComparison.Ordinal);
        Assert.Contains("valid users = bs_nobody_", ShareHelperDaemon.ShareSection("x", "/p", [], "borgstudio"), StringComparison.Ordinal);
    }

    [Fact]
    public void NfsExports_AreReadOnly_ForTheGivenClientsOnly()
    {
        Assert.True(ShareHelperDaemon.IsNfsClient("192.168.1.0/24"));
        Assert.True(ShareHelperDaemon.IsNfsClient("fd00::/8"));
        Assert.True(ShareHelperDaemon.IsNfsClient("*.home.arpa"));
        Assert.True(ShareHelperDaemon.IsNfsClient("nas"));
        Assert.False(ShareHelperDaemon.IsNfsClient("*"));
        Assert.False(ShareHelperDaemon.IsNfsClient("10.0.0.1(rw)"));
        Assert.False(ShareHelperDaemon.IsNfsClient("-o"));
        Assert.False(ShareHelperDaemon.IsNfsClient("a b"));

        var line = ShareHelperDaemon.ExportLine("/opt/borgstudio-server/data/mounts/0123", ["192.168.1.0/24", "nas"], 999, 998, 42);
        Assert.Equal("\"/opt/borgstudio-server/data/mounts/0123\" 192.168.1.0/24(ro,no_subtree_check,all_squash,insecure,anonuid=999,anongid=998,fsid=42) "
            + "nas(ro,no_subtree_check,all_squash,insecure,anonuid=999,anongid=998,fsid=42)\n", line);
        Assert.Equal(ShareHelperDaemon.FsId("0123abcd"), ShareHelperDaemon.FsId("0123abcd"));
        Assert.InRange(ShareHelperDaemon.FsId("0123abcd"), 1, int.MaxValue);
    }

    [Fact]
    public async Task Requests_WithBadInput_AreRefused_BeforeAnythingRuns()
    {
        var daemon = Daemon();
        Assert.NotNull((await daemon.HandleAsync(new ShareHelperRequest("dance"))).Error);
        Assert.NotNull((await daemon.HandleAsync(new ShareHelperRequest(ShareHelperProtocol.Unmount, Path: "/etc"))).Error);
        Assert.NotNull((await daemon.HandleAsync(new ShareHelperRequest(ShareHelperProtocol.Unshare, Name: "../x"))).Error);
        Assert.NotNull((await daemon.HandleAsync(new ShareHelperRequest(ShareHelperProtocol.SmbRemove, Name: "a b"))).Error);
        // Without FUSE and borg, or without Samba set up, nothing is mounted or shared.
        Assert.NotNull((await daemon.HandleAsync(new ShareHelperRequest(ShareHelperProtocol.Mount, Path: Path.Combine(data, "mounts", Guid.NewGuid().ToString("N"))))).Error);
        Assert.NotNull((await daemon.HandleAsync(new ShareHelperRequest(ShareHelperProtocol.Share, Name: "x", Path: "/p"))).Error);
        var status = await daemon.HandleAsync(new ShareHelperRequest(ShareHelperProtocol.Status));
        Assert.Null(status.Error);
        Assert.False(status.Mount);
        Assert.False(status.Smb);
    }
}
