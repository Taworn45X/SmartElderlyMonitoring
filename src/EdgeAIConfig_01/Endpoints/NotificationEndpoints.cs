using System.ComponentModel.DataAnnotations;
using EdgeAIConfig_01.Extensions;
using EdgeAIConfig_01.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace EdgeAIConfig_01.Endpoints;

public static class NotificationEndpoints
{
    public static WebApplication MapNotificationEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/notifications").WithTags("Notifications");

        group.MapPost("/test", TestNotifyAsync)
            .WithName("TestNotification")
            .WithSummary("Send test LINE message to configured target")
            .WithDescription("Pushes a fixed test message via LINE Messaging API. Returns 400 if credentials are not configured.")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .RequireRateLimiting("system-action");

        group.MapPost("/trigger", TriggerNotifyAsync)
            .WithName("TriggerNotification")
            .WithSummary("Push a custom LINE message")
            .WithDescription("Called by the inference engine or admin to send a custom alert message.")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .WithValidation<TriggerNotifyRequest>();

        return app;
    }

    private static async Task<Results<Ok<NotifyResultResponse>, BadRequest<NotifyResultResponse>>> TestNotifyAsync(
        ILineMessagingService lineMessaging,
        CancellationToken ct)
    {
        var success = await lineMessaging.SendAsync("[EdgeAI] Test notification from EdgeAIConfig dashboard", ct: ct);
        return BuildResult(success);
    }

    private static async Task<Results<Ok<NotifyResultResponse>, BadRequest<NotifyResultResponse>>> TriggerNotifyAsync(
        TriggerNotifyRequest request,
        ILineMessagingService lineMessaging,
        CancellationToken ct)
    {
        var success = await lineMessaging.SendAsync(request.Message, request.ImageUrl, ct);
        return BuildResult(success);
    }

    private static Results<Ok<NotifyResultResponse>, BadRequest<NotifyResultResponse>> BuildResult(bool success) =>
        success
            ? TypedResults.Ok(new NotifyResultResponse("sent"))
            : TypedResults.BadRequest(new NotifyResultResponse("failed",
                "LINE credentials not configured or Messaging API returned an error"));
}

/// <summary>Request body for POST /api/notifications/trigger.</summary>
public sealed record TriggerNotifyRequest
{
    [Required, MaxLength(5000)]
    public required string Message { get; init; }

    public string? ImageUrl { get; init; }
}

/// <summary>Result returned by notification endpoints.</summary>
public sealed record NotifyResultResponse(string Status, string? Message = null);
