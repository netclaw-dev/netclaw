// -----------------------------------------------------------------------
// <copyright file="ReminderEndpointRouteBuilderExtensions.cs" company="Petabridge, LLC">
//      Copyright (C) 2026 - 2026 Petabridge, LLC <https://petabridge.com>
// </copyright>
// -----------------------------------------------------------------------
using Akka.Actor;
using Akka.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Netclaw.Actors.Channels;
using Netclaw.Actors.Hosting;
using Netclaw.Actors.Reminders;
using Netclaw.Configuration;
using Netclaw.Daemon.Security;
using Netclaw.Tools;
using static Netclaw.Actors.Reminders.ReminderProtocol;

namespace Netclaw.Daemon.Reminders;

public static class ReminderEndpointRouteBuilderExtensions
{
    public static IEndpointRouteBuilder MapReminderEndpoints(this IEndpointRouteBuilder app)
    {
        var reminders = app.MapGroup("/api/reminders")
            .WithTags("Reminders")
            .RequireAuthorization();

        reminders.MapGet("", async ValueTask<Results<Ok<IEnumerable<ReminderSummaryDto>>, ProblemHttpResult>> (
            IRequiredActor<ReminderManagerActorKey> actor,
            ClaimsPrincipalMapper mapper,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var authorization = ResolveReminderAuthorizationContext(mapper, httpContext);
            if (authorization is null)
                return TypedResults.Problem(
                    detail: "Listing reminders requires Operator authority.",
                    statusCode: StatusCodes.Status403Forbidden);

            var manager = await actor.GetAsync(ct);
            var response = await manager.Ask<ReminderListResponse>(
                new ListRemindersCommand(Authorization: authorization), TimeSpan.FromSeconds(10), ct);
            var projected = response.Reminders.Select(r => new ReminderSummaryDto(
                Id: r.Id.Value,
                Title: r.Title,
                Enabled: r.Enabled,
                Schedule: ListRemindersTool.DescribeSchedule(r.Schedule),
                NextFire: SetReminderTool.FormatTimestamp(r.NextFire),
                ExpiresAt: r.ExpiresAt is null
                    ? null
                    : SetReminderTool.FormatTimestamp(r.ExpiresAt),
                Audience: r.Audience?.ToWireValue(),
                ConsecutiveFailures: r.ConsecutiveFailures,
                TerminalOutcome: r.TerminalOutcome?.ToString()));
            return TypedResults.Ok(projected);
        })
        .WithName("ListReminders")
        .WithSummary("List all reminders.");

        reminders.MapPost("", async ValueTask<Results<Ok<ReminderMessageResponse>, BadRequest<ReminderErrorResponse>, ProblemHttpResult>> (
            CreateReminderRequest request,
            IRequiredActor<ReminderManagerActorKey> actor,
            IServiceProvider serviceProvider,
            ClaimsPrincipalMapper mapper,
            HttpContext httpContext,
            TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            var manager = await actor.GetAsync(ct);
            var authorization = ResolveReminderAuthorizationContext(mapper, httpContext);

            // Creating a reminder requires Operator authority — ResolveReminderAuthorizationContext
            // returns null for a non-Operator caller. Reject here: the tool-execution context's
            // audience is now required and non-nullable, so a null authorization would otherwise
            // be silently defaulted, smuggling the request past the actor's authority check.
            if (authorization?.SourceAudience is not { } reminderSourceAudience)
                return TypedResults.Problem(
                    detail: "Creating a reminder requires Operator authority.",
                    statusCode: StatusCodes.Status403Forbidden);

            var effectiveId = !string.IsNullOrWhiteSpace(request.Id)
                ? request.Id
                : ReminderIdGenerator.Generate(request.Name).Value;

            var deliveryKind = request.Delivery?.Kind ?? request.DeliveryKind;
            var deliveryTransport = request.Delivery?.Transport ?? request.DeliveryTransport;
            var deliveryAddress = request.Delivery?.Address ?? request.DeliveryAddress;

            var reminderResolvers = serviceProvider.GetServices<IReminderTargetResolver>();
            var restSchedulingConfig = serviceProvider.GetRequiredService<SchedulingConfig>();
            var tool = new SetReminderTool(manager, timeProvider, restSchedulingConfig, reminderResolvers);
            var toolContext = new ToolExecutionContext(new ToolRunScope
            {
                Session = new ToolSessionScope.Sessionless(),
                Audience = reminderSourceAudience,
                InlineOutputBudget = InlineOutputBudget.Default,
                Boundary = SecurityPolicyDefaults.ResolveBoundaryFromChannelType("manual", reminderSourceAudience),
                ChannelType = "manual",
                InteractiveApproval = new InteractiveApprovalCapability.Unavailable(),
            }, ToolExecutionTimeout.Default);
            var result = await tool.ExecuteAsync(
                new Dictionary<string, object?>
                {
                    ["Id"] = effectiveId,
                    ["Name"] = request.Name,
                    ["Prompt"] = request.Prompt,
                    ["ScheduleType"] = request.ScheduleType,
                    ["Schedule"] = request.Schedule,
                    ["DeliveryKind"] = deliveryKind,
                    ["DeliveryTransport"] = deliveryTransport,
                    ["DeliveryAddress"] = deliveryAddress,
                    ["DeliveryRequired"] = request.DeliveryRequired,
                    ["DeliveryInstructions"] = request.DeliveryInstructions,
                    ["Audience"] = request.Audience,
                    ["ExpiresIn"] = request.ExpiresIn
                }, toolContext.Invocation, ct);

            return result.StartsWith("Error", StringComparison.Ordinal)
                ? TypedResults.BadRequest(new ReminderErrorResponse(result))
                : TypedResults.Ok(new ReminderMessageResponse(result));
        })
        .WithName("CreateReminder")
        .WithSummary("Create a reminder (requires Operator authority).");

        reminders.MapPost("/validate", Results<Ok<ReminderValidationSuccessResponse>, BadRequest<ReminderValidationErrorResponse>> (
            CreateReminderRequest request,
            TimeProvider timeProvider) =>
        {
            var (schedule, error) = ReminderScheduleParser.Parse(
                request.ScheduleType,
                request.Schedule,
                timeProvider);

            if (schedule is null)
                return TypedResults.BadRequest(new ReminderValidationErrorResponse(Valid: false, Error: error));

            return TypedResults.Ok(new ReminderValidationSuccessResponse(
                Valid: true,
                ScheduleType: schedule.Type.ToString(),
                NextFire: schedule.FireAt));
        })
        .WithName("ValidateReminderSchedule")
        .WithSummary("Validate a reminder schedule without persisting it.");

        reminders.MapPost("/import", async ValueTask<Results<Ok<ReminderImportResponse>, BadRequest<ReminderErrorResponse>, JsonHttpResult<ReminderImportErrorResponse>>> (
            ImportReminderRequest request,
            IRequiredActor<ReminderManagerActorKey> actor,
            ClaimsPrincipalMapper mapper,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (request.Definition is null)
                return TypedResults.BadRequest(new ReminderErrorResponse("Reminder definition is required."));

            // Security boundary (#2659): the session reads a restart reminder as a resume or as the expiry signal. An
            // import names its own creator, so the endpoint rejects the reserved prefix whatever createdBy says.
            if (request.Definition.Id.Value?.StartsWith(ReminderIdGenerator.RestartReminderIdPrefix, StringComparison.Ordinal) == true)
                return TypedResults.BadRequest(new ReminderErrorResponse(
                    $"The reminder ID prefix '{ReminderIdGenerator.RestartReminderIdPrefix}' is reserved for the system."));

            var authorization = ResolveReminderAuthorizationContext(mapper, httpContext);

            var mode = request.WriteMode?.Trim().ToLowerInvariant() switch
            {
                "replace" => ReminderWriteMode.Replace,
                "upsert" => ReminderWriteMode.Upsert,
                null or "" or "create" or "createonly" => ReminderWriteMode.CreateOnly,
                _ => (ReminderWriteMode?)null
            };

            if (mode is null)
                return TypedResults.BadRequest(new ReminderErrorResponse("Invalid writeMode. Use create, replace, or upsert."));

            var manager = await actor.GetAsync(ct);
            var response = await manager.Ask<ReminderSavedResponse>(
                new SaveReminderCommand(request.Definition, mode.Value, authorization),
                TimeSpan.FromSeconds(10),
                ct);

            return response switch
            {
                ReminderSavedResponse.Saved saved => TypedResults.Ok(new ReminderImportResponse(
                    Id: saved.Id.Value,
                    Title: saved.Title,
                    NextFire: saved.NextFire,
                    Message: $"Imported reminder '{saved.Id.Value}'.")),
                ReminderSavedResponse.Rejected rejected => TypedResults.Json(
                    new ReminderImportErrorResponse(
                        Error: rejected.Reason,
                        Code: rejected.Error.ToString(),
                        Id: rejected.Id.Value),
                    statusCode: rejected.Error is ReminderSaveError.Conflict
                        ? StatusCodes.Status409Conflict
                        : rejected.Error is ReminderSaveError.NotFound
                            ? StatusCodes.Status404NotFound
                            : StatusCodes.Status400BadRequest)
            };
        })
        .WithName("ImportReminder")
        .WithSummary("Import a reminder definition with the requested write mode.");

        reminders.MapDelete("/{id}", async ValueTask<Results<Ok<ReminderMessageResponse>, NotFound<ReminderErrorResponse>, ProblemHttpResult>> (
            string id,
            bool? permanent,
            IRequiredActor<ReminderManagerActorKey> actor,
            ClaimsPrincipalMapper mapper,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var authorization = ResolveReminderAuthorizationContext(mapper, httpContext);
            if (authorization is null)
                return TypedResults.Problem(
                    detail: "Deleting or cancelling a reminder requires Operator authority.",
                    statusCode: StatusCodes.Status403Forbidden);

            var manager = await actor.GetAsync(ct);
            var reminderId = new ReminderId(id);

            if (permanent == true)
            {
                // Permanent delete is an Operator-only, non-audience-gated command —
                // Operator's authority to list/get/cancel already spans every audience.
                var deleted = await manager.Ask<ReminderDeletedResponse>(
                    new DeleteReminderCommand(reminderId),
                    TimeSpan.FromSeconds(10), ct);

                return deleted.Found
                    ? TypedResults.Ok(new ReminderMessageResponse($"Reminder '{id}' permanently deleted."))
                    : TypedResults.NotFound(new ReminderErrorResponse($"Reminder '{id}' not found."));
            }

            var response = await manager.Ask<ReminderCancelledResponse>(
                new CancelReminderCommand(reminderId, authorization),
                TimeSpan.FromSeconds(10), ct);

            return response switch
            {
                ReminderCancelledResponse.NotCancelled notCancelled =>
                    TypedResults.Problem(detail: notCancelled.Reason, statusCode: StatusCodes.Status500InternalServerError),
                ReminderCancelledResponse.AlreadyEnded alreadyEnded =>
                    TypedResults.Ok(new ReminderMessageResponse(alreadyEnded.Ended.DescribeAlreadyEnded(reminderId))),
                ReminderCancelledResponse.NotFound =>
                    TypedResults.NotFound(new ReminderErrorResponse($"Reminder '{id}' not found.")),
                ReminderCancelledResponse.Deleted =>
                    TypedResults.Ok(new ReminderMessageResponse($"Reminder '{id}' cancelled and deleted.")),
                ReminderCancelledResponse.Disabled =>
                    TypedResults.Ok(new ReminderMessageResponse($"Reminder '{id}' cancelled (disabled).")),
            };
        })
        .WithName("DeleteReminder")
        .WithSummary("Cancel a reminder (a one-shot is deleted, a recurring reminder is disabled), or permanently delete it with ?permanent=true.");

        reminders.MapPost("/{id}/disable", async ValueTask<Results<Ok<ReminderDisableResponse>, NotFound<ReminderErrorResponse>>> (
            string id,
            IRequiredActor<ReminderManagerActorKey> actor,
            CancellationToken ct) =>
        {
            var manager = await actor.GetAsync(ct);
            var response = await manager.Ask<DisableReminderResponse>(
                new DisableReminderCommand(new ReminderId(id)),
                TimeSpan.FromSeconds(10),
                ct);

            return response switch
            {
                DisableReminderResponse.NotFound notFound =>
                    TypedResults.NotFound(new ReminderErrorResponse(notFound.Reason)),
                DisableReminderResponse.Disabled =>
                    TypedResults.Ok(new ReminderDisableResponse(id, Enabled: false, $"Reminder '{id}' disabled.")),
            };
        })
        .WithName("DisableReminder")
        .WithSummary("Disable a reminder without deleting it.");

        reminders.MapPost("/{id}/enable", async ValueTask<Results<Ok<ReminderEnableResponse>, NotFound<ReminderErrorResponse>, BadRequest<ReminderEnableErrorResponse>>> (
            string id,
            IRequiredActor<ReminderManagerActorKey> actor,
            CancellationToken ct) =>
        {
            var manager = await actor.GetAsync(ct);
            var response = await manager.Ask<EnableReminderResponse>(
                new EnableReminderCommand(new ReminderId(id)),
                TimeSpan.FromSeconds(10),
                ct);

            return response switch
            {
                EnableReminderResponse.NotFound notFound =>
                    TypedResults.NotFound(new ReminderErrorResponse(notFound.Reason)),
                // The reminder can still be enabled from an earlier command. The enabled flag in the
                // body reports that state, and the 400 status reports that this command did not succeed.
                EnableReminderResponse.NotScheduled failed =>
                    TypedResults.BadRequest(new ReminderEnableErrorResponse(failed.Reason, id, failed.StillEnabled)),
                EnableReminderResponse.Enabled enabled =>
                    TypedResults.Ok(new ReminderEnableResponse(id, Enabled: true, enabled.NextFire, $"Reminder '{id}' enabled.")),
            };
        })
        .WithName("EnableReminder")
        .WithSummary("Re-enable a previously disabled reminder.");

        reminders.MapGet("/{id}", async ValueTask<Results<Ok<ReminderDetailDto>, NotFound<ReminderErrorResponse>, ProblemHttpResult>> (
            string id,
            IRequiredActor<ReminderManagerActorKey> actor,
            ClaimsPrincipalMapper mapper,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var authorization = ResolveReminderAuthorizationContext(mapper, httpContext);
            if (authorization is null)
                return TypedResults.Problem(
                    detail: "Reading a reminder requires Operator authority.",
                    statusCode: StatusCodes.Status403Forbidden);

            var manager = await actor.GetAsync(ct);
            var response = await manager.Ask<GetReminderResponse>(
                new GetReminderCommand(new ReminderId(id), authorization),
                TimeSpan.FromSeconds(10), ct);

            if (response.Reminder is null)
            {
                // An ended one-shot has no definition. The 404 names the end and when its history goes.
                return TypedResults.NotFound(new ReminderErrorResponse(
                    response.Ended is { } ended
                        ? ended.DescribeEnd(new ReminderId(id))
                        : $"Reminder '{id}' not found."));
            }

            var r = response.Reminder;
            return TypedResults.Ok(new ReminderDetailDto(
                Id: r.Id.Value,
                Title: r.Title,
                Enabled: r.Enabled,
                Schedule: ListRemindersTool.DescribeSchedule(r.Schedule),
                NextFire: SetReminderTool.FormatTimestamp(r.NextFire),
                ExpiresAt: r.ExpiresAt is null
                    ? null
                    : SetReminderTool.FormatTimestamp(r.ExpiresAt),
                Instructions: r.Instructions,
                DeliveryKind: r.Delivery.Kind.ToString().ToLowerInvariant(),
                DeliveryTransport: r.Delivery.Transport,
                DeliveryAddress: r.Delivery.Address,
                DeliveryRequired: r.DeliveryRequired,
                DeliveryInstructions: r.DeliveryInstructions,
                Audience: r.Audience?.ToWireValue(),
                ConsecutiveFailures: r.ConsecutiveFailures,
                TerminalOutcome: r.TerminalOutcome?.ToString()));
        })
        .WithName("GetReminder")
        .WithSummary("Get a single reminder's full definition.");

        reminders.MapGet("/{id}/history", async ValueTask<Results<Ok<IReadOnlyList<HistoryRecord>>, NotFound<ReminderErrorResponse>, ProblemHttpResult>> (
            string id,
            int? last,
            IRequiredActor<ReminderManagerActorKey> actor,
            ClaimsPrincipalMapper mapper,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var authorization = ResolveReminderAuthorizationContext(mapper, httpContext);
            if (authorization is null)
                return TypedResults.Problem(
                    detail: "Reading reminder history requires Operator authority.",
                    statusCode: StatusCodes.Status403Forbidden);

            var manager = await actor.GetAsync(ct);
            var rid = new ReminderId(id);
            var maxRecords = Math.Clamp(last ?? 20, 1, 500);

            var response = await manager.Ask<ReminderHistoryResponse>(
                new GetReminderHistoryQuery(rid, maxRecords, authorization),
                TimeSpan.FromSeconds(10), ct);

            return response.Found
                ? TypedResults.Ok(response.Records)
                : TypedResults.NotFound(new ReminderErrorResponse($"Reminder '{id}' not found."));
        })
        .WithName("GetReminderHistory")
        .WithSummary("Get recent fire history for a reminder.");

        reminders.MapGet("/{id}/status", async ValueTask<Results<Ok<ReminderStatusDto>, NotFound<ReminderErrorResponse>, ProblemHttpResult>> (
            string id,
            IRequiredActor<ReminderManagerActorKey> actor,
            ClaimsPrincipalMapper mapper,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var authorization = ResolveReminderAuthorizationContext(mapper, httpContext);
            if (authorization is null)
                return TypedResults.Problem(
                    detail: "Reading reminder status requires Operator authority.",
                    statusCode: StatusCodes.Status403Forbidden);

            var manager = await actor.GetAsync(ct);
            var status = await manager.Ask<ReminderStatusResponse>(
                new GetReminderStatusQuery(new ReminderId(id), authorization), TimeSpan.FromSeconds(10), ct);

            if (!status.Found)
                return TypedResults.NotFound(new ReminderErrorResponse($"Reminder '{id}' not found."));

            return TypedResults.Ok(new ReminderStatusDto(
                Id: status.Id.Value,
                Enabled: status.Enabled,
                Executing: status.Executing,
                // Pass null through (FormatTimestamp renders null as the literal
                // "unknown"); the CLI shows "not scheduled" for an absent next fire.
                NextFire: status.NextFire is null ? null : SetReminderTool.FormatTimestamp(status.NextFire),
                ConsecutiveFailures: status.ConsecutiveFailures,
                SkippedDuplicates: status.SkippedDuplicates,
                TerminalOutcome: status.TerminalOutcome?.ToString(),
                Occurrence: status.Occurrence,
                RecentHistory: status.RecentHistory,
                Ended: status.Ended is { } ended
                    ? new ReminderEndedDto(
                        Outcome: ended.Outcome.ToString(),
                        EndedAt: ended.EndedAt,
                        PurgeAt: ended.PurgeAt,
                        LastError: ended.LastError,
                        Instructions: ended.Instructions)
                    : null));
        })
        .WithName("GetReminderStatus")
        .WithSummary("Get reminder execution, retry, failure, terminal, and history status.");

        return app;
    }

