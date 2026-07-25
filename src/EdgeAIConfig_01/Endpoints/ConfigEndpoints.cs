using EdgeAIConfig_01.Extensions;
using EdgeAIConfig_01.Models;
using EdgeAIConfig_01.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace EdgeAIConfig_01.Endpoints;

public static class ConfigEndpoints
{
    public static WebApplication MapConfigEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/config").WithTags("Config");

        group.MapGet("/", GetConfigAsync)
            .WithName("GetConfig")
            .WithSummary("Read current configuration")
            .WithDescription("Returns the full content of config.json.")
            .Produces<AppConfig>(StatusCodes.Status200OK);

        group.MapPost("/", SaveConfigAsync)
            .WithName("SaveConfig")
            .WithSummary("Save configuration")
            .WithDescription("Atomically writes config.json and triggers Python hot-reload via mtime. Returns 200 OK (upsert semantics — config.json is a single document, not a collection).")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)   // WithValidation<AppConfig> — ERR_001/ERR_002
            .WithValidation<AppConfig>();

        return app;
    }

    private static async Task<Ok<AppConfig>> GetConfigAsync(
        IConfigService configService,
        CancellationToken ct) =>
        TypedResults.Ok(await configService.GetAsync(ct));

    private static async Task<Ok> SaveConfigAsync(
        AppConfig config,
        IConfigService configService,
        CancellationToken ct)
    {
        await configService.SaveAsync(config, ct);
        return TypedResults.Ok();
    }
}
