using EdgeAIConfig_01.Endpoints;
using EdgeAIConfig_01.Middleware;
using EdgeAIConfig_01.Services;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.FileProviders;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// ── OpenAPI (built-in .NET 10, no Swashbuckle) ───────────────────────────────
builder.Services.AddOpenApi();

// ── Error handling ────────────────────────────────────────────────────────────
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();

// ── Camera stream: Python owns RTSP; C# caches the latest pushed JPEG ─────────
builder.Services.AddSingleton<LiveStreamCacheService>();

// ── Business services ─────────────────────────────────────────────────────────
builder.Services.AddSingleton<SqliteDatabaseService>();
builder.Services.AddSingleton<IConfigService, ConfigService>();
builder.Services.AddSingleton<ISystemService, SystemService>();
builder.Services.AddSingleton<TelemetryBroadcastService>();
builder.Services.AddSingleton<AlertService>();

// ── LINE Messaging API: IHttpClientFactory is required so LineMessagingService (Singleton)
//    creates a fresh HttpClient per call without HttpClientHandler socket exhaustion
builder.Services.AddHttpClient();
builder.Services.AddSingleton<ILineMessagingService, LineMessagingService>();

// ── Rate limiting (Security #5): guard destructive system actions ─────────────
builder.Services.AddRateLimiter(options =>
{
    // Allow max 2 system actions per 30 s — prevents reboot-loop DoS
    options.AddFixedWindowLimiter("system-action", opt =>
    {
        opt.PermitLimit                = 2;
        opt.Window                     = TimeSpan.FromSeconds(30);
        opt.QueueProcessingOrder       = QueueProcessingOrder.OldestFirst;
        opt.QueueLimit                 = 0;
    });
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
});

// ── Listen on port 5000 (no TLS — internal LAN only) ─────────────────────────
builder.WebHost.UseUrls("http://0.0.0.0:5000");

var app = builder.Build();

if (app.Environment.IsDevelopment())
    app.MapOpenApi();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseRateLimiter();
// app.UseMiddleware<BasicAuthMiddleware>();
app.UseWebSockets();
app.Use(async (context, next) =>
{
    if (context.Request.Path.Value is "/" or "/index.html")
        SetNoCacheHeaders(context.Response);

    await next(context);
});
app.UseDefaultFiles(); // maps / to index.html before static-file cache headers are applied
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => SetNoCacheHeaders(ctx.Context.Response)
}); // serves wwwroot/ with strict no-cache

var alertService = app.Services.GetRequiredService<AlertService>();
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(alertService.SnapshotsPath),
    RequestPath = "/alerts/snapshots"
});


app.MapConfigEndpoints();
app.MapStreamEndpoints();
app.MapSystemEndpoints();
app.MapNotificationEndpoints();
app.MapTelemetryEndpoints();
app.MapAlertEndpoints();
app.MapRoiEndpoints();
app.MapMlEndpoints();


// Serve index.html for any route not matched by the API (SPA fallback)
app.MapFallbackToFile("index.html");

app.Run();

static void SetNoCacheHeaders(HttpResponse response)
{
    response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
    response.Headers.Pragma = "no-cache";
    response.Headers.Expires = "0";
}
