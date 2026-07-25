namespace EdgeAIConfig_01.Services;

/// <summary>
/// Provides access to the latest JPEG frame captured by the singleton FFmpeg ingestion pipeline.
/// </summary>
public interface IFfmpegStreamService
{
    /// <summary>Latest JPEG frame bytes, or null when no camera is connected.</summary>
    byte[]? LatestFrame { get; }

    bool IsConnected { get; }

    /// <summary>Measured ingestion rate in frames per second (rolling 1-second window).</summary>
    double Fps { get; }
}
