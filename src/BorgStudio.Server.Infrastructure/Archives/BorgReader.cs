using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Storage;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Infrastructure.Ssh;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BorgStudio.Server.Infrastructure.Archives;

/// <summary>
/// Runs the server's borg as a client of a repository: on this server's folder directly, on an
/// external datastore through ssh with the datastore's key. borg's cache and security files live
/// in data/borg-client; a keyfile repository's key is written there only while borg runs.
/// </summary>
internal sealed partial class BorgReader(
    IOptions<SshOptions> options,
    ServerPaths paths,
    IRemoteStorage remoteStorage,
    ILogger<BorgReader> logger) : IBorgReader
{
    private static readonly TimeSpan ListTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DetailsTimeout = TimeSpan.FromMinutes(30);

    /// <summary>borg waits this long for a lock someone else holds before it gives up.</summary>
    private const string LockWaitSeconds = "10";

    private string BorgPath => options.Value.ResolvedBorgPath;

    private string BaseDirectory => Path.Combine(paths.DataDirectory, "borg-client");

    public bool IsAvailable => OperatingSystem.IsLinux() && File.Exists(BorgPath);

    public Task<BorgReadResult> ListAsync(BorgTarget target, BorgSecrets secrets, CancellationToken cancellationToken) =>
        RunAsync(target, secrets, ["list", "--json", "--format", "{comment}{hostname}{username}"], ListTimeout, cancellationToken);

    public Task<BorgReadResult> DetailsAsync(BorgTarget target, BorgSecrets secrets, int last, CancellationToken cancellationToken) =>
        RunAsync(target, secrets, ["info", "--json", "--last", last.ToString(CultureInfo.InvariantCulture)], DetailsTimeout, cancellationToken);

    public async IAsyncEnumerable<ArchiveEntry> ListContentsAsync(
        BorgTarget target, BorgSecrets secrets, string archive, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var run = await StartAsync(target, secrets, ["--bypass-lock", "list", "--json-lines", "--format", "{type}{path}{size}{mtime}{linktarget}"],
            $"{Location(target)}::{archive}", cancellationToken);
        var error = run.Process.StandardError.ReadToEndAsync(cancellationToken);
        while (await run.Process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            if (ParseEntry(line) is { } entry)
            {
                yield return entry;
            }
        }

        await run.Process.WaitForExitAsync(cancellationToken);
        if (run.Process.ExitCode is not (0 or 1))
        {
            throw new BorgReadException(ParseError(await error, run.Process.ExitCode));
        }
    }

    public async Task WriteFileAsync(BorgTarget target, BorgSecrets secrets, string archive, string path, Stream output, CancellationToken cancellationToken)
    {
        using var run = await StartAsync(target, secrets, ["--bypass-lock", "extract", "--stdout"], $"{Location(target)}::{archive}", cancellationToken,
            trailing: [path]);
        await CopyAsync(run, output, cancellationToken);
    }

    public async Task WriteTarAsync(
        BorgTarget target,
        BorgSecrets secrets,
        string archive,
        IReadOnlyList<string> paths,
        int stripComponents,
        bool gzip,
        Stream output,
        CancellationToken cancellationToken)
    {
        List<string> command = ["--bypass-lock", "export-tar", "--tar-filter", gzip ? "gzip" : "cat"];
        if (stripComponents > 0)
        {
            command.AddRange(["--strip-components", stripComponents.ToString(CultureInfo.InvariantCulture)]);
        }

        using var run = await StartAsync(target, secrets, command, $"{Location(target)}::{archive}", cancellationToken, trailing: ["-", .. paths]);
        await CopyAsync(run, output, cancellationToken);
    }

    private static async Task CopyAsync(BorgRun run, Stream output, CancellationToken cancellationToken)
    {
        // If the browser goes away (or the connection breaks), this throws and borg ends with the run.
        var error = run.Process.StandardError.ReadToEndAsync(cancellationToken);
        await run.Process.StandardOutput.BaseStream.CopyToAsync(output, cancellationToken);
        await run.Process.WaitForExitAsync(cancellationToken);

        if (run.Process.ExitCode is not (0 or 1))
        {
            throw new BorgReadException(ParseError(await error, run.Process.ExitCode));
        }
    }

    private async Task<BorgReadResult> RunAsync(
        BorgTarget target, BorgSecrets secrets, IReadOnlyList<string> command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new CancellationTokenSource(timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
            using var run = await StartAsync(target, secrets, ["--lock-wait", LockWaitSeconds, .. command], Location(target), linked.Token);
            var output = run.Process.StandardOutput.ReadToEndAsync(linked.Token);
            var error = run.Process.StandardError.ReadToEndAsync(linked.Token);
            await run.Process.WaitForExitAsync(linked.Token);

            var json = await output;
            var log = await error;
            if (run.Process.ExitCode is 0 or 1)
            {
                return new BorgReadResult(ParseArchives(json));
            }

            var failed = ParseError(log, run.Process.ExitCode);
            logger.LogDebug("borg {Command} for {Repository} failed: {Problem} {Message}", command[0], target.RepositoryId, failed.Problem, failed.Message);
            return failed;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or JsonException or InvalidOperationException)
        {
            return BorgReadResult.Failed(BorgReadProblem.Other, exception.Message);
        }
    }

    /// <summary>
    /// Starts <c>borg --log-json &lt;command&gt; &lt;location&gt; &lt;trailing&gt;</c> with the repository's secrets; a
    /// keyfile repository's key is written for borg and deleted when the run is disposed.
    /// </summary>
    private async Task<BorgRun> StartAsync(
        BorgTarget target,
        BorgSecrets secrets,
        IReadOnlyList<string> command,
        string location,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? trailing = null)
    {
        Directory.CreateDirectory(BaseDirectory);
        var start = new ProcessStartInfo(BorgPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("--log-json");
        foreach (var argument in command)
        {
            start.ArgumentList.Add(argument);
        }

        start.ArgumentList.Add(location);
        foreach (var argument in trailing ?? [])
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["BORG_BASE_DIR"] = BaseDirectory;
        start.Environment["BORG_PASSPHRASE"] = secrets.Passphrase;
        start.Environment["BORG_DISPLAY_PASSPHRASE"] = "no";
        start.Environment["BORG_RELOCATED_REPO_ACCESS_IS_OK"] = "yes";
        start.Environment["BORG_UNKNOWN_UNENCRYPTED_REPO_ACCESS_IS_OK"] = "yes";
        start.Environment["LANG"] = "C.UTF-8";
        if (target.Remote is { } remote)
        {
            var storage = (RemoteStorage)remoteStorage;
            start.Environment["BORG_RSH"] = Shell.Join([storage.SshPath, .. storage.SshOptions(remote)]);
            start.Environment["BORG_REMOTE_PATH"] = remote.RemoteBorg;
        }

        string? keyFile = null;
        if (secrets.KeyFile is { } key)
        {
            var keys = Path.Combine(BaseDirectory, "keyfiles");
            Directory.CreateDirectory(keys);
            keyFile = Path.Combine(keys, Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(keyFile, string.Empty, cancellationToken);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            await File.WriteAllTextAsync(keyFile, key, cancellationToken);
            start.Environment["BORG_KEY_FILE"] = keyFile;
        }

        try
        {
            var process = Process.Start(start) ?? throw new InvalidOperationException("borg did not start.");
            process.StandardInput.Close();
            return new BorgRun(process, keyFile);
        }
        catch
        {
            BorgRun.DeleteKey(keyFile);
            throw;
        }
    }

    /// <summary>A running borg; disposing it ends it (if still running) and deletes a written key.</summary>
    private sealed class BorgRun(Process process, string? keyFile) : IDisposable
    {
        public Process Process { get; } = process;

        public static void DeleteKey(string? keyFile)
        {
            if (keyFile is null)
            {
                return;
            }

            try
            {
                File.Delete(keyFile);
            }
            catch (IOException)
            {
            }
        }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
            }

            Process.Dispose();
            DeleteKey(keyFile);
        }
    }

    /// <summary>One line of <c>borg list --json-lines</c>; <c>null</c> for anything else.</summary>
    internal static ArchiveEntry? ParseEntry(string line)
    {
        if (!line.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var item = document.RootElement;
            if (!item.TryGetProperty("path", out var path) || path.GetString() is not { Length: > 0 } text)
            {
                return null;
            }

            var type = item.TryGetProperty("type", out var letter) && letter.GetString() is { Length: > 0 } t ? t[0] : '-';
            var size = item.TryGetProperty("size", out var bytes) && bytes.ValueKind == JsonValueKind.Number ? bytes.GetInt64() : 0;
            var modified = item.TryGetProperty("mtime", out var mtime)
                && DateTimeOffset.TryParse(mtime.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
                ? parsed
                : DateTimeOffset.MinValue;
            var link = item.TryGetProperty("linktarget", out var target) && target.GetString() is { Length: > 0 } linkTarget ? linkTarget : null;
            return new ArchiveEntry(text.TrimStart('/'), type, size, modified, link);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string Location(BorgTarget target) => target.Remote is { } remote
        ? $"ssh://{remote.UserName}@{remote.Host}:{remote.Port.ToString(CultureInfo.InvariantCulture)}/./{target.Path.TrimStart('/')}"
        : target.Path;

    /// <summary>The "archives" of <c>borg list --json</c> or <c>borg info --json</c>, newest first.</summary>
    internal static IReadOnlyList<ArchiveFacts> ParseArchives(string json)
    {
        using var document = JsonDocument.Parse(json);
        var archives = new List<ArchiveFacts>();
        foreach (var archive in document.RootElement.GetProperty("archives").EnumerateArray())
        {
            // borg 1.x writes this server's local time without an offset.
            var start = archive.TryGetProperty("start", out var started)
                && DateTimeOffset.TryParse(started.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
                ? parsed
                : DateTimeOffset.MinValue;
            var stats = archive.TryGetProperty("stats", out var values) ? values : (JsonElement?)null;
            archives.Add(new ArchiveFacts(archive.GetProperty("id").GetString()!, archive.GetProperty("name").GetString()!, start)
            {
                Hostname = Text(archive, "hostname"),
                Username = Text(archive, "username"),
                Comment = Text(archive, "comment"),
                DurationSeconds = archive.TryGetProperty("duration", out var seconds) && seconds.ValueKind == JsonValueKind.Number ? seconds.GetDouble() : null,
                OriginalBytes = stats?.GetProperty("original_size").GetInt64(),
                CompressedBytes = stats?.GetProperty("compressed_size").GetInt64(),
                Files = stats?.GetProperty("nfiles").GetInt64(),
            });
        }

        // borg lists oldest first; borg 1.2 gives times to the second only, so equal times keep borg's order, reversed.
        return [.. archives.Select((archive, index) => (archive, index))
            .OrderByDescending(entry => entry.archive.Start).ThenByDescending(entry => entry.index).Select(entry => entry.archive)];

        static string? Text(JsonElement archive, string key) =>
            archive.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
                ? text
                : null;
    }

    /// <summary>What went wrong, from borg's --log-json lines (the last error's message id) and its exit code.</summary>
    internal static BorgReadResult ParseError(string log, int exitCode)
    {
        string? messageId = null;
        string? message = null;
        var plain = new List<string>();
        foreach (var line in log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{'))
            {
                plain.Add(line);
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.TryGetProperty("levelname", out var level) && level.GetString() is "ERROR" or "CRITICAL")
                {
                    messageId = root.TryGetProperty("msgid", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : messageId;
                    message = root.TryGetProperty("message", out var text) ? text.GetString() : message;
                }
            }
            catch (JsonException)
            {
                plain.Add(line);
            }
        }

        message ??= plain.Count > 0 ? string.Join(" ", plain.TakeLast(3)) : $"borg ended with exit code {exitCode}";
        var all = message + " " + string.Join(" ", plain);
        var problem = messageId switch
        {
            _ when all.Contains("Permission denied", StringComparison.Ordinal)
                || all.Contains("Connection closed", StringComparison.Ordinal)
                || all.Contains("Could not resolve", StringComparison.Ordinal)
                || all.Contains("Host key verification failed", StringComparison.Ordinal) => BorgReadProblem.Unreachable,
            null => BorgReadProblem.Other,
            _ when messageId.Contains("PassphraseWrong", StringComparison.Ordinal) => BorgReadProblem.WrongPassphrase,
            _ when messageId.Contains("Keyfile", StringComparison.Ordinal) || messageId.Contains("NoPassphrase", StringComparison.Ordinal) => BorgReadProblem.KeyMissing,
            _ when messageId.Contains("DoesNotExist", StringComparison.Ordinal) || messageId.Contains("InvalidRepository", StringComparison.Ordinal) => BorgReadProblem.NotARepository,
            _ when messageId.Contains("Lock", StringComparison.Ordinal) => BorgReadProblem.Locked,
            _ when messageId.Contains("ConnectionClosed", StringComparison.Ordinal) => BorgReadProblem.Unreachable,
            _ => BorgReadProblem.Other,
        };
        return BorgReadResult.Failed(problem, message.Length > 400 ? message[..400] : message);
    }
}

/// <summary>A command line as a POSIX shell (and borg, for BORG_RSH) splits it.</summary>
internal static class Shell
{
    public static string Join(IEnumerable<string> arguments) => string.Join(" ", arguments.Select(Quote));

    public static string Quote(string argument)
    {
        if (argument.Length > 0 && argument.All(c => char.IsAsciiLetterOrDigit(c) || "-_./=:@,+%".Contains(c)))
        {
            return argument;
        }

        var quoted = new StringBuilder("'");
        quoted.Append(argument.Replace("'", "'\"'\"'", StringComparison.Ordinal));
        return quoted.Append('\'').ToString();
    }
}
