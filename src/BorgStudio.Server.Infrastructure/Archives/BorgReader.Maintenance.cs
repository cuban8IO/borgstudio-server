using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Maintenance;
using BorgStudio.Server.Domain.Maintenance;

namespace BorgStudio.Server.Infrastructure.Archives;

/// <summary>check, prune, delete and compact – with borg's lock (the caller holds the repository's gate).</summary>
internal sealed partial class BorgReader : IBorgMaintenance
{
    /// <summary>borg waits this long for someone else's lock (a client outside the SSH service) before it gives up.</summary>
    private const string MaintenanceLockWaitSeconds = "60";

    public async Task<BorgCheckResult> CheckAsync(
        BorgTarget target, BorgSecrets secrets, bool verifyData, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        List<string> command = ["--lock-wait", MaintenanceLockWaitSeconds, "check", "--progress"];
        if (verifyData)
        {
            command.Add("--verify-data");
        }

        var (exitCode, log) = await RunWithProgressAsync(target, secrets, command, progress, cancellationToken);
        if (exitCode == 0)
        {
            return new BorgCheckResult(true, []);
        }

        // 1 (borg's "warning"): the check ran and found problems; more: borg could not check at all.
        return exitCode == 1
            ? new BorgCheckResult(false, Errors(log) is { Count: > 0 } errors ? errors : Messages(log).TakeLast(10).ToList())
            : throw new BorgReadException(ParseError(log, exitCode));
    }

    public async Task<IReadOnlyList<string>> PruneAsync(BorgTarget target, BorgSecrets secrets, PruneRule rule, CancellationToken cancellationToken)
    {
        List<string> command = ["--lock-wait", MaintenanceLockWaitSeconds, "prune", "--list", "--glob-archives", rule.Glob];
        void Keep(string option, int count)
        {
            if (count > 0)
            {
                command.AddRange([option, count.ToString(CultureInfo.InvariantCulture)]);
            }
        }

        Keep("--keep-last", rule.Last);
        Keep("--keep-hourly", rule.Hourly);
        Keep("--keep-daily", rule.Daily);
        Keep("--keep-weekly", rule.Weekly);
        Keep("--keep-monthly", rule.Monthly);
        Keep("--keep-yearly", rule.Yearly);
        if (rule.WithinDays > 0)
        {
            command.AddRange(["--keep-within", $"{rule.WithinDays.ToString(CultureInfo.InvariantCulture)}d"]);
        }

        var (exitCode, log) = await RunWithProgressAsync(target, secrets, command, null, cancellationToken);
        if (exitCode is not (0 or 1))
        {
            throw new BorgReadException(ParseError(log, exitCode));
        }

        return [.. Messages(log).Select(m => PrunedArchive().Match(m.Trim())).Where(m => m.Success).Select(m => m.Groups["name"].Value)];
    }

    public async Task DeleteAsync(BorgTarget target, BorgSecrets secrets, IReadOnlyList<string> archives, CancellationToken cancellationToken)
    {
        if (archives.Count == 0)
        {
            return;
        }

        var (exitCode, log) = await RunWithProgressAsync(target, secrets, ["--lock-wait", MaintenanceLockWaitSeconds, "delete"], null, cancellationToken,
            trailing: archives);
        if (exitCode is not (0 or 1))
        {
            throw new BorgReadException(ParseError(log, exitCode));
        }
    }

    public async Task<long?> CompactAsync(BorgTarget target, BorgSecrets secrets, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        // --info: borg tells how much it freed only at info level.
        var (exitCode, log) = await RunWithProgressAsync(target, secrets, ["--lock-wait", MaintenanceLockWaitSeconds, "compact", "--info", "--progress"],
            progress, cancellationToken);
        if (exitCode is not (0 or 1))
        {
            throw new BorgReadException(ParseError(log, exitCode));
        }

        return Messages(log).Select(ParseFreed).LastOrDefault(bytes => bytes is not null);
    }

    /// <summary>Runs borg on the repository, reporting its progress lines; returns the exit code and its log.</summary>
    private async Task<(int ExitCode, string Log)> RunWithProgressAsync(
        BorgTarget target,
        BorgSecrets secrets,
        IReadOnlyList<string> command,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? trailing = null)
    {
        try
        {
            using var run = await StartAsync(target, secrets, command, Location(target), cancellationToken, trailing);
            var output = run.Process.StandardOutput.ReadToEndAsync(cancellationToken);
            var log = new System.Text.StringBuilder();
            while (await run.Process.StandardError.ReadLineAsync(cancellationToken) is { } line)
            {
                if (ParseProgress(line) is { } fraction)
                {
                    progress?.Report(fraction);
                }
                else
                {
                    log.AppendLine(line);
                }
            }

            await run.Process.WaitForExitAsync(cancellationToken);
            await output;
            return (run.Process.ExitCode, log.ToString());
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            throw new BorgReadException(BorgReadResult.Failed(BorgReadProblem.Other, exception.Message));
        }
    }

    /// <summary>A <c>progress_percent</c> line: how far borg is (0–1); <c>null</c> for any other line.</summary>
    internal static double? ParseProgress(string line)
    {
        if (!line.Contains("\"progress_percent\"", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("finished", out var finished) && finished.ValueKind == JsonValueKind.True)
            {
                return 1;
            }

            return root.TryGetProperty("current", out var current) && root.TryGetProperty("total", out var total)
                && current.ValueKind == JsonValueKind.Number && total.ValueKind == JsonValueKind.Number && total.GetDouble() > 0
                ? Math.Clamp(current.GetDouble() / total.GetDouble(), 0, 1)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>"compaction freed about 1.23 GB repository space." (decimal units) in bytes.</summary>
    internal static long? ParseFreed(string message)
    {
        var match = CompactFreed().Match(message);
        if (!match.Success || !double.TryParse(match.Groups["value"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return null;
        }

        var power = "BkMGTPEZY".IndexOf(match.Groups["unit"].Value[0], StringComparison.Ordinal);
        return (long)Math.Max(0, Math.Round(value * Math.Pow(1000, Math.Max(0, power))));
    }

    /// <summary>The messages of borg's --log-json lines (and plain lines as they are).</summary>
    internal static IReadOnlyList<string> Messages(string log) => [.. LogLines(log).Select(l => l.Message)];

    /// <summary>The error messages of borg's log.</summary>
    internal static IReadOnlyList<string> Errors(string log) =>
        [.. LogLines(log).Where(l => l.Level is "ERROR" or "CRITICAL").Select(l => l.Message).Where(m => m.Length > 0).Distinct().Take(50)];

    private static IEnumerable<(string? Level, string Message)> LogLines(string log)
    {
        foreach (var line in log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{'))
            {
                yield return (null, line);
                continue;
            }

            string? level = null;
            string? message = null;
            try
            {
                using var document = JsonDocument.Parse(line);
                level = document.RootElement.TryGetProperty("levelname", out var l) ? l.GetString() : null;
                message = document.RootElement.TryGetProperty("message", out var m) ? m.GetString() : null;
            }
            catch (JsonException)
            {
                message = line;
            }

            if (message is not null)
            {
                yield return (level, message);
            }
        }
    }

    [GeneratedRegex(@"^Pruning archive[^:]*:\s+(?<name>.+?)\s+\S+,?\s+\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\s+\[[0-9a-f]+\]$", RegexOptions.CultureInvariant)]
    private static partial Regex PrunedArchive();

    [GeneratedRegex(@"compaction freed about (?<value>-?[0-9.]+) (?<unit>[kMGTPEZY]?B)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CompactFreed();
}
