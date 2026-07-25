using EdgeAIConfig_01.Models;

namespace EdgeAIConfig_01.Services;

public interface IConfigService
{
    Task<AppConfig> GetAsync(CancellationToken ct = default);
    Task SaveAsync(AppConfig config, CancellationToken ct = default);
}
