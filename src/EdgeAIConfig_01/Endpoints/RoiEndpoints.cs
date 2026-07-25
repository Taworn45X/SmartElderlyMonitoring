using EdgeAIConfig_01.Models;
using EdgeAIConfig_01.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;

namespace EdgeAIConfig_01.Endpoints
{
    public static class RoiEndpoints
    {
        public static void MapRoiEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/api/roi");

            // GET /api/roi - List all Hazard Zones
            group.MapGet("/", (SqliteDatabaseService db) =>
            {
                var list = new List<RoiPolygonModel>();
                using var conn = db.CreateConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT polygon_id, camera_id, zone_name, vertices_json, is_active, margin_buffer_px, min_dwell_frames, occlusion_policy, created_at FROM roi_polygons ORDER BY created_at DESC;";
                
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new RoiPolygonModel
                    {
                        PolygonId = reader.GetString(0),
                        CameraId = reader.GetString(1),
                        ZoneName = reader.GetString(2),
                        VerticesJson = reader.GetString(3),
                        IsActive = reader.GetInt32(4) == 1,
                        MarginBufferPx = reader.GetDouble(5),
                        MinDwellFrames = reader.GetInt32(6),
                        OcclusionPolicy = reader.GetString(7),
                        CreatedAt = reader.GetString(8)
                    });
                }
                return Results.Ok(list);
            });

            // POST /api/roi - Create new Hazard Zone
            group.MapPost("/", (RoiPolygonModel model, SqliteDatabaseService db) =>
            {
                if (string.IsNullOrWhiteSpace(model.PolygonId))
                    model.PolygonId = Guid.NewGuid().ToString();

                using var conn = db.CreateConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO roi_polygons (polygon_id, camera_id, zone_name, vertices_json, is_active, margin_buffer_px, min_dwell_frames, occlusion_policy, created_at)
                    VALUES (@id, @cam, @name, @vert, @active, @buf, @dwell, @occ, @created);
                ";
                cmd.Parameters.AddWithValue("@id", model.PolygonId);
                cmd.Parameters.AddWithValue("@cam", model.CameraId ?? "cam_01");
                cmd.Parameters.AddWithValue("@name", model.ZoneName ?? "เขตอันตราย");
                cmd.Parameters.AddWithValue("@vert", model.VerticesJson ?? "[]");
                cmd.Parameters.AddWithValue("@active", model.IsActive ? 1 : 0);
                cmd.Parameters.AddWithValue("@buf", model.MarginBufferPx);
                cmd.Parameters.AddWithValue("@dwell", model.MinDwellFrames);
                cmd.Parameters.AddWithValue("@occ", model.OcclusionPolicy ?? "ANKLE_FALLBACK_HIP");
                cmd.Parameters.AddWithValue("@created", DateTime.Now.ToString("o"));

                cmd.ExecuteNonQuery();
                return Results.Created($"/api/roi/{model.PolygonId}", model);
            });

            // DELETE /api/roi/{id} - Delete Hazard Zone
            group.MapDelete("/{id}", (string id, SqliteDatabaseService db) =>
            {
                using var conn = db.CreateConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM roi_polygons WHERE polygon_id = @id;";
                cmd.Parameters.AddWithValue("@id", id);
                int rows = cmd.ExecuteNonQuery();
                
                return rows > 0 ? Results.NoContent() : Results.NotFound();
            });

            // POST /api/roi/{id}/toggle - Toggle Active Status
            group.MapPost("/{id}/toggle", (string id, SqliteDatabaseService db) =>
            {
                using var conn = db.CreateConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE roi_polygons SET is_active = CASE WHEN is_active = 1 THEN 0 ELSE 1 END WHERE polygon_id = @id;";
                cmd.Parameters.AddWithValue("@id", id);
                int rows = cmd.ExecuteNonQuery();

                return rows > 0 ? Results.Ok(new { message = "ROI status toggled successfully." }) : Results.NotFound();
            });
        }
    }
}
