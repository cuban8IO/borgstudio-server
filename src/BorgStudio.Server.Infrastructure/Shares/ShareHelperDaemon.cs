using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using BorgStudio.Server.Infrastructure.Ssh;

namespace BorgStudio.Server.Infrastructure.Shares;

/// <summary>Where the share helper finds things (from its command line and the server's configuration).</summary>
internal sealed record ShareHelperOptions(
    string DataDirectory,
    string ServiceUser,
    string BorgPath,
    string SocketPath = ShareHelperProtocol.DefaultSocket,
    string SshPath = "/usr/bin/ssh",
    string SambaDirectory = "/etc/samba",
    string StateDirectory = "/var/lib/borgstudio-server-shares",
    string ExportsDirectory = "/etc/exports.d")
{
    public string MountsDirectory => System.IO.Path.Combine(DataDirectory, "mounts");

    /// <summary>One file per share; the include file lists them (smb.conf includes it).</summary>
    public string SharesDirectory => System.IO.Path.Combine(SambaDirectory, "borgstudio.d");

    public string IncludeFile => System.IO.Path.Combine(SambaDirectory, "borgstudio.conf");

    /// <summary>Samba's account names ("bs_alice") mapped to the names users type ("alice").</summary>
    public string UserMapFile => System.IO.Path.Combine(SambaDirectory, "borgstudio-users.map");
}

/// <summary>
/// The share helper: a small service running as root (installed with "install.sh --with-shares"),
/// so that the server itself keeps running without privileges. It listens on a Unix socket only the
/// service account can open, and does nothing but these, each input checked: mount repositories
/// read only below data/mounts (borg runs as root there, without its lock), share such folders read
/// only over SMB for BorgStudio's users, and keep those users' SMB accounts ("bs_" + name).
/// </summary>
internal sealed partial class ShareHelperDaemon(ShareHelperOptions options, TextWriter log)
{
    private static readonly TimeSpan MountTimeout = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, Process> mounts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim samba = new(1);

    public const string Command = "shares-helper";

