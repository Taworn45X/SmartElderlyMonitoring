using EdgeAIConfig_01.Models;

namespace EdgeAIConfig_01.Services;

public interface ISystemService
{
    Task<SystemStatusResponse> GetStatusAsync(CancellationToken ct = default);
    Task<HealthResponse> GetHealthAsync(CancellationToken ct = default);
    Task<VersionResponse> GetVersionAsync(CancellationToken ct = default);
    Task ExecuteActionAsync(string action, CancellationToken ct = default);

    /// <summary>List the *.onnx model filenames available for inference.</summary>
    Task<IReadOnlyList<string>> GetAvailableModelsAsync(CancellationToken ct = default);
}
