using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Threading;

namespace EdgeAIConfig_01.Services;

public sealed class TelemetryBroadcastService(ILogger<TelemetryBroadcastService> logger)
{
    private readonly ConcurrentDictionary<WebSocket, SemaphoreSlim> _clients = new();
    private StatusSnapshot _status = StatusSnapshot.Disconnected;

    public bool IsPiConnected => GetStatus().IsPiConnected;

    /// <summary>
    /// True only when the worker is alive AND its camera capture is delivering frames.
    /// The Python worker reports camera_connected in every telemetry/heartbeat message,
    /// so "worker running" no longer masquerades as "camera connected".
    /// </summary>
    public bool IsCameraConnected
    {
        get
        {
            return GetStatus().IsCameraConnected;
        }
    }

    public double LatestFps => GetStatus().Fps;

    public TelemetryStatus GetStatus()
    {
        var status = Volatile.Read(ref _status);
        var isPiConnected = IsFresh(status);
        return new TelemetryStatus(
            isPiConnected,
            isPiConnected && status.CameraConnected,
            isPiConnected ? status.Fps : 0.0);
    }

    public void UpdateStatus(double fps, bool cameraConnected = true)
    {
        Volatile.Write(ref _status, new StatusSnapshot(
            Stopwatch.GetTimestamp(), fps, cameraConnected));
    }

    private static bool IsFresh(StatusSnapshot status) =>
        status.ReceivedTimestamp != 0
        && Stopwatch.GetElapsedTime(status.ReceivedTimestamp).TotalSeconds < 5;

    public void AddClient(WebSocket webSocket)
    {
        _clients.TryAdd(webSocket, new SemaphoreSlim(1, 1));
        logger.LogInformation("New browser WebSocket client connected. Total clients: {Count}", _clients.Count);
    }

    public void RemoveClient(WebSocket webSocket)
    {
        if (_clients.TryRemove(webSocket, out var semaphore))
        {
            logger.LogInformation("Browser WebSocket client disconnected. Total clients: {Count}", _clients.Count);
            try
            {
                semaphore.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Error disposing client semaphore");
            }
        }
    }

    public async Task BroadcastAsync(string message, CancellationToken ct)
    {
        if (_clients.IsEmpty) return;

        var messageBytes = Encoding.UTF8.GetBytes(message);
        var buffer = new ArraySegment<byte>(messageBytes);

        var tasks = _clients.Select(async pair =>
        {
            var client = pair.Key;
            var semaphore = pair.Value;

            if (client.State == WebSocketState.Open)
            {
                // Try to acquire the semaphore immediately to prevent concurrent writes.
                // If it's busy, drop the frame for this slow client to prevent lag and buffer overflow.
                if (semaphore.Wait(0))
                {
                    try
                    {
                        await client.SendAsync(buffer, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to send telemetry data to a client. Removing client.");
                        RemoveClient(client);
                        try
                        {
                            await client.CloseAsync(WebSocketCloseStatus.ProtocolError, "Send failure", ct).ConfigureAwait(false);
                        }
                        catch { /* ignore */ }
                    }
                    finally
                    {
                        try
                        {
                            semaphore.Release();
                        }
                        catch { /* ignore */ }
                    }
                }
                else
                {
                    logger.LogDebug("Client send queue busy. Dropped frame.");
                }
            }
            else
            {
                RemoveClient(client);
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private sealed record StatusSnapshot(long ReceivedTimestamp, double Fps, bool CameraConnected)
    {
        public static readonly StatusSnapshot Disconnected = new(0, 0.0, false);
    }
}

public readonly record struct TelemetryStatus(
    bool IsPiConnected,
    bool IsCameraConnected,
    double Fps);
