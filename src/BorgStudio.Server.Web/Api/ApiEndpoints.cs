using System.Security.Claims;

using BorgStudio.Server.Application.Abstractions;
using BorgStudio.Server.Application.Abstractions.Access;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Access;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Monitoring;
using BorgStudio.Server.Application.Settings;
using BorgStudio.Server.Application.Statistics;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Domain;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Statistics;
using BorgStudio.Server.Domain.Storage;
using BorgStudio.Server.Web.Authentication;

using Microsoft.AspNetCore.Http.HttpResults;

namespace BorgStudio.Server.Web.Api;

/// <summary>
/// The interface the BorgStudio app uses (JSON over HTTPS, version 1): pairing, the repositories it
/// can back up to, registering its SSH key, statistics, the server's maintenance of repositories it
/// reads, and restoring through the server (archives, contents, files, SMB mounts). Deleting repositories,
/// sharing and quotas stay in the web interface; what a token may prune
/// is what its user's app could prune with borg anyway (full access, not append-only).
/// </summary>
internal static partial class ApiEndpoints
{
    public const string Prefix = "/api/v1";

    /// <summary>How often an app should ask whether the user confirmed the pairing.</summary>
    private const int PairingPollSeconds = 3;

    public static IEndpointRouteBuilder MapApiEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup(Prefix);

        var pairing = api.MapGroup("/pairing").AllowAnonymous();
        pairing.MapPost("/", StartPairingAsync);
        pairing.MapPost("/complete", CompletePairingAsync);

        var secured = api.MapGroup(string.Empty).RequireAuthorization(Policies.Api);
        secured.MapGet("/server", GetServerAsync);
        secured.MapGet("/datastores", GetDatastoresAsync);
        secured.MapGet("/repositories", GetRepositoriesAsync);
        secured.MapPost("/repositories", CreateRepositoryAsync);
        secured.MapGet("/repositories/{id:guid}", GetRepositoryAsync);
        secured.MapPut("/repositories/{id:guid}/ssh-key", SetSshKeyAsync);
        secured.MapPost("/repositories/{id:guid}/reports", AddReportAsync);
        secured.MapPut("/repositories/{id:guid}/jobs", ReportJobsAsync);
        secured.MapPut("/repositories/{id:guid}/key", StoreKeyAsync);
        secured.MapDelete("/repositories/{id:guid}/key", RemoveKeyAsync);
        secured.MapGet("/repositories/{id:guid}/maintenance", GetMaintenanceAsync);
        secured.MapPut("/repositories/{id:guid}/maintenance/rules", SetPruneRuleAsync);
        secured.MapDelete("/repositories/{id:guid}/maintenance/rules", RemovePruneRuleAsync);
        secured.MapPut("/repositories/{id:guid}/maintenance/checks", SetCheckScheduleAsync);
        secured.MapPost("/repositories/{id:guid}/maintenance/runs", StartMaintenanceAsync);
        secured.MapDelete("/device", UnpairAsync);
        MapArchiveEndpoints(secured);

