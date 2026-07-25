using EdgeAIConfig_01.Extensions;
using EdgeAIConfig_01.Models;
using EdgeAIConfig_01.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace EdgeAIConfig_01.Endpoints;

public static class SystemEndpoints
{
    public static WebApplication MapSystemEndpoints(this WebApplication app)
    {
        app.MapGet("/health", GetHealthAsync)
            .WithName("GetHealth")
            .WithSummary("Lightweight liveness check")
            .WithDescription("Returns 200 OK plus the running release version for deploy health gates.")
            .Produces<HealthResponse>(StatusCodes.Status200OK);

        var group = app.MapGroup("/api/system").WithTags("System");

        group.MapGet("/status", GetStatusAsync)
            .WithName("GetSystemStatus")
            .WithSummary("Get hardware status")
            .WithDescription("Returns CPU temperature, usage, free memory, camera state, and FPS.")
            .Produces<SystemStatusResponse>(StatusCodes.Status200OK);

        group.MapGet("/version", GetVersionAsync)
            .WithName("GetSystemVersion")
            .WithSummary("Get running release version")
            .WithDescription("Returns the VERSION string written during publish/deploy.")
            .Produces<VersionResponse>(StatusCodes.Status200OK);

        group.MapGet("/models", GetModelsAsync)
            .WithName("GetAvailableModels")
            .WithSummary("List available inference models")
            .WithDescription("Returns *.onnx models found in EDGE_AI_MODELS_DIR plus the one currently selected in config.json. Select a model by saving model_settings.model_name via POST /api/config, then start/restart inference to apply.")
            .Produces<AvailableModelsResponse>(StatusCodes.Status200OK);

        group.MapPost("/action", ExecuteActionAsync)
            .WithName("ExecuteSystemAction")
            .WithSummary("Execute system action")
            .WithDescription("Triggers restart_inference or reboot_pi. Requires sudoers NOPASSWD on Pi 5 (see DEC_001). Rate-limited: max 2 requests per 30 s.")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)   // WithValidation<SystemActionRequest> — AllowedValues guard
            .Produces(StatusCodes.Status429TooManyRequests)
            .RequireRateLimiting("system-action")
            .WithValidation<SystemActionRequest>();

        return app;
    }

    private static async Task<Ok<HealthResponse>> GetHealthAsync(
        ISystemService systemService,
        CancellationToken ct) =>
        TypedResults.Ok(await systemService.GetHealthAsync(ct));

    private static async Task<Ok<SystemStatusResponse>> GetStatusAsync(
        ISystemService systemService,
        CancellationToken ct) =>
        TypedResults.Ok(await systemService.GetStatusAsync(ct));

    private static async Task<Ok<VersionResponse>> GetVersionAsync(
        ISystemService systemService,
        CancellationToken ct) =>
        TypedResults.Ok(await systemService.GetVersionAsync(ct));

    private static async Task<Ok<AvailableModelsResponse>> GetModelsAsync(
        ISystemService systemService,
        IConfigService configService,
        CancellationToken ct)
    {
        var models  = await systemService.GetAvailableModelsAsync(ct);
        var current = (await configService.GetAsync(ct)).ModelSettings.ModelName;
        return TypedResults.Ok(new AvailableModelsResponse(models, current));
    }

    private static async Task<Ok> ExecuteActionAsync(
        SystemActionRequest request,
        ISystemService systemService,
        CancellationToken ct)
    {
        await systemService.ExecuteActionAsync(request.Action, ct);
        return TypedResults.Ok();
    }
}
