using System.Globalization;
using System.Text.Json;

using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Shares;

using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace BorgStudio.Server.Web.Api;

/// <summary>
/// Restoring through the server, for the app: the archives of a repository, what is in them, the search
/// over all of them, the files as a tar stream, and mounts shared over SMB. Looking inside (folders,
/// search, files, mounts) needs what the web interface needs: the server has the passphrase and the user
/// is an owner, an administrator or has a full share.
/// </summary>
internal static partial class ApiEndpoints
{
    private static void MapArchiveEndpoints(RouteGroupBuilder secured)
    {
        secured.MapGet("/repositories/{id:guid}/archives", GetArchivesAsync);
        secured.MapPost("/repositories/{id:guid}/archives/read", ReadArchivesAsync);
        secured.MapGet("/repositories/{id:guid}/archives/{borgId}/folder", GetFolderAsync);
        secured.MapGet("/repositories/{id:guid}/archives/{borgId}/contents", GetContentsAsync);
        secured.MapGet("/repositories/{id:guid}/archives/{borgId}/tar", GetTarAsync);
        secured.MapGet("/repositories/{id:guid}/search", SearchAsync);
        secured.MapGet("/repositories/{id:guid}/mounts", GetMountsAsync);
        secured.MapPost("/repositories/{id:guid}/mounts", MountAsync);
        secured.MapPost("/repositories/{id:guid}/mounts/{mountId:guid}/keep", KeepMountAsync);
        secured.MapDelete("/repositories/{id:guid}/mounts/{mountId:guid}", UnmountAsync);
        secured.MapGet("/smb", GetSmbAsync);
        secured.MapPut("/smb/password", SetSmbPasswordAsync);
    }

    /// <param name="Id">borg's archive id.</param>
    /// <param name="AddedSize">What the archive added to the repository (from the backup report).</param>
    public sealed record ArchiveResponse(
        string Id,
        string Name,
        DateTimeOffset Start,
        string? Hostname,
        string? Username,
        string? Comment,
        double? DurationSeconds,
        long? OriginalSize,
        long? CompressedSize,
        long? AddedSize,
        long? Files);

    /// <param name="ServerReads">The server read the list itself (it has the passphrase).</param>
    /// <param name="CanReadContents">The user may look inside: folders, search, files and mounts.</param>
    /// <param name="ListedAt">When the list was read or reported; <c>null</c> if nobody did yet.</param>
    public sealed record ArchivesResponse(bool ServerReads, bool CanReadContents, DateTimeOffset? ListedAt, IReadOnlyList<ArchiveResponse> Archives);

    private static async Task<Results<Ok<ArchivesResponse>, JsonHttpResult<ApiError>>> GetArchivesAsync(
        Guid id, IDispatcher dispatcher, HttpContext context)
    {
        var userId = UserId(context.User);
        if (await dispatcher.QueryAsync(new GetRepositoryArchivesQuery(userId, id), context.RequestAborted) is not { } list)
        {
            return NotFound();
        }

        return TypedResults.Ok(new ArchivesResponse(
            list.ReadByServer,
            await dispatcher.QueryAsync(new CanReadArchiveContentsQuery(userId, id), context.RequestAborted),
            list.ReportedAt,
            [.. list.Archives.Select(a => new ArchiveResponse(
                a.BorgId, a.Name, a.Start, a.Hostname, a.Username, a.Comment, a.DurationSeconds, a.OriginalBytes, a.CompressedBytes, a.AddedBytes, a.Files))]));
    }

    /// <param name="Outcome">"read"; "busy" when a client uses the repository (the server reads it afterwards).</param>
    public sealed record ReadArchivesResponse(string Outcome);