    /// <summary>"BorgStudio.Server shares-helper --data &lt;folder&gt; --user &lt;account&gt; [--socket &lt;path&gt;]".</summary>
    public static async Task<int> RunAsync(string[] args, string borgPath, CancellationToken cancellationToken)
    {
        string? Option(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        if (Option("--data") is not { } data || Option("--user") is not { } user)
        {
            await Console.Error.WriteLineAsync($"Usage: BorgStudio.Server {Command} --data <data folder> --user <service account> [--socket <path>]");
            return 2;
        }

        if (!OperatingSystem.IsLinux() || Environment.UserName != "root")
        {
            await Console.Error.WriteLineAsync("The share helper runs as root on Linux.");
            return 1;
        }

        var daemon = new ShareHelperDaemon(
            new ShareHelperOptions(Path.GetFullPath(data), user, borgPath, Option("--socket") ?? ShareHelperProtocol.DefaultSocket), Console.Out);
        await daemon.ListenAsync(cancellationToken);
        return 0;
    }

    public async Task ListenAsync(CancellationToken cancellationToken)
    {
        var folder = Path.GetDirectoryName(options.SocketPath)!;
        Directory.CreateDirectory(folder);
        File.Delete(options.SocketPath);
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(options.SocketPath));
        File.SetUnixFileMode(options.SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await RunAsync("chown", [options.ServiceUser, options.SocketPath]);
        listener.Listen(16);
        await log.WriteLineAsync($"Share helper listening on {options.SocketPath} for {options.ServiceUser}.");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var connection = await listener.AcceptAsync(cancellationToken);
                _ = Task.Run(() => ServeAsync(connection, cancellationToken), cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            foreach (var path in mounts.Keys)
            {
                await UnmountAsync(path);
            }
        }
    }

    private async Task ServeAsync(Socket connection, CancellationToken cancellationToken)
    {
        using (connection)
        await using (var stream = new NetworkStream(connection, ownsSocket: false))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
        {
            ShareHelperResponse response;
            try
            {
                var line = await reader.ReadLineAsync(cancellationToken);
                var request = line is null ? null : JsonSerializer.Deserialize<ShareHelperRequest>(line, ShareHelperProtocol.Json);
                response = request is null ? new ShareHelperResponse("Empty request.") : await HandleAsync(request);
            }
            catch (Exception exception) when (exception is JsonException or IOException or InvalidOperationException)
            {
                response = new ShareHelperResponse(exception.Message);
            }

            await writer.WriteLineAsync(JsonSerializer.Serialize(response, ShareHelperProtocol.Json));
        }
    }

    public async Task<ShareHelperResponse> HandleAsync(ShareHelperRequest request) => request.Op switch
    {
        ShareHelperProtocol.Status => new ShareHelperResponse(null, CanMount, CanShare, Nfs: CanExport),
        ShareHelperProtocol.Mount => await MountAsync(request),
        ShareHelperProtocol.Unmount => MountPath(request.Path) is { } path ? await UnmountAsync(path) : Invalid("mount folder"),
        ShareHelperProtocol.Reset => await ResetAsync(),
        ShareHelperProtocol.Share => await ShareAsync(request),
        ShareHelperProtocol.Unshare => IsShareName(request.Name) ? await UnshareAsync(request.Name!) : Invalid("share name"),
        ShareHelperProtocol.SmbPassword => await SetPasswordAsync(request),
        ShareHelperProtocol.SmbRemove => IsUserName(request.Name) ? await RemoveUserAsync(request.Name!) : Invalid("user name"),
        ShareHelperProtocol.Active => new ShareHelperResponse(Active: await ActiveSharesAsync()),
        ShareHelperProtocol.Export => await ExportAsync(request),
        ShareHelperProtocol.Unexport => MountFolderName().IsMatch(request.Name ?? string.Empty) ? await UnexportAsync(request.Name!) : Invalid("export"),
        _ => new ShareHelperResponse($"Unknown request \"{request.Op}\"."),
    };

    private bool CanMount => File.Exists("/dev/fuse") && File.Exists(options.BorgPath);

    private bool CanShare => File.Exists("/usr/sbin/smbd") && File.Exists(options.IncludeFile);

    /// <summary>The kernel's NFS server runs (not in unprivileged containers) and exports.d is there.</summary>
    private bool CanExport => File.Exists("/usr/sbin/exportfs") && Directory.Exists(options.ExportsDirectory) && File.Exists("/proc/fs/nfsd/threads");

    private static ShareHelperResponse Invalid(string what) => new($"Invalid {what}.");

    // --- Mounting ---

    private async Task<ShareHelperResponse> MountAsync(ShareHelperRequest request)
    {
        if (!CanMount)
        {
            return new ShareHelperResponse("FUSE or borg is missing on this machine.");
        }

        if (MountPath(request.Path) is not { } path || !Directory.Exists(path) || Directory.EnumerateFileSystemEntries(path).Any() || mounts.ContainsKey(path))
        {
            return Invalid("mount folder");
        }

        if (request.Archive is { } archive && !IsArchiveName(archive))
        {
            return Invalid("archive name");
        }

        var start = new ProcessStartInfo(options.BorgPath) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        if (request.Location is { } location && location.StartsWith("ssh://", StringComparison.Ordinal))
        {
            if (!IsSshLocation(location) || request.DatastoreId is not { } datastore || request.RemoteBorg is not { } remoteBorg || !IsProgram(remoteBorg))
            {
                return Invalid("external repository");
            }

            // ssh as the server would: with the datastore's key and its known host key, nothing from the request.
            var paths = new ServerPaths(options.DataDirectory);
            start.Environment["BORG_RSH"] = string.Join(' ', options.SshPath, "-F", "/dev/null", "-i", RemoteStorage.KeyFile(paths, datastore),
                "-o", "IdentitiesOnly=yes", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
                "-o", $"UserKnownHostsFile={RemoteStorage.KnownHostsFile(paths, datastore)}", "-o", "ServerAliveInterval=30");
            start.Environment["BORG_REMOTE_PATH"] = remoteBorg;
        }
        else if (request.Location is not { } folder || !IsLocalRepository(folder))
        {
            return Invalid("repository");
        }

        string? keyFile = null;
        if (request.KeyFile is { } key)
        {
            if (!key.StartsWith("BORG_KEY ", StringComparison.Ordinal))
            {
                return Invalid("key");
            }

            Directory.CreateDirectory(options.StateDirectory);
            keyFile = Path.Combine(options.StateDirectory, $"key-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(keyFile, string.Empty);
            File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await File.WriteAllTextAsync(keyFile, key);
            start.Environment["BORG_KEY_FILE"] = keyFile;
        }

        foreach (var argument in new[] { "--bypass-lock", "mount", "--foreground", "-o", "allow_other",
            request.Archive is null ? request.Location! : $"{request.Location}::{request.Archive}", path })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["BORG_PASSPHRASE"] = request.Passphrase ?? string.Empty;
        start.Environment["BORG_BASE_DIR"] = options.StateDirectory;
        start.Environment["BORG_RELOCATED_REPO_ACCESS_IS_OK"] = "yes";
        start.Environment["BORG_UNKNOWN_UNENCRYPTED_REPO_ACCESS_IS_OK"] = "yes";
        start.Environment["LANG"] = "C.UTF-8";

        var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        _ = process.StandardOutput.ReadToEndAsync();
        var deadline = DateTime.UtcNow + MountTimeout;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                if (IsMounted(path))
                {
                    mounts[path] = process;
                    _ = process.WaitForExitAsync().ContinueWith(_ => mounts.TryRemove(path, out Process? __), TaskScheduler.Default);
                    return new ShareHelperResponse();
                }

                if (process.HasExited)
                {
                    var text = await error;
                    return new ShareHelperResponse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? $"borg ended with exit code {process.ExitCode}");
                }

                await Task.Delay(200);
            }

            process.Kill(entireProcessTree: true);
            return new ShareHelperResponse("borg did not finish mounting in time.");
        }
        finally
        {
            // borg has read the key when the archive shows; it does not need the file any more.
            if (keyFile is not null)
            {
                File.Delete(keyFile);
            }
        }
    }

    private async Task<ShareHelperResponse> UnmountAsync(string path)
    {
        if (IsMounted(path))
        {
            await RunAsync("umount", [path]);
            if (IsMounted(path))
            {
                await RunAsync("umount", ["-l", path]);
            }
        }

        if (mounts.TryRemove(path, out var process))
        {
            if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
            {
                process.Kill(entireProcessTree: true);
            }

            process.Dispose();
        }

        return new ShareHelperResponse();
    }

    private async Task<ShareHelperResponse> ResetAsync()
    {
        foreach (var path in MountedBelow(options.MountsDirectory).Concat(mounts.Keys).Distinct().ToList())
        {
            await UnmountAsync(path);
        }

        await samba.WaitAsync();
        try
        {
            if (Directory.Exists(options.SharesDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(options.SharesDirectory, "*.conf"))
                {
                    File.Delete(file);
                }
            }

            await ReloadSambaAsync();
        }
        finally
        {
            samba.Release();
        }

        if (Directory.Exists(options.ExportsDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(options.ExportsDirectory, "borgstudio-*.exports"))
            {
                File.Delete(file);
            }

            await ReloadExportsAsync();
        }

        return new ShareHelperResponse();
    }

    private static bool IsMounted(string path) => MountedBelow(path).Contains(path);

    /// <summary>Mount points at or below <paramref name="folder"/>, from the kernel's list.</summary>
    private static IEnumerable<string> MountedBelow(string folder)
    {
        if (!File.Exists("/proc/self/mounts"))
        {
            return [];
        }

        return File.ReadLines("/proc/self/mounts")
            .Select(line => line.Split(' '))
            .Where(fields => fields.Length > 1)
            .Select(fields => fields[1].Replace("\\040", " ", StringComparison.Ordinal))
            .Where(mountPoint => mountPoint == folder || mountPoint.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>The full path if it is a folder directly in data/mounts; <c>null</c> otherwise.</summary>
    internal string? MountPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path))
        {
            return null;
        }

        var full = Path.GetFullPath(path).TrimEnd('/');
        return Path.GetDirectoryName(full) == options.MountsDirectory.TrimEnd('/') && MountFolderName().IsMatch(Path.GetFileName(full)) ? full : null;
    }

    /// <summary>A borg repository folder on this machine (borg 1 writes a README saying so).</summary>
    internal static bool IsLocalRepository(string path) =>
        Path.IsPathRooted(path)
        && File.Exists(Path.Combine(path, "README"))
        && File.ReadAllText(Path.Combine(path, "README")).StartsWith("This is a Borg Backup repository", StringComparison.Ordinal);

    internal static bool IsSshLocation(string location) => SshLocation().IsMatch(location);

    internal static bool IsArchiveName(string name) => name.Length is > 0 and <= 200 && !name.Contains("::", StringComparison.Ordinal)
        && !name.Any(char.IsControl) && !name.StartsWith('-');

    internal static bool IsProgram(string program) => ProgramName().IsMatch(program);

    // --- NFS ---

    private async Task<ShareHelperResponse> ExportAsync(ShareHelperRequest request)
    {
        if (!CanExport)
        {
            return new ShareHelperResponse("The NFS server does not run on this machine.");
        }

        var clients = request.Clients ?? [];
        if (MountPath(request.Path) is not { } path || Path.GetFileName(path) != request.Name || clients.Length is 0 or > 20 || !clients.All(IsNfsClient))
        {
            return Invalid("export");
        }

        var uid = (await RunAsync("id", ["-u", options.ServiceUser])).Output.Trim();
        var gid = (await RunAsync("id", ["-g", options.ServiceUser])).Output.Trim();
        if (!uid.All(char.IsAsciiDigit) || !gid.All(char.IsAsciiDigit) || uid.Length == 0 || gid.Length == 0)
        {
            return new ShareHelperResponse($"The account {options.ServiceUser} is unknown.");
        }

        await File.WriteAllTextAsync(Path.Combine(options.ExportsDirectory, $"borgstudio-{request.Name}.exports"),
            ExportLine(path, clients, int.Parse(uid, System.Globalization.CultureInfo.InvariantCulture),
                int.Parse(gid, System.Globalization.CultureInfo.InvariantCulture), FsId(request.Name!)));
        var reloaded = await ReloadExportsAsync();
        return reloaded.ExitCode == 0 ? new ShareHelperResponse() : new ShareHelperResponse(reloaded.Output.Trim());
    }

    private async Task<ShareHelperResponse> UnexportAsync(string name)
    {
        File.Delete(Path.Combine(options.ExportsDirectory, $"borgstudio-{name}.exports"));
        await ReloadExportsAsync();
        return new ShareHelperResponse();
    }

    private static Task<(int ExitCode, string Output)> ReloadExportsAsync() =>
        File.Exists("/usr/sbin/exportfs") ? RunAsync("exportfs", ["-ra"]) : Task.FromResult((0, string.Empty));

    /// <summary>
    /// Read only, for these clients; every access as the service account (which can read the mount),
    /// "insecure" for clients on unprivileged ports (macOS), and an fsid (FUSE has no device number).
    /// </summary>
    internal static string ExportLine(string path, IReadOnlyList<string> clients, int uid, int gid, int fsid) =>
        $"\"{path}\" " + string.Join(' ', clients.Select(client =>
            $"{client}(ro,no_subtree_check,all_squash,insecure,anonuid={uid},anongid={gid},fsid={fsid})")) + "\n";

    /// <summary>A number per mount for NFS (1 to 2^31): from the folder's name, the same each time.</summary>
    internal static int FsId(string name) =>
        (int)(BitConverter.ToUInt32(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)), 0) % int.MaxValue) + 1;

    /// <summary>An address, a network ("192.168.1.0/24", "fd00::/8") or a host name – nothing exports(5) would read as options.</summary>
    internal static bool IsNfsClient(string? client) => client is { Length: > 0 and <= 100 } && NfsClient().IsMatch(client);

    // --- SMB ---

    private async Task<ShareHelperResponse> ShareAsync(ShareHelperRequest request)
    {
        if (!CanShare)
        {
            return new ShareHelperResponse("Samba is not set up for BorgStudio on this machine.");
        }

        if (!IsShareName(request.Name) || MountPath(request.Path) is not { } path || !(request.Users ?? []).All(IsUserName))
        {
            return Invalid("share");
        }

        await samba.WaitAsync();
        try
        {
            Directory.CreateDirectory(options.SharesDirectory);
            await File.WriteAllTextAsync(Path.Combine(options.SharesDirectory, $"{request.Name}.conf"),
                ShareSection(request.Name!, path, [.. (request.Users ?? []).Select(UnixName)], options.ServiceUser));
            await ReloadSambaAsync();
        }
        finally
        {
            samba.Release();
        }

        return new ShareHelperResponse();
    }

    private async Task<ShareHelperResponse> UnshareAsync(string name)
    {
        await samba.WaitAsync();
        try
        {
            File.Delete(Path.Combine(options.SharesDirectory, $"{name}.conf"));
            await ReloadSambaAsync();
        }
        finally
        {
            samba.Release();
        }

        return new ShareHelperResponse();
    }

    /// <summary>
    /// A read-only share for these accounts. Files are read as the service account (which owns the
    /// mount folder); "valid users" with nobody in it lets no one in.
    /// </summary>
    internal static string ShareSection(string name, string path, IReadOnlyList<string> unixUsers, string serviceUser) => $"""
        [{name}]
           comment = BorgStudio (read only)
           path = {path}
           read only = yes
           browseable = yes
           guest ok = no
           force user = {serviceUser}
           valid users = {(unixUsers.Count == 0 ? "bs_nobody_" : string.Join(' ', unixUsers))}

        """;

    /// <summary>Writes the include file (every share's file) and the user map, then tells Samba.</summary>
    private async Task ReloadSambaAsync()
    {
        var shares = Directory.Exists(options.SharesDirectory)
            ? Directory.EnumerateFiles(options.SharesDirectory, "*.conf").Order(StringComparer.Ordinal).ToList()
            : [];
        await File.WriteAllTextAsync(options.IncludeFile,
            "# Written by BorgStudio Server; changes are overwritten.\n" + string.Concat(shares.Select(s => $"include = {s}\n")));
        if (File.Exists("/usr/bin/smbcontrol"))
        {
            await RunAsync("smbcontrol", ["smbd", "reload-config"]);
        }
    }

    private async Task<ShareHelperResponse> SetPasswordAsync(ShareHelperRequest request)
    {
        if (!CanShare)
        {
            return new ShareHelperResponse("Samba is not set up for BorgStudio on this machine.");
        }

        if (!IsUserName(request.Name) || request.Password is not { Length: >= 8 and <= 128 } password || password.Any(char.IsControl))
        {
            return Invalid("user name or password");
        }

        var account = UnixName(request.Name!);
        if ((await RunAsync("id", ["-u", account])).ExitCode != 0)
        {
            var created = await RunAsync("useradd", ["--system", "--no-create-home", "--home-dir", "/nonexistent", "--shell", "/usr/sbin/nologin", account]);
            if (created.ExitCode != 0)
            {
                return new ShareHelperResponse(created.Output.Trim());
            }
        }

        var set = await RunAsync("smbpasswd", ["-s", "-a", account], $"{password}\n{password}\n");
        if (set.ExitCode != 0)
        {
            return new ShareHelperResponse(set.Output.Trim());
        }

        await UpdateUserMapAsync(account, request.Name!);
        return new ShareHelperResponse();
    }

    private async Task<ShareHelperResponse> RemoveUserAsync(string userName)
    {
        var account = UnixName(userName);
        await RunAsync("smbpasswd", ["-x", account]);
        await RunAsync("userdel", [account]);
        await UpdateUserMapAsync(account, null);
        return new ShareHelperResponse();
    }

    /// <summary>"bs_alice = alice": users type their BorgStudio name, Samba uses the account.</summary>
    private async Task UpdateUserMapAsync(string account, string? userName)
    {
        await samba.WaitAsync();
        try
        {
            var lines = File.Exists(options.UserMapFile)
                ? (await File.ReadAllLinesAsync(options.UserMapFile)).Where(l => !l.StartsWith(account + " =", StringComparison.Ordinal)).ToList()
                : [];
            if (userName is not null)
            {
                lines.Add($"{account} = {userName}");
            }

            await File.WriteAllLinesAsync(options.UserMapFile, lines);
            await ReloadSambaAsync();
        }
        finally
        {
            samba.Release();
        }
    }

    /// <summary>The shares with a connection now (<c>smbstatus --shares</c>).</summary>
    private async Task<string[]> ActiveSharesAsync()
    {
        if (!File.Exists("/usr/bin/smbstatus"))
        {
            return [];
        }

        var status = await RunAsync("smbstatus", ["--shares"]);
        return [.. status.Output.Split('\n').Select(line => line.Trim().Split(' ', 2)[0]).Where(IsShareName).Distinct()];
    }

    /// <summary>Samba's account for a BorgStudio user: "bs_" + the name in letters, digits, "_" and "-" (at most 32 characters).</summary>
    internal static string UnixName(string userName)
    {
        var cleaned = new string([.. userName.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_')]);
        var name = "bs_" + cleaned;
        return name.Length > 32 ? name[..32] : name;
    }

    internal static bool IsShareName(string? name) => name is not null && ShareName().IsMatch(name) && name != "global" && name != "homes" && name != "printers";

    internal static bool IsUserName(string? name) => name is { Length: > 0 and <= 64 } && UserName().IsMatch(name);

    private static async Task<(int ExitCode, string Output)> RunAsync(string program, IReadOnlyList<string> arguments, string? input = null)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start)!;
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input);
            }

            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return (process.ExitCode, await output + await error);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            return (127, exception.Message);
        }
    }

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex MountFolderName();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex ShareName();

    [GeneratedRegex(@"^[A-Za-z0-9._@-]+$")]
    private static partial Regex UserName();

    [GeneratedRegex(@"^ssh://[A-Za-z0-9._-]+@[A-Za-z0-9._:\[\]-]+:[0-9]{1,5}/\./[A-Za-z0-9._/-]+$")]
    private static partial Regex SshLocation();

    [GeneratedRegex(@"^[A-Za-z0-9._/-]+$")]
    private static partial Regex ProgramName();

    [GeneratedRegex(@"^(\*\.)?[A-Za-z0-9][A-Za-z0-9.:-]*(/[0-9]{1,3})?$")]
    private static partial Regex NfsClient();
}