    private static ReminderAudienceAuthorizationContext? ResolveReminderAuthorizationContext(ClaimsPrincipalMapper mapper, HttpContext httpContext)
    {
        var identity = mapper.Map(httpContext.User);
        if (identity.Principal is not PrincipalClassification.Operator)
            return null;

        return new ReminderAudienceAuthorizationContext(
            TrustAudience.Personal,
            $"{identity.Principal}/{identity.Transport}");
    }
}

/// <summary>
/// REST API request body for creating a reminder.
/// </summary>
internal sealed record CreateReminderRequest
{
    public string? Id { get; init; }
    public required string Name { get; init; }
    public required string Prompt { get; init; }
    public required string ScheduleType { get; init; }
    public required string Schedule { get; init; }
    public string? DeliveryKind { get; init; }
    public string? DeliveryTransport { get; init; }
    public string? DeliveryAddress { get; init; }
    public bool DeliveryRequired { get; init; } = true;
    public string? DeliveryInstructions { get; init; }
    public ReminderDeliveryRequest? Delivery { get; init; }
    public string? Audience { get; init; }
    public string? ExpiresIn { get; init; }
}

internal sealed record ReminderDeliveryRequest
{
    public string? Kind { get; init; }
    public string? Transport { get; init; }
    public string? Address { get; init; }
}