        // Unknown paths below /api answer in JSON too, not with the HTML page for "not found".
        api.MapFallback(() => TypedResults.Json(new ApiError("not_found", "There is no such interface."), statusCode: StatusCodes.Status404NotFound))
            .AllowAnonymous();
        return endpoints;
    }

    public sealed record StartPairingRequest(string DeviceName, string? Platform, string? AppVersion);

    /// <param name="VerificationUrl">The page the user opens (with the code filled in).</param>
    public sealed record StartPairingResponse(
        string PairingCode, string UserCode, string VerificationUrl, string VerificationUrlComplete, DateTimeOffset ExpiresAt, int Interval);

    private static async Task<Results<Ok<StartPairingResponse>, JsonHttpResult<ApiError>>> StartPairingAsync(
        StartPairingRequest request, IDispatcher dispatcher, HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(request.DeviceName) || request.DeviceName.Length > 100)
        {
            return TypedResults.Json(new ApiError("invalid_request", "deviceName is required (at most 100 characters)."), statusCode: 400);
        }

        var started = await dispatcher.SendAsync(new StartPairingCommand(request.DeviceName, Cut(request.Platform, 100), Cut(request.AppVersion, 50)));
        var baseUrl = await BaseUrlAsync(dispatcher, context);
        return TypedResults.Ok(new StartPairingResponse(
            started.PairingCode,
            started.UserCode,
            $"{baseUrl}pair",
            $"{baseUrl}pair?code={Uri.EscapeDataString(started.UserCode)}",
            started.ExpiresAt,
            PairingPollSeconds));
    }

    public sealed record CompletePairingRequest(string PairingCode);

    /// <param name="State">"pending", "approved", "denied" or "expired".</param>
    public sealed record CompletePairingResponse(string State, string? Token = null, Guid? DeviceId = null, string? UserName = null);

    private static async Task<JsonHttpResult<CompletePairingResponse>> CompletePairingAsync(CompletePairingRequest request, IDispatcher dispatcher)
    {
        if (string.IsNullOrWhiteSpace(request.PairingCode))
        {
            return TypedResults.Json(new CompletePairingResponse("expired"), statusCode: StatusCodes.Status410Gone);
        }

        var outcome = await dispatcher.SendAsync(new CompletePairingCommand(request.PairingCode));
        return outcome.State switch
        {
            PairingState.Approved => TypedResults.Json(new CompletePairingResponse("approved", outcome.Token, outcome.DeviceId, outcome.UserName)),
            PairingState.Pending => TypedResults.Json(new CompletePairingResponse("pending"), statusCode: StatusCodes.Status202Accepted),
            PairingState.Denied => TypedResults.Json(new CompletePairingResponse("denied"), statusCode: StatusCodes.Status403Forbidden),
            _ => TypedResults.Json(new CompletePairingResponse("expired"), statusCode: StatusCodes.Status410Gone),
        };
    }

    public sealed record SshInfo(string Host, int Port, string User, string State, string? Message, IReadOnlyList<SshHostKey> HostKeys);

    public sealed record ServerResponse(string Name, string Version, string UserName, Guid DeviceId, SshInfo Ssh);

    private static async Task<Ok<ServerResponse>> GetServerAsync(IDispatcher dispatcher, IServerEnvironment environment, HttpContext context)
    {
        var settings = await dispatcher.QueryAsync(new GetServerSettingsQuery());
        var endpoint = await dispatcher.QueryAsync(new GetSshEndpointQuery(context.Request.Host.Host));
        return TypedResults.Ok(new ServerResponse(
            settings.ServerName,
            ProductVersion.Parse(environment.InformationalVersion).Version,
            context.User.Identity?.Name ?? string.Empty,
            DeviceId(context.User),
            Ssh(endpoint)));
    }

    public sealed record DatastoreResponse(Guid Id, string Name, long? FreeBytes);

    public sealed record DatastoresResponse(bool MayCreate, long UsedBytes, long? QuotaBytes, IReadOnlyList<DatastoreResponse> Datastores);

    private static async Task<Ok<DatastoresResponse>> GetDatastoresAsync(IDispatcher dispatcher, HttpContext context)
    {
        var view = await dispatcher.QueryAsync(new GetRepositoriesQuery(UserId(context.User)));
        return TypedResults.Ok(new DatastoresResponse(
            view.Allowance.MayCreate,
            view.Allowance.UsedBytes,
            view.Allowance.QuotaBytes,
            [.. view.Datastores.Select(d => new DatastoreResponse(d.Id, d.Name, d.FreeBytes))]));
    }

    private static async Task<Ok<IReadOnlyList<RepositoryResponse>>> GetRepositoriesAsync(IDispatcher dispatcher, HttpContext context)
    {
        var stats = await dispatcher.QueryAsync(new GetRepositoryStatsQuery(UserId(context.User), context.Request.Host.Host));
        return TypedResults.Ok<IReadOnlyList<RepositoryResponse>>([.. stats.Select(RepositoryResponse.From)]);
    }

    private static async Task<Results<Ok<RepositoryResponse>, JsonHttpResult<ApiError>>> GetRepositoryAsync(
        Guid id, IDispatcher dispatcher, HttpContext context)
    {
        var stats = await dispatcher.QueryAsync(new GetRepositoryStatsQuery(UserId(context.User), context.Request.Host.Host, id));
        return stats.Count == 1
            ? TypedResults.Ok(RepositoryResponse.From(stats[0]))
            : TypedResults.Json(new ApiError("not_found", "The repository does not exist or this account has no access to it."), statusCode: 404);
    }

    public sealed record CreateRepositoryRequest(string Name, Guid? DatastoreId, long? QuotaBytes);

    private static async Task<Results<Created<RepositoryResponse>, JsonHttpResult<ApiError>>> CreateRepositoryAsync(
        CreateRepositoryRequest request, IDispatcher dispatcher, HttpContext context)
    {
        var userId = UserId(context.User);
        var created = await dispatcher.SendAsync(new CreateRepositoryCommand(userId, request.Name ?? string.Empty, request.DatastoreId, request.QuotaBytes));
        if (!created.Succeeded)
        {
            return TypedResults.Json(new ApiError("rejected", string.Join(" ", created.Errors)), statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var stats = await dispatcher.QueryAsync(new GetRepositoryStatsQuery(userId, context.Request.Host.Host, created.Value));
        return TypedResults.Created($"{Prefix}/repositories/{created.Value}", RepositoryResponse.From(stats[0]));
    }

    public sealed record SetSshKeyRequest(string PublicKey);

    /// <param name="Url">The borg repository address to use with this key.</param>
    public sealed record SetSshKeyResponse(string Url, SshInfo Ssh);

    private static async Task<Results<Ok<SetSshKeyResponse>, JsonHttpResult<ApiError>>> SetSshKeyAsync(
        Guid id, SetSshKeyRequest request, IDispatcher dispatcher, HttpContext context)
    {
        var result = await dispatcher.SendAsync(new SetDeviceKeyCommand(
            UserId(context.User), DeviceId(context.User), id, request.PublicKey ?? string.Empty, context.Request.Host.Host));
        return result.Succeeded
            ? TypedResults.Ok(new SetSshKeyResponse(result.Value!.Url, Ssh(result.Value.Endpoint)))
            : TypedResults.Json(new ApiError("rejected", string.Join(" ", result.Errors)), statusCode: StatusCodes.Status422UnprocessableEntity);
    }

    /// <summary>
    /// A run the app did (backup, check, prune, compact) and what borg said about it. The server
    /// cannot read the repository, so this is where archives, savings and results come from.
    /// </summary>
    /// <param name="Kind">"backup", "check", "prune" or "compact"; "archives" for a list of the archives alone (no run).</param>
    /// <param name="Outcome">"succeeded", "warnings", "failed", "cancelled" or "skipped" (not needed for "archives").</param>
    /// <param name="ArchiveList">All archives of the repository as the app listed them just now; <c>null</c> if it did not list them.</param>
    public sealed record ReportRequest(
        string Kind,
        string? Outcome,
        DateTimeOffset StartedAt,
        double DurationSeconds,
        string? ArchiveName,
        long? OriginalSize,
        long? CompressedSize,
        long? DeduplicatedSize,
        long? Files,
        int? Archives,
        long? TotalSize,
        long? TotalCompressedSize,
        long? UniqueCompressedSize,
        string? Message,
        IReadOnlyList<ReportedArchiveRequest>? ArchiveList = null,
        JobRequest? Job = null);

    /// <summary>A backup job of the app: the server watches its schedule and tells when it stops backing up.</summary>
    /// <param name="Id">The app's id of the job.</param>
    /// <param name="NextRunAt">Its next scheduled time; <c>null</c>: started by hand only.</param>
    /// <param name="OverdueDays">Tell when it has not backed up for this many days; 0: never.</param>
    public sealed record JobRequest(string Id, string Name, DateTimeOffset? NextRunAt, int OverdueDays = 0)
    {
        public JobFacts Facts => new(Id, Name, NextRunAt, OverdueDays);
    }

    /// <param name="Jobs">All jobs of this computer that back up into the repository (others it reported before are forgotten).</param>
    public sealed record JobsRequest(IReadOnlyList<JobRequest> Jobs);

    /// <summary>One archive as <c>borg list</c> (and, where the app loaded them, <c>borg info</c>) gave it.</summary>
    /// <param name="Id">borg's archive id (64 hexadecimal characters).</param>
    public sealed record ReportedArchiveRequest(
        string Id,
        string Name,
        DateTimeOffset Start,
        string? Hostname = null,
        string? Username = null,
        string? Comment = null,
        double? DurationSeconds = null,
        long? OriginalSize = null,
        long? CompressedSize = null,
        long? Files = null);

    /// <summary>What "kind" says when the app only reports its archive list.</summary>
    public const string ArchiveListKind = "archives";

    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> AddReportAsync(
        Guid id, ReportRequest request, IDispatcher dispatcher, HttpContext context)
    {
        var listOnly = string.Equals(request.Kind, ArchiveListKind, StringComparison.OrdinalIgnoreCase);
        AppReportKind kind = default;
        AppReportOutcome outcome = default;
        if (!listOnly
            && (!Enum.TryParse(request.Kind, ignoreCase: true, out kind) || !Enum.IsDefined(kind)
                || !Enum.TryParse(request.Outcome, ignoreCase: true, out outcome) || !Enum.IsDefined(outcome)))
        {
            return TypedResults.Json(new ApiError("invalid_request", "kind or outcome is unknown."), statusCode: StatusCodes.Status400BadRequest);
        }

        if (request.Job is { } job && !job.Facts.IsValid)
        {
            return TypedResults.Json(new ApiError("invalid_request", JobRules), statusCode: StatusCodes.Status400BadRequest);
        }

        if (listOnly && request.ArchiveList is null)
        {
            return TypedResults.Json(new ApiError("invalid_request", "archiveList is missing."), statusCode: StatusCodes.Status400BadRequest);
        }

        if (request.ArchiveList is { } list
            && (list.Count > ReportArchiveListLimit || list.Any(a => a is null || !ReportedArchive.IsBorgId(a.Id) || string.IsNullOrWhiteSpace(a.Name))))
        {
            return TypedResults.Json(new ApiError("invalid_request", "archiveList has an archive without a valid id or name, or too many archives."),
                statusCode: StatusCodes.Status400BadRequest);
        }

        var by = context.User.FindFirstValue(ClaimTypes.Name) is { } user ? DeviceName(context.User) ?? user : null;

        // The list first: a backup's figures then belong to an archive the list knows.
        if (request.ArchiveList is { } archives)
        {
            var listed = await dispatcher.SendAsync(new ReportArchiveListCommand(
                UserId(context.User),
                by,
                id,
                [.. archives.Select(a => new ArchiveFacts(a.Id, a.Name, a.Start)
                {
                    Hostname = a.Hostname,
                    Username = a.Username,
                    Comment = a.Comment,
                    DurationSeconds = a.DurationSeconds,
                    OriginalBytes = a.OriginalSize,
                    CompressedBytes = a.CompressedSize,
                    Files = a.Files,
                })]));
            if (!listed.Succeeded)
            {
                return TypedResults.Json(new ApiError("not_found", string.Join(" ", listed.Errors)), statusCode: StatusCodes.Status404NotFound);
            }
        }

        if (listOnly)
        {
            return TypedResults.NoContent();
        }

        var result = await dispatcher.SendAsync(new AddAppReportCommand(
            UserId(context.User),
            by,
            id,
            kind,
            outcome,
            request.StartedAt,
            request.DurationSeconds,
            request.ArchiveName,
            request.OriginalSize,
            request.CompressedSize,
            request.DeduplicatedSize,
            request.Files,
            request.Archives ?? request.ArchiveList?.Count,
            request.TotalSize,
            request.TotalCompressedSize,
            request.UniqueCompressedSize,
            request.Message,
            DeviceIdOrNull(context.User),
            request.Job?.Facts));
        return result.Succeeded
            ? TypedResults.NoContent()
            : TypedResults.Json(new ApiError("not_found", string.Join(" ", result.Errors)), statusCode: StatusCodes.Status404NotFound);
    }

    private const string JobRules = "A job needs an id (at most 100 characters) and a name; overdueDays is 0 to 365.";

    /// <summary>The app's backup jobs for the repository, from this computer: the server watches their schedules.</summary>
    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> ReportJobsAsync(
        Guid id, JobsRequest request, IDispatcher dispatcher, HttpContext context)
    {
        if (request.Jobs is null || request.Jobs.Count > JobReportLimit || request.Jobs.Any(j => j is null || !j.Facts.IsValid))
        {
            return TypedResults.Json(new ApiError("invalid_request", $"{JobRules} At most {JobReportLimit} jobs."), statusCode: StatusCodes.Status400BadRequest);
        }

        var by = DeviceName(context.User) ?? context.User.FindFirstValue(ClaimTypes.Name) ?? string.Empty;
        var result = await dispatcher.SendAsync(new ReportJobsCommand(
            UserId(context.User), DeviceIdOrNull(context.User), by, id, [.. request.Jobs.Select(j => j.Facts)]));
        return result.Succeeded
            ? TypedResults.NoContent()
            : TypedResults.Json(new ApiError("not_found", string.Join(" ", result.Errors)), statusCode: StatusCodes.Status404NotFound);
    }

    /// <summary>The most jobs one computer may report for a repository.</summary>
    public const int JobReportLimit = 100;

    /// <summary>The most archives one report may list.</summary>
    public const int ReportArchiveListLimit = 100_000;

    /// <param name="Passphrase">The repository's passphrase; empty for an unencrypted repository.</param>
    /// <param name="KeyFile">For a keyfile repository: the key as <c>borg key export</c> writes it.</param>
    public sealed record StoreKeyRequest(string? Passphrase, string? KeyFile);

    /// <summary>
    /// The owner (or an administrator) lets the server read the repository: the server checks the
    /// passphrase by reading the archives, then keeps it encrypted.
    /// </summary>
    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> StoreKeyAsync(
        Guid id, StoreKeyRequest request, IDispatcher dispatcher, HttpContext context)
    {
        var result = await dispatcher.SendAsync(new StoreRepositoryKeyCommand(UserId(context.User), id, request.Passphrase, request.KeyFile));
        return result.Succeeded
            ? TypedResults.NoContent()
            : TypedResults.Json(new ApiError("rejected", string.Join(" ", result.Errors)), statusCode: StatusCodes.Status422UnprocessableEntity);
    }

    /// <summary>The owner (or an administrator) takes the server's access back: the stored passphrase goes.</summary>
    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> RemoveKeyAsync(Guid id, IDispatcher dispatcher, HttpContext context)
    {
        var result = await dispatcher.SendAsync(new RemoveRepositoryKeyCommand(UserId(context.User), id));
        return result.Succeeded
            ? TypedResults.NoContent()
            : TypedResults.Json(new ApiError("rejected", string.Join(" ", result.Errors)), statusCode: StatusCodes.Status422UnprocessableEntity);
    }

    /// <summary>The app ends its pairing (or a token revokes itself): its token and SSH keys go.</summary>
    private static async Task<NoContent> UnpairAsync(IDispatcher dispatcher, HttpContext context)
    {
        await dispatcher.SendAsync(new RevokeDeviceCommand(UserId(context.User), DeviceId(context.User)));
        return TypedResults.NoContent();
    }

    /// <param name="Access">"full" or "appendOnly".</param>
    public sealed record RepositoryResponse(
        Guid Id,
        string Owner,
        string Name,
        string FullName,
        string Access,
        bool IsOwner,
        string Url,
        long UsedBytes,
        long? QuotaBytes,
        DateTimeOffset? UsageMeasuredAt,
        string Datastore,
        long? DatastoreFreeBytes,
        OwnerQuotaResponse? OwnerQuota,
        LastAccessResponse? LastAccess,
        IReadOnlyList<ParticipantResponse> Participants,
        bool IsMoving,
        bool ParticipantsHidden,
        bool ServerReads,
        bool CanManageServerReading,
        ServerCheckResponse? LastServerCheck,
        MaintenanceRunningResponse? MaintenanceRunning)
    {
        public static RepositoryResponse From(RepositoryStats stats) => new(
            stats.Id,
            stats.OwnerName,
            stats.Name,
            stats.FullName,
            AccessName(stats.Access),
            stats.IsOwner,
            stats.Url,
            stats.UsedBytes,
            stats.QuotaBytes,
            stats.UsageMeasuredAt,
            stats.DatastoreName,
            stats.DatastoreFreeBytes,
            stats.OwnerQuota is { } q ? new OwnerQuotaResponse(q.UsedBytes, q.QuotaBytes!.Value) : null,
            stats.LastAccess is { } a ? new LastAccessResponse(a.At, a.UserName, a.By) : null,
            [.. stats.Participants.Select(p => new ParticipantResponse(p.UserName, AccessName(p.Access), p.IsOwner))],
            stats.IsMoving,
            stats.ParticipantsHidden,
            stats.ServerReads,
            stats.CanManageServerReading,
            stats.LastServerCheck is { } check ? new ServerCheckResponse(check.At, check.Outcome, check.VerifiedData, check.Message) : null,
            stats.MaintenanceRunning is { } running ? new MaintenanceRunningResponse(running.Kind, running.StartedAt, running.Progress) : null);
    }

    /// <summary>The server's last check of the repository.</summary>
    /// <param name="Outcome">"succeeded", "warnings" or "failed".</param>
    /// <param name="VerifiedData">It read every chunk (<c>--verify-data</c>).</param>
    public sealed record ServerCheckResponse(DateTimeOffset At, string Outcome, bool VerifiedData, string? Message);

    /// <summary>Maintenance running on the server now: backups wait until it is done.</summary>
    /// <param name="Kind">"check", "verifyData", "prune", "delete" or "compact".</param>
    public sealed record MaintenanceRunningResponse(string Kind, DateTimeOffset StartedAt, double? Progress);

    public sealed record OwnerQuotaResponse(long UsedBytes, long QuotaBytes);

    public sealed record LastAccessResponse(DateTimeOffset At, string UserName, string By);

    public sealed record ParticipantResponse(string UserName, string Access, bool IsOwner);

    private static string AccessName(RepositoryAccess access) => access == RepositoryAccess.AppendOnly ? "appendOnly" : "full";

    private static SshInfo Ssh(SshEndpoint endpoint) => new(
        endpoint.Host,
        endpoint.Port,
        endpoint.UserName,
        endpoint.State.ToString().ToLowerInvariant(),
        endpoint.Message,
        endpoint.HostKeys);

    private static string UserId(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    private static string? DeviceName(ClaimsPrincipal user) => user.FindFirstValue(ApiTokenAuthenticationHandler.DeviceNameClaim);

    private static Guid? DeviceIdOrNull(ClaimsPrincipal user) => DeviceId(user) is var id && id != Guid.Empty ? id : null;

    private static Guid DeviceId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(ApiTokenAuthenticationHandler.DeviceClaim), out var id) ? id : Guid.Empty;

    private static async Task<string> BaseUrlAsync(IDispatcher dispatcher, HttpContext context) =>
        (await dispatcher.QueryAsync(new GetServerSettingsQuery())).PublicUrl
        ?? $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}/";

    private static string? Cut(string? value, int max) => value is null ? null : value.Length > max ? value[..max] : value;
}
