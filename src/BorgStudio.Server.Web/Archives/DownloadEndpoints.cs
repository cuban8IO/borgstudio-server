using System.Formats.Tar;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Net.Http.Headers;
using System.Security.Claims;

using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Archives;

using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace BorgStudio.Server.Web.Archives;

/// <summary>
/// Downloads from an archive, streamed while borg reads them (nothing is stored on the server): a
/// file as it is, folders and selections as tar.gz (borg export-tar) or ZIP (converted on the fly).
/// Only for users who may look inside the repository; borg reads without its lock, so backups go on.
/// </summary>
internal static class DownloadEndpoints
{
    public const string File = "file";
    public const string Zip = "zip";
    public const string TarGz = "tar.gz";

    public static IEndpointRouteBuilder MapDownloadEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/repositories/{id:guid}/archives/{borgId}/download", DownloadAsync);
        return endpoints;
    }

    /// <summary>The address of a download: <paramref name="paths"/> of one folder (none: the whole archive or folder).</summary>
    public static string Url(Guid repositoryId, string borgId, string format, IEnumerable<string> paths) =>
        $"repositories/{repositoryId}/archives/{borgId}/download?format={Uri.EscapeDataString(format)}"
        + string.Concat(paths.Select(p => "&path=" + Uri.EscapeDataString(p)));

    private static async Task DownloadAsync(
        Guid id,
        string borgId,
        [FromQuery(Name = "path")] string[]? paths,
        [FromQuery] string? format,
        IDispatcher dispatcher,
        IBorgReader borg,
        HttpContext context,
        ILoggerFactory loggers)
    {
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var source = await dispatcher.QueryAsync(new GetArchiveSourceQuery(userId, id, borgId), context.RequestAborted);
        var selected = (paths ?? []).Select(p => p.Trim('/')).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        format ??= selected.Count == 1 ? File : Zip;
        if (source is null || format is not (File or Zip or TarGz) || (format == File && selected.Count != 1)
            || selected.Any(p => p.Split('/').Any(segment => segment is "." or "..")))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Selections come from one folder: in the download, paths start below it.
        var parents = selected.Select(Parent).Distinct(StringComparer.Ordinal).ToList();
        var parent = parents.Count == 1 ? parents[0] : string.Empty;
        var strip = parent.Length == 0 ? 0 : parent.Split('/').Length;
        var baseName = selected.Count == 1 ? Name(selected[0]) : parent.Length > 0 ? Name(parent) : source.ArchiveName;
        var fileName = format switch
        {
            File => baseName,
            TarGz => baseName + ".tar.gz",
            _ => baseName + ".zip",
        };

        var response = context.Response;
        response.ContentType = format switch
        {
            TarGz => "application/gzip",
            Zip => "application/zip",
            _ => "application/octet-stream",
        };
        response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = fileName }.ToString();
        response.Headers.CacheControl = "no-store";

        try
        {
            switch (format)
            {
                case File:
                    await borg.WriteFileAsync(source.Target, source.Secrets, source.ArchiveName, selected[0], response.Body, context.RequestAborted);
                    break;
                case TarGz:
                    await borg.WriteTarAsync(source.Target, source.Secrets, source.ArchiveName, selected, strip, gzip: true, response.Body,
                        context.RequestAborted);
                    break;
                default:
                    await WriteZipAsync(borg, source, selected, strip, context);
                    break;
            }
        }
        catch (BorgReadException exception)
        {
            loggers.CreateLogger(typeof(DownloadEndpoints)).LogWarning("Download from archive {Archive} failed: {Message}",
                source.ArchiveName, exception.Message);
            if (response.HasStarted)
            {
                // Half a file is worse than none: the browser shows the download as failed.
                context.Abort();
                return;
            }

            response.Clear();
            response.StatusCode = StatusCodes.Status502BadGateway;
            response.ContentType = "text/plain; charset=utf-8";
            await response.WriteAsync(exception.Message, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The browser cancelled the download.
        }
    }

    /// <summary>borg writes a tar stream; its entries go into a ZIP as they arrive.</summary>
    private static async Task WriteZipAsync(IBorgReader borg, ArchiveSource source, IReadOnlyList<string> paths, int strip, HttpContext context)
    {
        var cancellationToken = context.RequestAborted;
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 4 << 20, resumeWriterThreshold: 2 << 20));
        var producer = Task.Run(async () =>
        {
            // Not disposed: that would end the stream normally even when borg failed, and the ZIP would look complete.
            var tar = pipe.Writer.AsStream(leaveOpen: true);
            try
            {
                await borg.WriteTarAsync(source.Target, source.Secrets, source.ArchiveName, paths, strip, gzip: false, tar, cancellationToken);
                await tar.FlushAsync(cancellationToken);
            }
            catch (Exception exception)
            {
                await pipe.Writer.CompleteAsync(exception);
                throw;
            }

            await pipe.Writer.CompleteAsync();
        }, cancellationToken);

        // ZipArchive writes synchronously; a buffer keeps the writes to the network large.
        context.Features.Get<IHttpBodyControlFeature>()!.AllowSynchronousIO = true;
        try
        {
            await using var buffered = new BufferedStream(context.Response.Body, 1 << 16);
            using (var zip = new ZipArchive(buffered, ZipArchiveMode.Create, leaveOpen: true))
            {
                await using var tar = new TarReader(pipe.Reader.AsStream());
                while (await tar.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
                {
                    var name = entry.Name.TrimStart('/');
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    switch (entry.EntryType)
                    {
                        case TarEntryType.Directory:
                            zip.CreateEntry(name.TrimEnd('/') + "/").LastWriteTime = entry.ModificationTime;
                            break;
                        case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                            var file = zip.CreateEntry(name, CompressionLevel.Fastest);
                            file.LastWriteTime = entry.ModificationTime;
                            await using (var target = file.Open())
                            {
                                if (entry.DataStream is { } data)
                                {
                                    await data.CopyToAsync(target, cancellationToken);
                                }
                            }

                            break;

                        // Links have no place in a ZIP; tar.gz keeps them.
                    }
                }
            }

            await buffered.FlushAsync(cancellationToken);
        }
        finally
        {
            await pipe.Reader.CompleteAsync();
        }

        await producer;
    }

    private static string Parent(string path) => path.LastIndexOf('/') is var slash and > 0 ? path[..slash] : string.Empty;

    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}