internal sealed record ImportReminderRequest
{
    public required ReminderDefinition Definition { get; init; }
    public string? WriteMode { get; init; }
}

/// <summary>Summary projection of a reminder returned by the list endpoint.</summary>
internal sealed record ReminderSummaryDto(
    string Id,
    string Title,
    bool Enabled,
    string Schedule,
    string NextFire,
    string? ExpiresAt,
    string? Audience,
    int ConsecutiveFailures,
    string? TerminalOutcome);

/// <summary>Full reminder projection returned by <c>GET /api/reminders/{id}</c>.</summary>
internal sealed record ReminderDetailDto(
    string Id,
    string Title,
    bool Enabled,
    string Schedule,
    string NextFire,
    string? ExpiresAt,
    string Instructions,
    string DeliveryKind,
    string? DeliveryTransport,
    string? DeliveryAddress,
    bool DeliveryRequired,
    string? DeliveryInstructions,
    string? Audience,
    int ConsecutiveFailures,
    string? TerminalOutcome);

/// <summary>Per-reminder operational status projection (see <c>GET /{id}/status</c>).</summary>
internal sealed record ReminderStatusDto(
    string Id,
    bool Enabled,
    bool Executing,
    string? NextFire,
    int ConsecutiveFailures,
    int SkippedDuplicates,
    string? TerminalOutcome,
    ReminderOccurrenceInfo? Occurrence,
    IReadOnlyList<HistoryRecord> RecentHistory,
    ReminderEndedDto? Ended);

