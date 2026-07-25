using EdgeAIConfig_01.Services;

namespace EdgeAIConfig_01.Endpoints;

public static class AlertEndpoints
{
    public static WebApplication MapAlertEndpoints(this WebApplication app)
    {
        // ?limit=N caps the returned rows (default 10, max 1000); history stays on disk.
        app.MapGet("/api/alerts", async (AlertService alerts, int? limit, CancellationToken ct) =>
            Results.Ok(await alerts.GetAlertsAsync(limit: limit, ct: ct)));

        app.MapPost("/api/alerts/clear", async (AlertService alerts, CancellationToken ct) =>
        {
            await alerts.ClearAlertsAsync(ct);
            return Results.NoContent();
        });

        return app;
    }
}
