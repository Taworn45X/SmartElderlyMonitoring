namespace EdgeAIConfig_01.Services;

/// <summary>Owns the latest JPEG pushed by the Python worker for all MJPEG clients.</summary>
public sealed class LiveStreamCacheService
{
    private readonly Lock _frameLock = new();
    private byte[]? _latestFrame;
    private long _version;
    private DateTime _lastFrameUtc = DateTime.MinValue;

    public bool IsConnected
    {
        get
        {
            lock (_frameLock) return DateTime.UtcNow - _lastFrameUtc < TimeSpan.FromSeconds(5);
        }
    }

    public void UpdateFrame(byte[] ownedFrame)
    {
        ArgumentNullException.ThrowIfNull(ownedFrame);
        lock (_frameLock)
        {
            _latestFrame = ownedFrame;
            _version++;
            _lastFrameUtc = DateTime.UtcNow;
        }
    }

    public LiveFrameSnapshot GetLatestFrame()
    {
        lock (_frameLock) return new LiveFrameSnapshot(_latestFrame, _version);
    }
}

public readonly record struct LiveFrameSnapshot(byte[]? Frame, long Version);
