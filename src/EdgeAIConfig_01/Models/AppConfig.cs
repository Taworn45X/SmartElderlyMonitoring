using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace EdgeAIConfig_01.Models;

/// <summary>Root configuration persisted to config.json.</summary>
public sealed record AppConfig
{
    [Required]
    // DEC_004: whitelist rtsp/http schemes + block whitespace to prevent FFmpeg argument injection
    [RegularExpression(@"^(rtsp|rtsps|http|https)://\S+$",
        ErrorMessage = "CameraUrl must start with rtsp://, rtsps://, http://, or https:// and must not contain whitespace.")]
    [JsonPropertyName("camera_url")]
    public required string CameraUrl { get; init; }

    [JsonPropertyName("model_settings")]
    public ModelSettings ModelSettings { get; init; } = new();

    [JsonPropertyName("behavior_rules")]
    public BehaviorRules BehaviorRules { get; init; } = new();

    [JsonPropertyName("line_notifications")]
    public LineNotificationSettings LineNotifications { get; init; } = new();
}

/// <summary>YOLOv8 inference model parameters.</summary>
public sealed record ModelSettings
{
    [JsonPropertyName("model_name")]
    public string ModelName { get; init; } = "yolov8n-pose.onnx";

    [Range(0.0, 1.0)]
    [JsonPropertyName("confidence_threshold")]
    public double ConfidenceThreshold { get; init; } = 0.50;

    [Range(0.0, 1.0)]
    [JsonPropertyName("iou_threshold")]
    public double IouThreshold { get; init; } = 0.45;

    [Range(160, 1280)]
    [JsonPropertyName("inference_resolution")]
    public int InferenceResolution { get; init; } = 320;
}

/// <summary>Behaviour detection rules applied by the inference engine.</summary>
public sealed record BehaviorRules
{
    // Detection defaults are OFF — the operator explicitly enables each behavior
    // from the web UI after installing the box.
    [JsonPropertyName("detect_fall")]
    public bool DetectFall { get; init; } = false;

    [JsonPropertyName("detect_inactivity")]
    public bool DetectInactivity { get; init; } = false;

    [Range(1, 3600)]
    [JsonPropertyName("inactivity_timeout_seconds")]
    public int InactivityTimeoutSeconds { get; init; } = 300;

    [Range(5, 3600)]
    [JsonPropertyName("alert_cooldown_seconds")]
    public int AlertCooldownSeconds { get; init; } = 60;

    [Range(10.0, 90.0)]
    [JsonPropertyName("fall_angle_threshold_degrees")]
    public double FallAngleThresholdDegrees { get; init; } = 55.0;

    [Range(0.0, 1.0)]
    [JsonPropertyName("min_keypoint_confidence")]
    public double MinKeypointConfidence { get; init; } = 0.35;

    [Range(10, 1000)]
    [JsonPropertyName("motion_threshold")]
    public int MotionThreshold { get; init; } = 100;

    [JsonPropertyName("active_roi")]
    public RegionOfInterest ActiveRoi { get; init; } = new();
}

/// <summary>LINE Messaging API push notification settings.</summary>
public sealed record LineNotificationSettings
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; init; } = false;

    /// Channel Access Token from LINE Developers console.
    /// Prefer LINE_CHANNEL_ACCESS_TOKEN env var to keep token off disk.
    [MaxLength(200)]
    [JsonPropertyName("channel_access_token")]
    public string ChannelAccessToken { get; init; } = "";

    /// LINE User ID (Uxxxxx) or Group ID (Cxxxxx) to push messages to.
    /// Prefer LINE_TARGET_ID env var to keep it off disk.
    [MaxLength(100)]
    [RegularExpression(@"^$|^[UCR][0-9A-Za-z]{32,}$",
        ErrorMessage = "TargetId must be a LINE User ID (U...), Group ID (C...), or Room ID (R...).")]
    [JsonPropertyName("target_id")]
    public string TargetId { get; init; } = "";

    [JsonPropertyName("notify_on_fall")]
    public bool NotifyOnFall { get; init; } = true;

    [JsonPropertyName("notify_on_inactivity")]
    public bool NotifyOnInactivity { get; init; } = true;
}

/// <summary>Normalised region of interest (0.0–1.0 per axis).</summary>
public sealed record RegionOfInterest
{
    [Range(0.0, 1.0)] [JsonPropertyName("x_min")] public double XMin { get; init; } = 0.0;
    [Range(0.0, 1.0)] [JsonPropertyName("y_min")] public double YMin { get; init; } = 0.0;
    [Range(0.0, 1.0)] [JsonPropertyName("x_max")] public double XMax { get; init; } = 1.0;
    [Range(0.0, 1.0)] [JsonPropertyName("y_max")] public double YMax { get; init; } = 1.0;
}
