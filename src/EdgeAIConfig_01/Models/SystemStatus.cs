using System.ComponentModel.DataAnnotations;

namespace EdgeAIConfig_01.Models;

/// <summary>Real-time hardware status of the Raspberry Pi 5.</summary>
public sealed record SystemStatusResponse(
    double CpuTemperatureCelsius,
    double CpuUsagePercent,
    long MemoryFreeMb,
    bool CameraConnected,
    bool InferenceActive,
    double Fps);

/// <summary>Lightweight liveness payload for deployment health checks.</summary>
public sealed record HealthResponse(
    string Status,
    string Version);

/// <summary>Payload for triggering a system-level action.</summary>
public sealed record SystemActionRequest
{
    /// <summary>
    /// Action to perform: start_inference, stop_inference, restart_inference, or reboot_pi.
    /// The *_inference actions map to systemctl start/stop/restart of edge-ai-inference.service.
    /// </summary>
    [Required]
    [AllowedValues("start_inference", "stop_inference", "restart_inference", "reboot_pi")]
    public required string Action { get; init; }
}

/// <summary>Available inference models and the one currently selected in config.json.</summary>
public sealed record AvailableModelsResponse(
    IReadOnlyList<string> Models,
    string Current);

/// <summary>Running build/release version for the dashboard and deploy tooling.</summary>
public sealed record VersionResponse(
    string Version);
