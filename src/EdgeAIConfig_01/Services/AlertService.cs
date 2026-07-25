using System.Text.Json;
using EdgeAIConfig_01.Models;

namespace EdgeAIConfig_01.Services;

public sealed class AlertService : IDisposable
{
    /// <summary>Default number of entries returned to the UI; full history stays on disk.</summary>
    public const int DefaultQueryLimit = 10;
    private static readonly HashSet<string> AlertStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "fall", "danger_zone", "inactivity"
    };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true
    };

    private readonly ILogger<AlertService> _logger;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly string _alertsFile;
    private string? _latchedStatus;

    public int SnapshotRetentionDays { get; set; } = 30;

    public AlertService(ILogger<AlertService> logger, IWebHostEnvironment environment)
        : this(logger, ResolveStorageRoot(environment.ContentRootPath)) { }

    public AlertService(ILogger<AlertService> logger, string storageRoot)
    {
        _logger = logger;
        StorageRoot = storageRoot;
        SnapshotsPath = Path.Combine(storageRoot, "snapshots");
        _alertsFile = Path.Combine(storageRoot, "alerts.json");
        Directory.CreateDirectory(SnapshotsPath);
    }

    public string StorageRoot { get; }
    public string SnapshotsPath { get; }

    public async Task AddAlertAsync(
        string eventType,
        string status,
        string description,
        string base64Image,
        double fps,
        CancellationToken ct = default)
    {
        await AddAlertAsync(eventType, status, description, DecodeBase64Image(base64Image), fps, null, ct);
    }

    public async Task AddAlertAsync(
        string eventType,
        string status,
        string description,
        byte[] jpegImage,
        double fps,
        CancellationToken ct = default)
    {
        await AddAlertAsync(eventType, status, description, jpegImage, fps, null, ct);
    }

    public async Task AddAlertAsync(
        string eventType,
        string status,
        string description,
        byte[] jpegImage,
        double fps,
        DateTime? customTimestamp = null,
        CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            await AddAlertUnlockedAsync(
                eventType, status, description, jpegImage, fps, customTimestamp, ct);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task<bool> ProcessTelemetryAsync(string json, byte[]? latestFrame = null, CancellationToken ct = default)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("status", out var statusProperty)) return false;

        var eventType = statusProperty.GetString()?.ToLowerInvariant() ?? "normal";
        if (!AlertStatuses.Contains(eventType))
        {
            await _fileLock.WaitAsync(ct);
            try
            {
                _latchedStatus = null;
            }
            finally
            {
                _fileLock.Release();
            }
            return false;
        }

        byte[]? image = latestFrame;
        if (image is null && root.TryGetProperty("image", out var imageProperty))
        {
            var base64Image = imageProperty.GetString();
            if (!string.IsNullOrWhiteSpace(base64Image)) image = DecodeBase64Image(base64Image);
        }
        if (image is null) return false;
        var fps = root.TryGetProperty("fps", out var fpsProperty) && fpsProperty.TryGetDouble(out var value) ? value : 0;
        var (status, description) = Describe(eventType);

        // The transition check and persistence must share one lock. Otherwise two
        // telemetry messages can both observe an empty latch and create duplicates.
        await _fileLock.WaitAsync(ct);
        try
        {
            if (string.Equals(_latchedStatus, eventType, StringComparison.OrdinalIgnoreCase)) return false;
            await AddAlertUnlockedAsync(eventType, status, description, image, fps, null, ct);
            _latchedStatus = eventType;
            return true;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    /// <summary>
    /// Returns the newest alerts first. <paramref name="limit"/> caps the result size
    /// (default <see cref="DefaultQueryLimit"/>); date filters apply before the cap.
    /// The full history (up to 10,000 entries) remains stored on the device.
    /// </summary>
    public async Task<IReadOnlyList<AlertLog>> GetAlertsAsync(DateTime? startDate = null, DateTime? endDate = null, int? limit = null, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            var allAlerts = await ReadAlertsUnlockedAsync(ct);
            var take = Math.Clamp(limit ?? DefaultQueryLimit, 1, 1000);

            var query = allAlerts.AsEnumerable();
            if (startDate != null)
            {
                query = query.Where(a => a.Timestamp >= startDate.Value);
            }
            if (endDate != null)
            {
                query = query.Where(a => a.Timestamp <= endDate.Value);
            }
            return query.Take(take).ToList();
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async Task ClearAlertsAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct);
        try
        {
            if (Directory.Exists(SnapshotsPath))
            {
                foreach (var file in Directory.EnumerateFiles(SnapshotsPath)) File.Delete(file);
            }
            await WriteAlertsUnlockedAsync([], ct);
            _latchedStatus = null;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private async Task<List<AlertLog>> ReadAlertsUnlockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_alertsFile)) return [];
        await using var stream = File.OpenRead(_alertsFile);
        return await JsonSerializer.DeserializeAsync<List<AlertLog>>(stream, JsonOptions, ct) ?? [];
    }

    private async Task AddAlertUnlockedAsync(
        string eventType,
        string status,
        string description,
        byte[] jpegImage,
        double fps,
        DateTime? customTimestamp,
        CancellationToken ct)
    {
        Directory.CreateDirectory(SnapshotsPath);
        var now = customTimestamp ?? DateTime.UtcNow;
        var id = Guid.NewGuid().ToString("N");
        var fileName = $"{now:yyyyMMdd_HHmmssfff}_{eventType}_{id[..8]}.jpg";
        var snapshotPath = Path.Combine(SnapshotsPath, fileName);
        await File.WriteAllBytesAsync(snapshotPath, jpegImage, ct);

        var alerts = await ReadAlertsUnlockedAsync(ct);

        // Insert in chronological order (newest first)
        var insertIdx = 0;
        while (insertIdx < alerts.Count && alerts[insertIdx].Timestamp > now)
        {
            insertIdx++;
        }
        alerts.Insert(insertIdx, new AlertLog(
            id, now, eventType, status, description,
            $"/alerts/snapshots/{fileName}", fps));

        // Clean up snapshots older than SnapshotRetentionDays, clear their snapshot url in json
        var retentionCutoff = DateTime.UtcNow.AddDays(-SnapshotRetentionDays);
        for (int i = 0; i < alerts.Count; i++)
        {
            var alert = alerts[i];
            if (alert.Timestamp < retentionCutoff && !string.IsNullOrEmpty(alert.SnapshotUrl))
            {
                DeleteSnapshot(alert.SnapshotUrl);
                alerts[i] = alert with { SnapshotUrl = "" };
            }
        }

        // Cap the text logs at 10,000 to prevent infinite disk growth
        const int MaxLogEntries = 10_000;
        if (alerts.Count > MaxLogEntries)
        {
            foreach (var expired in alerts.Skip(MaxLogEntries))
            {
                DeleteSnapshot(expired.SnapshotUrl);
            }
            alerts.RemoveRange(MaxLogEntries, alerts.Count - MaxLogEntries);
        }

        await WriteAlertsUnlockedAsync(alerts, ct);
    }

    private async Task WriteAlertsUnlockedAsync(List<AlertLog> alerts, CancellationToken ct)
    {
        Directory.CreateDirectory(StorageRoot);
        var tempFile = _alertsFile + ".tmp";
        await using (var stream = File.Create(tempFile))
        {
            await JsonSerializer.SerializeAsync(stream, alerts, JsonOptions, ct);
        }
        File.Move(tempFile, _alertsFile, overwrite: true);
    }

    private void DeleteSnapshot(string snapshotUrl)
    {
        var path = Path.Combine(SnapshotsPath, Path.GetFileName(snapshotUrl));
        if (File.Exists(path)) File.Delete(path);
    }

    private static byte[] DecodeBase64Image(string image)
    {
        var comma = image.IndexOf(',');
        var payload = image.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0
            ? image[(comma + 1)..]
            : image;
        return Convert.FromBase64String(payload);
    }

    private static (string Status, string Description) Describe(string eventType) => eventType switch
    {
        "fall" => ("FALL", "ตรวจพบการหกล้ม"),
        "danger_zone" => ("DANGER_ZONE", "ตรวจพบบุคคลในพื้นที่อันตราย"),
        "inactivity" => ("INACTIVE", "ตรวจพบการแน่นิ่งผิดปกติ"),
        _ => (eventType.ToUpperInvariant(), eventType)
    };

    private static string ResolveStorageRoot(string contentRoot)
    {
        var configured = Environment.GetEnvironmentVariable("EDGE_AI_ALERTS_ROOT");
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        if (OperatingSystem.IsLinux())
        {
            const string piRoot = "/var/lib/edge-ai/alerts";
            try
            {
                Directory.CreateDirectory(piRoot);
                return piRoot;
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return Path.Combine(contentRoot, "alerts");
    }

    public void Dispose() => _fileLock.Dispose();
}
