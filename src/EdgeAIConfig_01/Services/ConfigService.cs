using System.Text.Json;
using EdgeAIConfig_01.Models;

namespace EdgeAIConfig_01.Services;

public sealed class ConfigService(ILogger<ConfigService> logger) : IConfigService, IDisposable
{
    // DEC_004: support EDGE_AI_CONFIG_PATH env var so production installs can write to
    // /var/lib/edge-ai-config/ instead of the read-only app install directory
    private static readonly string ConfigPath =
        Environment.GetEnvironmentVariable("EDGE_AI_CONFIG_PATH")
        ?? Path.Combine(AppContext.BaseDirectory, "config.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    // DEC_002 Measure 1: serialize all file I/O — prevents IOException on MicroSD concurrent writes
    private readonly SemaphoreSlim _fileLock = new(1, 1);

    public async Task<AppConfig> GetAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            AppConfig cfg;
            if (!File.Exists(ConfigPath))
            {
                logger.LogInformation("config.json not found, returning defaults");
                cfg = DefaultConfig();
            }
            else
            {
                await using var stream = File.OpenRead(ConfigPath);
                cfg = await JsonSerializer.DeserializeAsync<AppConfig>(stream, JsonOpts, ct)
                      ?? DefaultConfig();
            }

            // Security #4: env vars override stored credentials so they never touch disk
            var envUrl = Environment.GetEnvironmentVariable("CAMERA_URL");
            var cfgWithEnv = envUrl is not null ? cfg with { CameraUrl = envUrl } : cfg;

            var envLineToken    = Environment.GetEnvironmentVariable("LINE_CHANNEL_ACCESS_TOKEN");
            var envLineTargetId = Environment.GetEnvironmentVariable("LINE_TARGET_ID");
            if (envLineToken is not null || envLineTargetId is not null)
            {
                cfgWithEnv = cfgWithEnv with
                {
                    LineNotifications = cfgWithEnv.LineNotifications with
                    {
                        ChannelAccessToken = envLineToken ?? cfgWithEnv.LineNotifications.ChannelAccessToken,
                        TargetId           = envLineTargetId ?? cfgWithEnv.LineNotifications.TargetId
                    }
                };
            }
            return cfgWithEnv;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task SaveAsync(AppConfig config, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var configToSave = config;
            var envUrl = Environment.GetEnvironmentVariable("CAMERA_URL");
            if (envUrl is not null && string.Equals(config.CameraUrl, envUrl, StringComparison.Ordinal))
            {
                configToSave = config with { CameraUrl = "rtsp://configured-via-env-variable" };
            }

            var envLineToken    = Environment.GetEnvironmentVariable("LINE_CHANNEL_ACCESS_TOKEN");
            var envLineTargetId = Environment.GetEnvironmentVariable("LINE_TARGET_ID");
            if (envLineToken is not null && string.Equals(config.LineNotifications.ChannelAccessToken, envLineToken, StringComparison.Ordinal))
            {
                configToSave = configToSave with
                {
                    LineNotifications = configToSave.LineNotifications with
                    {
                        ChannelAccessToken = "configured-via-env-variable"
                    }
                };
            }
            if (envLineTargetId is not null && string.Equals(config.LineNotifications.TargetId, envLineTargetId, StringComparison.Ordinal))
            {
                configToSave = configToSave with
                {
                    LineNotifications = configToSave.LineNotifications with
                    {
                        TargetId = "configured-via-env-variable"
                    }
                };
            }

            // Atomic write: temp file → rename → Python hot-reload via mtime (DEC_001 Measure 5)
            var tempPath = ConfigPath + ".tmp";
            await using (var stream = File.Create(tempPath))
                await JsonSerializer.SerializeAsync(stream, configToSave, JsonOpts, ct);

            File.Move(tempPath, ConfigPath, overwrite: true);
            logger.LogInformation("config.json saved atomically");
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public void Dispose() => _fileLock.Dispose();

    private static AppConfig DefaultConfig() => new()
    {
        CameraUrl = "rtsp://admin:password@192.168.1.100:554/stream1"
    };
}