    /// <summary>The server reads the archive list now (after the app changed the repository).</summary>
    private static async Task<Results<Ok<ReadArchivesResponse>, JsonHttpResult<ApiError>>> ReadArchivesAsync(
        Guid id, IDispatcher dispatcher, HttpContext context)
    {
        var result = await dispatcher.SendAsync(new ReadRepositoryArchivesCommand(UserId(context.User), id), context.RequestAborted);
        return result.Outcome switch
        {
            ServerReadOutcome.Read => TypedResults.Ok(new ReadArchivesResponse("read")),
            ServerReadOutcome.Busy => TypedResults.Ok(new ReadArchivesResponse("busy")),
            ServerReadOutcome.NoKey => TypedResults.Json(new ApiError("no_key", "The server cannot read this repository."), statusCode: StatusCodes.Status409Conflict),
            _ => TypedResults.Json(new ApiError("failed", result.Message ?? "The server could not read the repository."),
                statusCode: StatusCodes.Status502BadGateway),
        };
    }

    /// <param name="Type">As borg lists it: "d" folder, "-" file, "l" link, others for devices and pipes.</param>
    public sealed record FolderEntryResponse(string Name, string Path, string Type, long Size, DateTimeOffset? ModifiedAt, string? LinkTarget);

    /// <param name="Indexed">The server knows the archive's contents; until then <paramref name="Entries"/> is empty (ask again).</param>
    /// <param name="IndexingItems">Items read so far while the server reads the archive's contents.</param>
    public sealed record FolderResponse(
        string ArchiveId, string ArchiveName, DateTimeOffset Start, string Folder, bool Indexed, long? IndexingItems, IReadOnlyList<FolderEntryResponse> Entries);

    /// <summary>
    /// What is in a folder of an archive (none: its top). An archive the server has not read the contents
    /// of yet is read first; the app asks again until <c>indexed</c>.
    /// </summary>
    private static async Task<Results<Ok<FolderResponse>, JsonHttpResult<ApiError>>> GetFolderAsync(
        Guid id, string borgId, [FromQuery] string? path, IDispatcher dispatcher, HttpContext context)
    {
        var folder = await dispatcher.QueryAsync(new GetArchiveFolderQuery(UserId(context.User), id, borgId, path ?? string.Empty), context.RequestAborted);
        if (folder is null)
        {
            return NoContents();
        }

        return TypedResults.Ok(new FolderResponse(
            folder.BorgId,
            folder.ArchiveName,
            folder.Start,
            folder.Folder,
            folder.Entries is not null,
            folder.IndexingItems,
            [.. (folder.Entries ?? []).Select(e => new FolderEntryResponse(
                e.Name, e.Path, e.Type.ToString(), e.Size, e.ModifiedAt, e.LinkTarget))]));
    }

    /// <summary>The answer while the server reads an archive's contents: the app asks again.</summary>
    public sealed record ContentsPendingResponse(bool Indexed, long? IndexingItems);

    /// <summary>
    /// Every item of an archive, one JSON object per line as <c>borg list --json-lines</c> writes it (path,
    /// type, size, mtime, linktarget), from the server's index: the app builds its folder tree and search
    /// from it as from borg. While the server still reads the archive it answers 202 with how far it is.
    /// </summary>
    private static async Task GetContentsAsync(Guid id, string borgId, IDispatcher dispatcher, HttpContext context)
    {
        var contents = await dispatcher.QueryAsync(new GetArchiveEntriesQuery(UserId(context.User), id, borgId), context.RequestAborted);
        if (contents is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, NoContentsError);
            return;
        }

        var response = context.Response;
        if (contents.Entries is not { } entries)
        {
            response.StatusCode = StatusCodes.Status202Accepted;
            await response.WriteAsJsonAsync(new ContentsPendingResponse(false, contents.IndexingItems), context.RequestAborted);
            return;
        }