/// <summary>
/// The end of a one-shot reminder (see <see cref="ReminderEndedInfo"/>). <c>Instructions</c> is the reminder
/// prompt. It is set only for a <c>Failed</c> one-shot, and only the status route returns it.
/// </summary>
internal sealed record ReminderEndedDto(
    string Outcome,
    DateTimeOffset EndedAt,
    DateTimeOffset PurgeAt,
    string? LastError,
    string? Instructions);

/// <summary>Acknowledgement carrying a human-readable message.</summary>
internal sealed record ReminderMessageResponse(string Message);

/// <summary>Error payload returned when a reminder request fails.</summary>
internal sealed record ReminderErrorResponse(string Error);

/// <summary>Successful schedule validation result.</summary>
internal sealed record ReminderValidationSuccessResponse(bool Valid, string ScheduleType, DateTimeOffset? NextFire);

/// <summary>Failed schedule validation result.</summary>
internal sealed record ReminderValidationErrorResponse(bool Valid, string? Error);

/// <summary>Successful reminder import acknowledgement.</summary>
internal sealed record ReminderImportResponse(string Id, string Title, DateTimeOffset? NextFire, string Message);

/// <summary>Failure detail for a rejected reminder import.</summary>
internal sealed record ReminderImportErrorResponse(string Error, string Code, string Id);

/// <summary>State of a reminder after a disable request.</summary>
internal sealed record ReminderDisableResponse(string Id, bool Enabled, string Message);

/// <summary>State of a reminder after an enable request.</summary>
internal sealed record ReminderEnableResponse(string Id, bool Enabled, DateTimeOffset? NextFire, string Message);

/// <summary>Failure detail for a rejected enable request.</summary>
internal sealed record ReminderEnableErrorResponse(string? Error, string Id, bool Enabled);
