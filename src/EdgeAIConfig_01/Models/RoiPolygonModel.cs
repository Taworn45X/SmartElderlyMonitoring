using System.Text.Json.Serialization;

namespace EdgeAIConfig_01.Models
{
    public class RoiPolygonModel
    {
        [JsonPropertyName("polygon_id")]
        public string PolygonId { get; set; } = Guid.NewGuid().ToString();

        [JsonPropertyName("camera_id")]
        public string CameraId { get; set; } = "cam_01";

        [JsonPropertyName("zone_name")]
        public string ZoneName { get; set; } = "เขตเสี่ยงอันตราย";

        [JsonPropertyName("vertices_json")]
        public string VerticesJson { get; set; } = "[]";

        [JsonPropertyName("is_active")]
        public bool IsActive { get; set; } = true;

        [JsonPropertyName("margin_buffer_px")]
        public double MarginBufferPx { get; set; } = 15.0;

        [JsonPropertyName("min_dwell_frames")]
        public int MinDwellFrames { get; set; } = 5;

        [JsonPropertyName("occlusion_policy")]
        public string OcclusionPolicy { get; set; } = "ANKLE_FALLBACK_HIP";

        [JsonPropertyName("created_at")]
        public string CreatedAt { get; set; } = DateTime.Now.ToString("o");
    }
}
