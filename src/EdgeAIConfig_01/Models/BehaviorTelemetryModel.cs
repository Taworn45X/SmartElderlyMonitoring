using System.Text.Json.Serialization;

namespace EdgeAIConfig_01.Models
{
    public class BehaviorTelemetryModel
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("alert_id")]
        public string? AlertId { get; set; }

        [JsonPropertyName("timestamp")]
        public string Timestamp { get; set; } = DateTime.Now.ToString("o");

        [JsonPropertyName("keypoints_json")]
        public string KeypointsJson { get; set; } = "[]";

        [JsonPropertyName("bbox_json")]
        public string BboxJson { get; set; } = "[]";

        [JsonPropertyName("aspect_ratio")]
        public double AspectRatio { get; set; }

        [JsonPropertyName("velocity_hip")]
        public double VelocityHip { get; set; }

        [JsonPropertyName("torso_angle")]
        public double TorsoAngle { get; set; }

        [JsonPropertyName("label")]
        public string Label { get; set; } = "NORMAL";

        [JsonPropertyName("is_verified_label")]
        public int IsVerifiedLabel { get; set; } = 0;

        [JsonPropertyName("created_at")]
        public string CreatedAt { get; set; } = DateTime.Now.ToString("o");
    }
}
