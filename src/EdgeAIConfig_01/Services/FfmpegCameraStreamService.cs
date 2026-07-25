using System.Buffers;
using System.Diagnostics;

namespace EdgeAIConfig_01.Services;

/// <summary>
/// Singleton background service: opens ONE FFmpeg process against the RTSP URL,
/// scans its stdout for JPEG SOI/EOI markers, and caches the latest frame in RAM.
/// All HTTP stream clients read from this shared buffer — never spawning duplicate processes (DEC_001 Measure 3).
/// Inherits BackgroundService so ExecuteAsync receives the app-lifetime stoppingToken (ERR_003 fix).
/// Buffer safety: ArrayPool only for internal pipe reading; managed copy published to LatestFrame (DEC_002 Measure 2).
/// </summary>
public sealed class FfmpegCameraStreamService(
    IConfigService configService,
    ILogger<FfmpegCameraStreamService> logger)
    : BackgroundService, IFfmpegStreamService
{
    private static readonly int PreviewWidth =
        ReadIntEnv("EDGE_AI_PREVIEW_WIDTH", defaultValue: 960, min: 320, max: 1920);
    private static readonly int PreviewFps =
        ReadIntEnv("EDGE_AI_PREVIEW_FPS", defaultValue: 8, min: 1, max: 30);
    private static readonly int MjpegQuality =
        ReadIntEnv("EDGE_AI_MJPEG_QUALITY", defaultValue: 6, min: 2, max: 15);

    private readonly IConfigService _configService = configService;

    private byte[]? _latestFrame;
    private readonly Lock _frameLock = new();

    // FPS meter — written only from ingest loop, slight staleness on read is acceptable
    private readonly Stopwatch _fpsClock = Stopwatch.StartNew();
    private int    _framesSinceMeasure;
    private double _fps;

    public byte[]? LatestFrame { get { lock (_frameLock) return _latestFrame; } }
    public bool    IsConnected { get; private set; }
    public double  Fps         => _fps;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("FfmpegCameraStreamService started");
        await IngestLoopAsync(stoppingToken);
        logger.LogInformation("FfmpegCameraStreamService stopped");
    }

    private async Task IngestLoopAsync(CancellationToken ct)
    {
        const int ReadBufSize  = 65_536;    // 64 KB read chunks from FFmpeg stdout
        const int MaxFrameSize = 524_288;   // 512 KB max JPEG frame (DEC_002: rented, not published)
        int retrySecs = 3;

        while (!ct.IsCancellationRequested)
        {
            IsConnected = false;
            lock (_frameLock) { _latestFrame = null; }

            var config = await _configService.GetAsync(ct).ConfigureAwait(false);

            // DEC_004: use ArgumentList instead of Arguments string — CameraUrl is passed as a
            // discrete argument so no shell quoting or injection is possible
            var psi = new ProcessStartInfo
            {
                FileName               = "ffmpeg",
                RedirectStandardOutput = true,
                RedirectStandardError  = true,   // drain stderr so it never blocks the pipe
                UseShellExecute        = false,
                CreateNoWindow         = true,
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");        psi.ArgumentList.Add("warning");
            psi.ArgumentList.Add("-fflags");          psi.ArgumentList.Add("nobuffer");
            psi.ArgumentList.Add("-flags");           psi.ArgumentList.Add("low_delay");
            psi.ArgumentList.Add("-rtsp_transport");  psi.ArgumentList.Add("tcp");
            psi.ArgumentList.Add("-stimeout");        psi.ArgumentList.Add("5000000"); // 5 seconds connection timeout
            psi.ArgumentList.Add("-i");              psi.ArgumentList.Add(config.CameraUrl);
            psi.ArgumentList.Add("-an");
            psi.ArgumentList.Add("-vf");             psi.ArgumentList.Add($"fps={PreviewFps},scale={PreviewWidth}:-2:flags=fast_bilinear");
            psi.ArgumentList.Add("-f");              psi.ArgumentList.Add("mjpeg");
            psi.ArgumentList.Add("-c:v");            psi.ArgumentList.Add("mjpeg");
            psi.ArgumentList.Add("-q:v");            psi.ArgumentList.Add(MjpegQuality.ToString());
            psi.ArgumentList.Add("-flush_packets");  psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-");

            Process? process = null;
            try
            {
                process = Process.Start(psi);
                if (process is null)
                {
                    logger.LogWarning("Failed to start FFmpeg — retrying in 5 s");
                    await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    continue;
                }
                retrySecs = 3; // reset backoff on successful process start

                // Drain stderr on a fire-and-forget task so it never blocks the stdout pipe
                _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
                logger.LogInformation(
                    "FFmpeg PID {Pid} started → low-latency MJPEG preview {Width}px/{Fps}fps/q{Quality}",
                    process.Id,
                    PreviewWidth,
                    PreviewFps,
                    MjpegQuality);

                // DEC_002 Measure 2: rent TWO buffers — one for reading chunks, one for assembling the current frame
                byte[] readBuf  = ArrayPool<byte>.Shared.Rent(ReadBufSize);
                byte[] frameBuf = ArrayPool<byte>.Shared.Rent(MaxFrameSize);
                try
                {
                    var  stdout   = process.StandardOutput.BaseStream;
                    byte prevByte = 0;
                    bool inFrame  = false;
                    int  frameLen = 0;

                    while (!ct.IsCancellationRequested)
                    {
                        int bytesRead = await stdout
                            .ReadAsync(readBuf.AsMemory(0, ReadBufSize), ct)
                            .ConfigureAwait(false);

                        if (bytesRead == 0) break; // FFmpeg exited or stream ended

                        for (int i = 0; i < bytesRead; i++)
                        {
                            byte b = readBuf[i];

                            if (!inFrame)
                            {
                                // Wait for JPEG SOI marker: 0xFF 0xD8
                                if (prevByte == 0xFF && b == 0xD8)
                                {
                                    inFrame      = true;
                                    frameBuf[0]  = 0xFF;
                                    frameBuf[1]  = 0xD8;
                                    frameLen     = 2;
                                }
                            }
                            else
                            {
                                if (frameLen < MaxFrameSize)
                                    frameBuf[frameLen++] = b;

                                // JPEG EOI marker: 0xFF 0xD9 — frame complete
                                if (prevByte == 0xFF && b == 0xD9)
                                {
                                    // DEC_002: copy to managed array before releasing the rented buffer
                                    var publishFrame = new byte[frameLen];
                                    Array.Copy(frameBuf, publishFrame, frameLen);

                                    lock (_frameLock)
                                    {
                                        _latestFrame = publishFrame;
                                        IsConnected  = true;
                                    }

                                    UpdateFps();

                                    inFrame  = false;
                                    frameLen = 0;
                                }
                            }

                            prevByte = b;
                        }
                    }
                }
                finally
                {
                    // Always return rented buffers — even if an exception fires mid-loop
                    ArrayPool<byte>.Shared.Return(readBuf);
                    ArrayPool<byte>.Shared.Return(frameBuf);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 2)
            {
                // DEC_004: ffmpeg binary not found — log Critical once and back off 30 s
                logger.LogCritical("ffmpeg not found in PATH — run: apt install ffmpeg (retrying in 30 s)");
                retrySecs = 30;
            }
            catch (Exception ex)
            {
                // Security #3: exponential back-off caps at 60 s — avoids subprocess churn on persistent camera failure
                retrySecs = Math.Min(retrySecs * 2, 60);
                logger.LogWarning(ex, "FFmpeg ingestion error — reconnecting in {Sec} s", retrySecs);
            }
            finally
            {
                if (process is not null)
                {
                    try { if (!process.HasExited) process.Kill(); } catch { /* ignore */ }
                    process.Dispose();
                }
            }

            if (!ct.IsCancellationRequested)
                await Task.Delay(TimeSpan.FromSeconds(retrySecs), ct).ConfigureAwait(false);
        }
    }

    private void UpdateFps()
    {
        _framesSinceMeasure++;
        double elapsed = _fpsClock.Elapsed.TotalSeconds;
        if (elapsed >= 1.0)
        {
            _fps = Math.Round(_framesSinceMeasure / elapsed, 1);
            _framesSinceMeasure = 0;
            _fpsClock.Restart();
        }
    }

    private static int ReadIntEnv(string name, int defaultValue, int min, int max)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (!int.TryParse(value, out var parsed))
            return defaultValue;

        return Math.Clamp(parsed, min, max);
    }
}
