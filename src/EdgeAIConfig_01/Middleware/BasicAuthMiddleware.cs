using System.Security.Cryptography;
using System.Text;

namespace EdgeAIConfig_01.Middleware;

/// <summary>
/// Security #1: optional Basic Auth guard for all POST /api/* endpoints.
/// Activates only when EDGE_AI_ADMIN_PASSWORD env var is set — dev mode (no var) skips auth entirely.
/// Username defaults to "admin", overridable via EDGE_AI_ADMIN_USER env var.
/// Uses CryptographicOperations.FixedTimeEquals to prevent timing-oracle attacks.
/// </summary>
public sealed class BasicAuthMiddleware(RequestDelegate next, ILogger<BasicAuthMiddleware> logger)
{
    private const string Realm = "EdgeAI Config";

    public async Task InvokeAsync(HttpContext context)
    {
        var password = Environment.GetEnvironmentVariable("EDGE_AI_ADMIN_PASSWORD");

        // Skip auth when no password configured (dev / first-boot mode)
        if (string.IsNullOrEmpty(password) || !IsProtectedRequest(context))
        {
            await next(context);
            return;
        }

        if (TryAuthenticate(context.Request, password))
        {
            await next(context);
            return;
        }

        logger.LogWarning("Unauthorised POST to {Path} from {IP}",
            context.Request.Path, context.Connection.RemoteIpAddress);

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = $"Basic realm=\"{Realm}\", charset=\"UTF-8\"";
        await context.Response.WriteAsync("401 Unauthorized — set EDGE_AI_ADMIN_PASSWORD env var to configure access");
    }

    // Only protect write operations under /api/ — GET and static files remain open
    private static bool IsProtectedRequest(HttpContext ctx) =>
        HttpMethods.IsPost(ctx.Request.Method) &&
        ctx.Request.Path.StartsWithSegments("/api");

    private static bool TryAuthenticate(HttpRequest request, string configuredPassword)
    {
        var authHeader = request.Headers.Authorization.ToString();
        if (!authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authHeader[6..]));
            var colon   = decoded.IndexOf(':');
            if (colon < 0) return false;

            var incomingUser = decoded[..colon];
            var incomingPass = decoded[(colon + 1)..];
            var expectedUser = Environment.GetEnvironmentVariable("EDGE_AI_ADMIN_USER") ?? "admin";

            if (!string.Equals(incomingUser, expectedUser, StringComparison.Ordinal))
                return false;

            // Timing-safe comparison — hash both to identical 32-byte lengths
            // to completely eliminate password length leakage in FixedTimeEquals
            var passBytes     = SHA256.HashData(Encoding.UTF8.GetBytes(incomingPass));
            var expectedBytes = SHA256.HashData(Encoding.UTF8.GetBytes(configuredPassword));
            return CryptographicOperations.FixedTimeEquals(passBytes, expectedBytes);
        }
        catch
        {
            return false;
        }
    }
}