        response.ContentType = "application/x-ndjson";
        response.Headers.CacheControl = "no-store";
        await using var buffered = new BufferedStream(response.Body, 1 << 16);
        var newLine = "\n"u8.ToArray();
        await foreach (var entry in entries.WithCancellation(context.RequestAborted))
        {
            await using (var line = new Utf8JsonWriter(buffered))
            {
                line.WriteStartObject();
                line.WriteString("path", entry.Path);
                line.WriteString("type", entry.Type.ToString());
                line.WriteNumber("size", entry.Size);
                if (entry.ModifiedAt is { } modified)
                {
                    line.WriteString("mtime", modified.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture));
                }

                if (entry.LinkTarget is { } target)
                {
                    line.WriteString("linktarget", target);
                }

                line.WriteEndObject();
            }

            await buffered.WriteAsync(newLine, context.RequestAborted);
        }

        await buffered.FlushAsync(context.RequestAborted);
    }

    public sealed record SearchArchiveResponse(string Id, string Name);

    /// <param name="Archives">The archives that hold this version of the item, newest first.</param>
    public sealed record SearchHitResponse(string Path, string Type, long Size, DateTimeOffset? ModifiedAt, IReadOnlyList<SearchArchiveResponse> Archives);

    /// <param name="Indexed">How many of the <paramref name="Archives"/> the search knows (the server reads the others in the background).</param>
    /// <param name="More">There are more hits than these.</param>
    public sealed record SearchResponse(int Indexed, int Archives, bool More, IReadOnlyList<SearchHitResponse> Hits);

    /// <summary>Items whose name contains <paramref name="q"/>, in all archives or in <paramref name="archive"/>.</summary>
    private static async Task<Results<Ok<SearchResponse>, JsonHttpResult<ApiError>>> SearchAsync(
        Guid id, [FromQuery] string? q, [FromQuery] string? archive, IDispatcher dispatcher, HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            return TypedResults.Json(new ApiError("invalid_request", "q is required."), statusCode: StatusCodes.Status400BadRequest);
        }

        var search = await dispatcher.QueryAsync(new SearchArchiveContentsQuery(UserId(context.User), id, q.Trim(), archive), context.RequestAborted);
        if (search is null)
        {
            return NoContents();
        }

        return TypedResults.Ok(new SearchResponse(
            search.Indexed,
            search.Archives,
            search.More,
            [.. search.Hits.Select(h => new SearchHitResponse(
                h.Path, h.Type.ToString(), h.Size, h.ModifiedAt, [.. h.Archives.Select(a => new SearchArchiveResponse(a.BorgId, a.Name))]))]));
    }

    /// <summary>
    /// Items of an archive as an uncompressed tar stream with their full paths (none given: the whole
    /// archive), as <c>borg export-tar</c> writes it while it reads. The app writes them where they are
    /// restored to. A failure after the first bytes ends the connection, so a cut stream never looks whole.
    /// </summary>
    private static async Task GetTarAsync(
        Guid id,
        string borgId,
        [FromQuery(Name = "path")] string[]? paths,
        IDispatcher dispatcher,
        IBorgReader borg,
        HttpContext context,
        ILoggerFactory loggers)
    {
        var selected = (paths ?? []).Select(p => p.Trim('/')).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (selected.Any(p => p.Split('/').Any(segment => segment is "." or "..")))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, new ApiError("invalid_request", "A path must not contain \".\" or \"..\"."));
            return;
        }

        var source = await dispatcher.QueryAsync(new GetArchiveSourceQuery(UserId(context.User), id, borgId), context.RequestAborted);
        if (source is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, NoContentsError);
            return;
        }

        var response = context.Response;
        response.ContentType = "application/x-tar";
        response.Headers.CacheControl = "no-store";
        try
        {
            await borg.WriteTarAsync(source.Target, source.Secrets, source.ArchiveName, selected, 0, gzip: false, response.Body, context.RequestAborted);
        }
        catch (BorgReadException exception)
        {
            loggers.CreateLogger(typeof(ApiEndpoints)).LogWarning("Restore from archive {Archive} failed: {Message}", source.ArchiveName, exception.Message);
            if (response.HasStarted)
            {
                context.Abort();
                return;
            }

            response.Clear();
            await WriteErrorAsync(context, StatusCodes.Status502BadGateway, new ApiError("failed", exception.Message));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The app cancelled the restore.
        }
    }

    /// <param name="ArchiveId">borg's id of the mounted archive; <c>null</c> for the whole repository.</param>
    /// <param name="Share">The SMB share's name.</param>
    /// <param name="SmbPath">The share as Windows opens it (\\host\share).</param>
    /// <param name="SmbUrl">The share as macOS and Linux open it (smb://host/share).</param>
    /// <param name="ExpiresAt">It is unmounted then unless the app keeps it.</param>
    public sealed record MountResponse(
        Guid Id, string? ArchiveId, string? ArchiveName, string? Share, string? SmbPath, string? SmbUrl, string MountedBy, DateTimeOffset MountedAt,
        DateTimeOffset ExpiresAt);

    /// <param name="CanMount">The user may mount (sees the contents, the server has the passphrase).</param>
    /// <param name="MountAvailable">The server can mount (its share helper runs).</param>
    /// <param name="SmbAvailable">The server shares mounts over SMB.</param>
    /// <param name="HasSmbPassword">The user has an SMB password (else the share does not let them in).</param>
    /// <param name="SmbUser">The name to sign in to the shares with.</param>
    public sealed record MountsResponse(
        bool CanMount, bool MountAvailable, bool SmbAvailable, bool HasSmbPassword, string SmbUser, IReadOnlyList<MountResponse> Mounts);

    private static async Task<Results<Ok<MountsResponse>, JsonHttpResult<ApiError>>> GetMountsAsync(Guid id, IDispatcher dispatcher, HttpContext context) =>
        await dispatcher.QueryAsync(new GetMountsQuery(UserId(context.User), id), context.RequestAborted) is { } mounts
            ? TypedResults.Ok(MountsOf(mounts, context))
            : NotFound();

    /// <param name="ArchiveId">borg's id of the archive; <c>null</c> for the whole repository.</param>
    public sealed record MountRequest(string? ArchiveId);

    /// <summary>
    /// Mounts an archive (or the whole repository) on the server and shares it over SMB; if it is mounted
    /// already, it stays mounted for another idle time. Answers with the mount.
    /// </summary>
    private static async Task<Results<Ok<MountResponse>, JsonHttpResult<ApiError>>> MountAsync(
        Guid id, MountRequest request, IDispatcher dispatcher, HttpContext context)
    {
        var userId = UserId(context.User);
        var borgId = string.IsNullOrWhiteSpace(request.ArchiveId) ? null : request.ArchiveId.Trim();
        var before = await dispatcher.QueryAsync(new GetMountsQuery(userId, id), context.RequestAborted);
        if (before is null || !before.CanMount)
        {
            return NoContents();
        }

        if (Find(before, borgId) is { } existing)
        {
            await dispatcher.SendAsync(new KeepMountCommand(userId, id, existing.Id), context.RequestAborted);
        }
        else
        {
            var mounted = await dispatcher.SendAsync(new MountArchiveCommand(userId, id, borgId, Share: true), context.RequestAborted);
            if (!mounted.Succeeded)
            {
                return TypedResults.Json(new ApiError("rejected", string.Join(" ", mounted.Errors)), statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        }

        var after = await dispatcher.QueryAsync(new GetMountsQuery(userId, id), context.RequestAborted);
        return after is not null && Find(after, borgId) is { } mount
            ? TypedResults.Ok(MountOf(mount, context))
            : TypedResults.Json(new ApiError("failed", "The mount went away."), statusCode: StatusCodes.Status409Conflict);
    }

    private static MountItem? Find(RepositoryMounts mounts, string? borgId) =>
        mounts.Mounts.FirstOrDefault(m => string.Equals(m.BorgId, borgId, StringComparison.OrdinalIgnoreCase));

    /// <summary>The app still uses the mount: it stays for another idle time.</summary>
    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> KeepMountAsync(
        Guid id, Guid mountId, IDispatcher dispatcher, HttpContext context)
    {
        var result = await dispatcher.SendAsync(new KeepMountCommand(UserId(context.User), id, mountId), context.RequestAborted);
        return result.Succeeded ? TypedResults.NoContent() : NotFound(string.Join(" ", result.Errors));
    }

    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> UnmountAsync(
        Guid id, Guid mountId, IDispatcher dispatcher, HttpContext context)
    {
        var result = await dispatcher.SendAsync(new UnmountArchiveCommand(UserId(context.User), id, mountId), context.RequestAborted);
        return result.Succeeded ? TypedResults.NoContent() : NotFound(string.Join(" ", result.Errors));
    }

    /// <param name="Available">The server shares mounts over SMB.</param>
    /// <param name="User">The name to sign in to the shares with.</param>
    public sealed record SmbResponse(bool Available, bool HasPassword, string User, string Host, DateTimeOffset? PasswordSetAt);

    private static async Task<Ok<SmbResponse>> GetSmbAsync(IDispatcher dispatcher, HttpContext context)
    {
        var access = await dispatcher.QueryAsync(new GetSmbAccessQuery(UserId(context.User)), context.RequestAborted);
        return TypedResults.Ok(new SmbResponse(access.Available, access.HasPassword, access.LoginName, context.Request.Host.Host, access.SetAt));
    }

    public sealed record SmbPasswordRequest(string Password);

    /// <summary>The user's SMB password, set from the app (as on their account page): the app keeps it to open the shares.</summary>
    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> SetSmbPasswordAsync(
        SmbPasswordRequest request, IDispatcher dispatcher, HttpContext context)
    {
        var result = await dispatcher.SendAsync(new SetSmbPasswordCommand(UserId(context.User), request.Password ?? string.Empty), context.RequestAborted);
        return result.Succeeded
            ? TypedResults.NoContent()
            : TypedResults.Json(new ApiError("rejected", string.Join(" ", result.Errors)), statusCode: StatusCodes.Status422UnprocessableEntity);
    }

    private static MountsResponse MountsOf(RepositoryMounts mounts, HttpContext context) => new(
        mounts.CanMount,
        mounts.MountAvailable,
        mounts.SmbAvailable,
        mounts.HasSmbPassword,
        context.User.Identity?.Name ?? string.Empty,
        [.. mounts.Mounts.Select(m => MountOf(m, context))]);

    private static MountResponse MountOf(MountItem mount, HttpContext context)
    {
        var host = context.Request.Host.Host;
        return new MountResponse(
            mount.Id,
            mount.BorgId,
            mount.ArchiveName,
            mount.ShareName,
            mount.ShareName is { } share ? string.Create(CultureInfo.InvariantCulture, $@"\\{host}\{share}") : null,
            mount.ShareName is { } name ? $"smb://{host}/{Uri.EscapeDataString(name)}" : null,
            mount.MountedBy,
            mount.MountedAt,
            mount.ExpiresAt);
    }

    private static readonly ApiError NoContentsError =
        new("not_found", "The archive does not exist, the server cannot read the repository, or this account may not look inside it.");

    private static JsonHttpResult<ApiError> NoContents() => TypedResults.Json(NoContentsError, statusCode: StatusCodes.Status404NotFound);

    private static JsonHttpResult<ApiError> NotFound(string message) =>
        TypedResults.Json(new ApiError("not_found", message.Length > 0 ? message : NoContentsError.Message), statusCode: StatusCodes.Status404NotFound);

    private static Task WriteErrorAsync(HttpContext context, int statusCode, ApiError error)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(error, context.RequestAborted);
    }
}
