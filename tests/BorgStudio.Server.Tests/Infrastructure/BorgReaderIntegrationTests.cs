using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;

using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Domain.Maintenance;
using BorgStudio.Server.Infrastructure;
using BorgStudio.Server.Infrastructure.Archives;
using BorgStudio.Server.Infrastructure.Ssh;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BorgStudio.Server.Tests.Infrastructure;

/// <summary>
/// The server's borg against a real repository: listing, contents, downloads, check, prune, delete
/// and compact. Runs where borg is installed (the Linux CI job); passes without doing anything elsewhere.
/// </summary>
public sealed class BorgReaderIntegrationTests : IDisposable
{
    private const string Borg = "/usr/bin/borg";
    private const string Passphrase = "integration";

    private readonly string work = Path.Combine(Path.GetTempPath(), "borgstudio-borg-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(work))
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public async Task EverythingTheServerDoes_WorksWithRealBorg()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(Borg))
        {
            return;
        }

        var repository = Path.Combine(work, "repo");
        var source = Path.Combine(work, "source");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "first");
        await File.WriteAllTextAsync(Path.Combine(source, "sub", "b.txt"), "below");
        await BorgAsync("init", "--encryption=repokey-blake2", repository);
        await BorgAsync("create", $"{repository}::laptop-1", source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), "second");
        await BorgAsync("create", $"{repository}::laptop-2", source);
        await BorgAsync("create", $"{repository}::desktop-1", source);

        var reader = new BorgReader(Options.Create(new SshOptions { BorgPath = Borg }), new ServerPaths(Path.Combine(work, "data")), null!,
            NullLogger<BorgReader>.Instance);
        var target = new BorgTarget(Guid.NewGuid(), repository);
        var secrets = new BorgSecrets(Passphrase, null);
        Assert.True(reader.IsAvailable);

        var listed = await reader.ListAsync(target, secrets, CancellationToken.None);
        Assert.True(listed.Succeeded, listed.Message);
        Assert.Equal(["desktop-1", "laptop-2", "laptop-1"], listed.Archives!.Select(a => a.Name));
        Assert.All(listed.Archives!, a => Assert.False(string.IsNullOrEmpty(a.Hostname)));
        var details = Assert.Single((await reader.DetailsAsync(target, secrets, 1, CancellationToken.None)).Archives!);
        Assert.True(details.OriginalBytes > 0);

        var wrong = await reader.ListAsync(target, secrets with { Passphrase = "wrong" }, CancellationToken.None);
        Assert.Equal(BorgReadProblem.WrongPassphrase, wrong.Problem);

        // Contents, without the lock.
        var entries = new List<ArchiveEntry>();
        await foreach (var entry in reader.ListContentsAsync(target, secrets, "laptop-2", CancellationToken.None))
        {
            entries.Add(entry);
        }

        var root = source.TrimStart('/');
        Assert.Equal(6, entries.Single(e => e.Path == $"{root}/a.txt").Size);
        Assert.True(entries.Single(e => e.Path == $"{root}/sub").IsFolder);

        using (var file = new MemoryStream())
        {
            await reader.WriteFileAsync(target, secrets, "laptop-1", $"{root}/a.txt", file, CancellationToken.None);
            Assert.Equal("first", System.Text.Encoding.UTF8.GetString(file.ToArray()));
        }

        using (var tar = new MemoryStream())
        {
            var strip = root.Split('/').Length - 1;
            await reader.WriteTarAsync(target, secrets, "laptop-2", [root], strip, gzip: false, tar, CancellationToken.None);
            tar.Position = 0;
            var names = new List<string>();
            await using var entriesOfTar = new TarReader(tar);
            while (await entriesOfTar.GetNextEntryAsync() is { } entry)
            {
                names.Add(entry.Name);
            }

            Assert.Contains("source/sub/b.txt", names);
        }

        using (var gzip = new MemoryStream())
        {
            await reader.WriteTarAsync(target, secrets, "laptop-2", [$"{root}/sub"], 0, gzip: true, gzip, CancellationToken.None);
            gzip.Position = 0;
            await using var decompressed = new GZipStream(gzip, CompressionMode.Decompress);
            await using var entriesOfTar = new TarReader(decompressed);
            Assert.NotNull(await entriesOfTar.GetNextEntryAsync());
        }

        // Maintenance, with the lock.
        var check = await reader.CheckAsync(target, secrets, verifyData: true, null, CancellationToken.None);
        Assert.True(check.Ok, string.Join(" ", check.Problems));
        Assert.Equal(["laptop-1"], await reader.PruneAsync(target, secrets, new PruneRule("laptop-", Last: 1), CancellationToken.None));
        await reader.DeleteAsync(target, secrets, ["desktop-1"], CancellationToken.None);
        var freed = await reader.CompactAsync(target, secrets, null, CancellationToken.None);
        Assert.True(freed is null or >= 0);
        Assert.Equal(["laptop-2"], (await reader.ListAsync(target, secrets, CancellationToken.None)).Archives!.Select(a => a.Name));
    }

    private async Task BorgAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo(Borg) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["BORG_PASSPHRASE"] = Passphrase;
        start.Environment["BORG_BASE_DIR"] = Path.Combine(work, "client");
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"borg {string.Join(' ', arguments)}: {await error}");
    }
}
