using BorgStudio.Server.Application.Access;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Maintenance;
using BorgStudio.Server.Domain.Maintenance;

using Microsoft.AspNetCore.Http.HttpResults;

namespace BorgStudio.Server.Web.Api;

/// <summary>
/// The server's maintenance of a repository, for the app: when the server reads a repository (it has the
/// passphrase) it cleans up and checks it instead of the apps. Apps send the rules of their backup jobs,
/// the check interval they used, and start checks here.
/// </summary>
internal static partial class ApiEndpoints
{
    /// <param name="ServerMaintains">The server has the passphrase: it prunes, checks and compacts, the apps do not.</param>
    /// <param name="CanRun">The user may start checks and set rules for their own jobs (owners, administrators, full shares).</param>
    /// <param name="CanConfigure">The user may change every rule and the check schedule (owners, administrators).</param>
    /// <param name="CheckEveryDays">The server checks this often by itself; <c>null</c>: not by itself.</param>
    /// <param name="WindowStartHour">Scheduled work starts only from this hour (server time) to <paramref name="WindowEndHour"/>.</param>
    public sealed record MaintenanceResponse(
        bool ServerMaintains,
        bool CanRun,
        bool CanConfigure,
        int? CheckEveryDays,
        int? VerifyDataEveryDays,
        int? WindowStartHour,
        int? WindowEndHour,
        IReadOnlyList<PruneRuleResponse> Rules,
        ServerCheckResponse? LastCheck,
        MaintenanceRunningResponse? Running);

    /// <param name="Prefix">The archives the rule is about: names starting with it (empty: all).</param>
    /// <param name="CreatedBy">Who set it up (user name); <c>null</c> when unknown.</param>
    /// <param name="CanEdit">The user may change or remove it.</param>
    public sealed record PruneRuleResponse(
        string Prefix,
        int Last,
        int Daily,
        int Weekly,
        int Monthly,
        int Yearly,
        int WithinDays,
        string? CreatedBy,
        bool CanEdit,
        int Hourly);

    /// <summary>The rule for the archives starting with <paramref name="Prefix"/> (an app's backup job: "job-computer-").</summary>
    public sealed record PruneRuleRequest(string Prefix, int Last, int Daily, int Weekly, int Monthly, int Yearly, int WithinDays, int Hourly = 0);

    public sealed record CheckScheduleRequest(int? CheckEveryDays, int? VerifyDataEveryDays);

    /// <param name="Kind">"check", "verifyData", "prune" or "compact".</param>
    public sealed record StartMaintenanceRequest(string Kind);

    private static async Task<Results<Ok<MaintenanceResponse>, JsonHttpResult<ApiError>>> GetMaintenanceAsync(
        Guid id, IDispatcher dispatcher, HttpContext context)
    {
        var maintenance = await dispatcher.QueryAsync(new GetMaintenanceQuery(UserId(context.User), id));
        if (maintenance is null)
        {
            return NotFound();
        }

        var running = maintenance.Active is { StartedAt: { } started } active
            ? new MaintenanceRunningResponse(MaintenanceNames.KindName(active.Kind), started, active.Progress)
            : null;
        var lastCheck = maintenance.LastCheck is { Outcome: { } outcome, EndedAt: { } ended } check
            ? new ServerCheckResponse(ended, MaintenanceNames.OutcomeName(outcome), check.Kind == MaintenanceKind.VerifyData, check.Message)
            : null;
        return TypedResults.Ok(new MaintenanceResponse(
            maintenance.ServerReads,
            maintenance.CanRun,
            maintenance.CanConfigure,
            maintenance.CheckEveryDays,
            maintenance.VerifyDataEveryDays,
            maintenance.WindowStartHour,
            maintenance.WindowEndHour,
            [.. maintenance.Rules.Select(item => new PruneRuleResponse(
                item.Rule.Prefix,
                item.Rule.Last,
                item.Rule.Daily,
                item.Rule.Weekly,
                item.Rule.Monthly,
                item.Rule.Yearly,
                item.Rule.WithinDays,
                item.CreatedBy,
                item.CanEdit,
                item.Rule.Hourly))],
            lastCheck,
            running));
    }

    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> SetPruneRuleAsync(
        Guid id, PruneRuleRequest request, IDispatcher dispatcher, HttpContext context)
    {
        var rule = new PruneRule(request.Prefix ?? string.Empty, request.Last, request.Daily, request.Weekly, request.Monthly, request.Yearly, request.WithinDays,
            Hourly: request.Hourly);
        return Answer(await dispatcher.SendAsync(new SetPruneRuleCommand(UserId(context.User), id, rule)));
    }

    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> RemovePruneRuleAsync(
        Guid id, string? prefix, IDispatcher dispatcher, HttpContext context) =>
        Answer(await dispatcher.SendAsync(new RemovePruneRuleCommand(UserId(context.User), id, prefix ?? string.Empty)));

    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> SetCheckScheduleAsync(
        Guid id, CheckScheduleRequest request, IDispatcher dispatcher, HttpContext context) =>
        Answer(await dispatcher.SendAsync(new SetCheckScheduleCommand(UserId(context.User), id, request.CheckEveryDays, request.VerifyDataEveryDays)));

    /// <summary>Queues a check (or prune, compact); it starts when no client uses the repository. Its progress shows in the maintenance.</summary>
    private static async Task<Results<NoContent, JsonHttpResult<ApiError>>> StartMaintenanceAsync(
        Guid id, StartMaintenanceRequest request, IDispatcher dispatcher, HttpContext context)
    {
        MaintenanceKind? kind = request.Kind switch
        {
            "check" => MaintenanceKind.Check,
            "verifyData" => MaintenanceKind.VerifyData,
            "prune" => MaintenanceKind.Prune,
            "compact" => MaintenanceKind.Compact,
            _ => null,
        };
        if (kind is null)
        {
            return TypedResults.Json(new ApiError("invalid", "Unknown kind (known: check, verifyData, prune, compact)."), statusCode: StatusCodes.Status400BadRequest);
        }

        return Answer(await dispatcher.SendAsync(new StartMaintenanceCommand(UserId(context.User), id, kind.Value)));
    }

    private static Results<NoContent, JsonHttpResult<ApiError>> Answer(Application.Abstractions.Accounts.AccountResult result) =>
        result.Succeeded
            ? TypedResults.NoContent()
            : TypedResults.Json(new ApiError("rejected", string.Join(" ", result.Errors)), statusCode: StatusCodes.Status422UnprocessableEntity);

    private static JsonHttpResult<ApiError> NotFound() =>
        TypedResults.Json(new ApiError("not_found", "The repository does not exist or this account has no access to it."), statusCode: StatusCodes.Status404NotFound);
}
