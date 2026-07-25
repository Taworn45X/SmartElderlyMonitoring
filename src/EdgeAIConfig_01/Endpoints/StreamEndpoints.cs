using EdgeAIConfig_01.Services;

namespace EdgeAIConfig_01.Endpoints;

public static class StreamEndpoints
{
    private const int MaxJpegBytes = 1_048_576;
    // Pre-allocated boundary parts to avoid per-frame allocations
    private static readonly byte[] BoundaryBytes    = "--frame\r\n"u8.ToArray();
    private static readonly byte[] ContentTypeBytes = "Content-Type: image/jpeg\r\n\r\n"u8.ToArray();
    private static readonly byte[] CrlfBytes        = "\r\n"u8.ToArray();

    // Security #2: limit concurrent stream clients to prevent bandwidth/CPU exhaustion on Pi 5
    private static int _activeStreamCount;
    private const  int MaxStreamConnections = 5;

    public static WebApplication MapStreamEndpoints(this WebApplication app)
    {
        app.MapPost("/api/stream/push", PushFrameAsync)
            .WithTags("Stream")
            .WithName("PushJpegFrame")
            .WithSummary("Accept a raw JPEG frame from the local AI worker")
            .Accepts<byte[]>("application/octet-stream")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status415UnsupportedMediaType);

        app.MapGet("/api/stream", StreamMjpegAsync)
            .WithTags("Stream")
            .WithName("GetMjpegStream")
            .WithSummary("MJPEG live stream")
            .WithDescription("Pushes the latest worker-provided JPEG as multipart/x-mixed-replace. Max 5 concurrent connections.")
            .Produces(StatusCodes.Status200OK, contentType: "multipart/x-mixed-replace; boundary=frame")
            .Produces(StatusCodes.Status429TooManyRequests);

        return app;
    }

    private static async Task StreamMjpegAsync(
        LiveStreamCacheService streamService,
        HttpContext context,
        CancellationToken ct)
    {
        // Security #2: reject if over connection limit before allocating any response resources
        if (Interlocked.Increment(ref _activeStreamCount) > MaxStreamConnections)
        {
            Interlocked.Decrement(ref _activeStreamCount);
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.Response.WriteAsync("Too many stream connections (max 5)", ct);
            return;
        }

        context.Response.ContentType = "multipart/x-mixed-replace; boundary=frame";
        context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";

        var body = context.Response.Body;
        long lastSentVersion = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var snapshot = streamService.GetLatestFrame();
                var frame = snapshot.Frame;

                if (frame is null)
                {
                    // Camera not yet connected — wait and retry
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    continue;
                }

                // DEC_003: skip if ingestion engine hasn't published a new frame yet
                if (snapshot.Version == lastSentVersion)
                {
                    await Task.Delay(10, ct).ConfigureAwait(false);
                    continue;
                }

                await body.WriteAsync(BoundaryBytes,    ct).ConfigureAwait(false);
                await body.WriteAsync(ContentTypeBytes, ct).ConfigureAwait(false);
                await body.WriteAsync(frame,            ct).ConfigureAwait(false);
                await body.WriteAsync(CrlfBytes,        ct).ConfigureAwait(false);
                await body.FlushAsync(ct).ConfigureAwait(false);

                lastSentVersion = snapshot.Version;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // DEC_003: client closed browser / cancelled request — exit silently, not an error
        }
        finally
        {
            Interlocked.Decrement(ref _activeStreamCount);
        }
    }

    private static async Task<IResult> PushFrameAsync(HttpRequest request, LiveStreamCacheService streamService, CancellationToken ct)
    {
        if (!request.ContentType?.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase) ?? true)
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

        if (request.ContentLength is null or <= 0)
            return Results.BadRequest(new { error = "Content-Length is required." });
        if (request.ContentLength > MaxJpegBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        var frame = GC.AllocateUninitializedArray<byte>((int)request.ContentLength.Value);
        await request.Body.ReadExactlyAsync(frame, ct);
        if (frame.Length < 4 || frame[0] != 0xff || frame[1] != 0xd8 || frame[^2] != 0xff || frame[^1] != 0xd9)
            return Results.BadRequest(new { error = "Payload is not a complete JPEG image." });

        streamService.UpdateFrame(frame);
        return Results.NoContent();
    }
}
