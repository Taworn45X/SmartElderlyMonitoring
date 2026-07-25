using System.Net.WebSockets;
using System.Text;
using EdgeAIConfig_01.Services;

namespace EdgeAIConfig_01.Endpoints;

public static class TelemetryEndpoints
{
    public static WebApplication MapTelemetryEndpoints(this WebApplication app)
    {
        app.Map("/ws/telemetry", async (
            HttpContext context,
            TelemetryBroadcastService broadcastService,
            AlertService alertService,
            LiveStreamCacheService streamCache) =>
        {
            if (context.WebSockets.IsWebSocketRequest)
            {
                using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
                await HandlePiTelemetryAsync(webSocket, broadcastService, alertService, streamCache, context.RequestAborted);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
            }
        });

        app.Map("/ws/client", async (HttpContext context, TelemetryBroadcastService broadcastService) =>
        {
            if (context.WebSockets.IsWebSocketRequest)
            {
                using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
                broadcastService.AddClient(webSocket);
                await KeepClientConnectionAliveAsync(webSocket, broadcastService, context.RequestAborted);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
            }
        });

        return app;
    }

    private static async Task HandlePiTelemetryAsync(
        WebSocket webSocket,
        TelemetryBroadcastService broadcastService,
        AlertService alertService,
        LiveStreamCacheService streamCache,
        CancellationToken ct)
    {
        var buffer = new byte[1024 * 16]; // 16 KB read buffer chunks
        try
        {
            while (webSocket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", ct);
                    break;
                }

                if (ms.Length > 0)
                {
                    var message = Encoding.UTF8.GetString(ms.ToArray());

                    try
                    {
                        await alertService.ProcessTelemetryAsync(message, streamCache.GetLatestFrame().Frame, ct);
                    }
                    catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or IOException)
                    {
                        // Invalid telemetry must not interrupt the live stream.
                        System.Diagnostics.Debug.WriteLine(ex.Message);
                    }

                    // Broadcast telemetry JSON directly to all browsers
                    await broadcastService.BroadcastAsync(message, ct);

                    // Extract FPS + camera state and update status asynchronously to keep telemetry speed high
                    double fps = 0.0;
                    // Older workers omit camera_connected — they only send telemetry while
                    // frames are flowing, so absence means the camera is connected.
                    bool cameraConnected = true;
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(message);
                        if (doc.RootElement.TryGetProperty("fps", out var fpsProp))
                        {
                            fps = fpsProp.GetDouble();
                        }
                        if (doc.RootElement.TryGetProperty("camera_connected", out var camProp))
                        {
                            cameraConnected = camProp.ValueKind != System.Text.Json.JsonValueKind.False;
                        }
                    }
                    catch { /* ignore invalid JSON */ }

                    broadcastService.UpdateStatus(fps, cameraConnected);
                }
            }
        }
        catch (Exception)
        {
            // Connection lost
        }
    }

    private static async Task KeepClientConnectionAliveAsync(WebSocket webSocket, TelemetryBroadcastService broadcastService, CancellationToken ct)
    {
        var buffer = new byte[1024 * 4];
        try
        {
            while (webSocket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                // We must continuously read from the socket to detect client closures
                var result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
            // Connection lost
        }
        finally
        {
            broadcastService.RemoveClient(webSocket);
        }
    }
}
