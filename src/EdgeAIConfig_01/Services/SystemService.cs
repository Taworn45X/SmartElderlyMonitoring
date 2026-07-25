using System.Diagnostics;
using EdgeAIConfig_01.Models;

namespace EdgeAIConfig_01.Services;

public sealed class SystemService(
    TelemetryBroadcastService telemetryService,
    ILogger<SystemService> logger)
    : ISystemService
{
    private static readonly string VersionFilePath =
        Environment.GetEnvironmentVariable("EDGE_AI_VERSION_FILE")
        ?? Path.Combine(AppContext.BaseDirectory, "VERSION");

    public async Task<SystemStatusResponse> GetStatusAsync(CancellationToken ct = default)
    {
        // Run all three Linux reads concurrently — wifi-ap-setup skill: Pi 5 Bookworm paths
        var telemetry = telemetryService.GetStatus();
        var tempTask   = ReadCpuTempAsync(ct);
        var memTask    = ReadMemFreeMbAsync(ct);
        var cpuTask    = ReadCpuUsageAsync(ct);

        await Task.WhenAll(tempTask, memTask, cpuTask).ConfigureAwait(false);

        // CameraConnected and InferenceActive are distinct states: the worker sends
        // heartbeats while waiting for the camera, so "AI running, camera not yet up"
        // (e.g. Pi booted before the camera) is reported truthfully to the dashboard.
        return new SystemStatusResponse(
            CpuTemperatureCelsius : tempTask.Result,
            CpuUsagePercent       : cpuTask.Result,
            MemoryFreeMb          : (long)memTask.Result,
            CameraConnected       : telemetry.IsCameraConnected,
            InferenceActive       : telemetry.IsPiConnected,
            Fps                   : telemetry.Fps);

    }

    public Task<HealthResponse> GetHealthAsync(CancellationToken ct = default) =>
        Task.FromResult(new HealthResponse("ok", ReadRunningVersion()));

    public Task<VersionResponse> GetVersionAsync(CancellationToken ct = default) =>
        Task.FromResult(new VersionResponse(ReadRunningVersion()));

    public async Task ExecuteActionAsync(string action, CancellationToken ct = default)
    {
        // wifi-ap-setup skill Section 2: sudoers NOPASSWD must be configured on Pi 5 (DEC_001 Measure 2)
        // DEC_004: use -n (non-interactive) so sudo fails fast instead of blocking on password prompt
        // DEC_004: use ArgumentList (not Arguments string) to prevent shell injection
        var psi = new ProcessStartInfo("sudo")
        {
            UseShellExecute       = false,
            RedirectStandardError = true,
            CreateNoWindow        = true,
        };
        psi.ArgumentList.Add("-n");

        switch (action)
        {
            case "start_inference":
            case "stop_inference":
            case "restart_inference":
                // start/stop/restart the systemd unit that runs the Python AI worker
                psi.ArgumentList.Add("systemctl");
                psi.ArgumentList.Add(action.Split('_')[0]); // start | stop | restart
                psi.ArgumentList.Add("edge-ai-inference.service");
                break;
            case "reboot_pi":
                psi.ArgumentList.Add("reboot");
                break;
            default:
                throw new ArgumentException($"Unknown action: {action}", nameof(action));
        }

        logger.LogInformation("Executing system action: {Action}", action);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process for action: {action}");

        // reboot_pi will never return — fire and forget after confirming process started
        if (action == "reboot_pi") return;

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        if (proc.ExitCode != 0)
        {
            var stderr = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"sudo action '{action}' failed (exit {proc.ExitCode}): {stderr.Trim()}");
        }

        logger.LogInformation("System action completed: {Action}", action);
    }

    public Task<IReadOnlyList<string>> GetAvailableModelsAsync(CancellationToken ct = default)
    {
        // Models live in the AI repo or shared /opt/edge-ai/models
        var candidates = new List<string>();
        var envDir = Environment.GetEnvironmentVariable("EDGE_AI_MODELS_DIR");
        if (!string.IsNullOrWhiteSpace(envDir)) candidates.Add(envDir);
        candidates.Add("/opt/edge-ai/models");
        candidates.Add("/home/thawornpi5/Desktop/edge_ai/models");
        candidates.Add("/home/thawornpi5/EdgeAIConfig/models");
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "models"));
        candidates.Add("models");

        var allFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in candidates)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.onnx"))
                {
                    var name = Path.GetFileName(file);
                    if (!string.IsNullOrWhiteSpace(name))
                        allFiles.Add(name);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to enumerate models in {Dir}", dir);
            }
        }

        var sorted = allFiles.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
        logger.LogInformation("Found total {Count} unique model(s)", sorted.Count);
        return Task.FromResult<IReadOnlyList<string>>(sorted);
    }


    private static string ReadRunningVersion()
    {
        try
        {
            if (File.Exists(VersionFilePath))
            {
                var raw = File.ReadAllText(VersionFilePath).Trim();
                if (!string.IsNullOrWhiteSpace(raw))
                    return raw;
            }
        }
        catch
        {
            // Fall back to assembly metadata below.
        }

        return typeof(SystemService).Assembly.GetName().Version?.ToString() ?? "unknown";
    }

    // ── Linux /sys + /proc readers ────────────────────────────────────────────

    private static async Task<double> ReadCpuTempAsync(CancellationToken ct)
    {
        try
        {
            var raw = await File.ReadAllTextAsync("/sys/class/thermal/thermal_zone0/temp", ct);
            if (double.TryParse(raw.Trim(), out var milliC))
                return Math.Round(milliC / 1000.0, 1);
        }
        catch { }
        return 0.0;
    }

    private static async Task<double> ReadMemFreeMbAsync(CancellationToken ct)
    {
        try
        {
            var lines = await File.ReadAllLinesAsync("/proc/meminfo", ct);
            foreach (var line in lines)
            {
                if (line.StartsWith("MemAvailable:", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && double.TryParse(parts[1], out var kb))
                        return Math.Round(kb / 1024.0, 1);
                }
            }
        }
        catch { }
        return 0.0;
    }

    private static async Task<double> ReadCpuUsageAsync(CancellationToken ct)
    {
        try
        {
            var line1 = await ReadProcStatLineAsync(ct);
            await Task.Delay(100, ct);
            var line2 = await ReadProcStatLineAsync(ct);

            if (line1 != null && line2 != null)
            {
                var (idle1, total1) = ParseProcStat(line1);
                var (idle2, total2) = ParseProcStat(line2);
                var totalDiff = total2 - total1;
                var idleDiff  = idle2 - idle1;

                if (totalDiff > 0)
                {
                    var usage = (1.0 - (double)idleDiff / totalDiff) * 100.0;
                    return Math.Round(Math.Max(0.0, Math.Min(100.0, usage)), 1);
                }
            }
        }
        catch { }
        return 0.0;
    }

    private static async Task<string?> ReadProcStatLineAsync(CancellationToken ct)
    {
        using var reader = new StreamReader("/proc/stat");
        return await reader.ReadLineAsync(ct);
    }

    private static (long Idle, long Total) ParseProcStat(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || parts[0] != "cpu") return (0, 0);

        long user   = long.Parse(parts[1]);
        long nice   = long.Parse(parts[2]);
        long system = long.Parse(parts[3]);
        long idle   = long.Parse(parts[4]);
        long iowait = parts.Length > 5 ? long.Parse(parts[5]) : 0;
        long irq    = parts.Length > 6 ? long.Parse(parts[6]) : 0;
        long softirq= parts.Length > 7 ? long.Parse(parts[7]) : 0;

        long total = user + nice + system + idle + iowait + irq + softirq;
        return (idle + iowait, total);
    }
}
