using EdgeAIConfig_01.Models;
using EdgeAIConfig_01.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using System;
using System.Collections.Generic;

namespace EdgeAIConfig_01.Endpoints
{
    public static class MlEndpoints
    {
        public static void MapMlEndpoints(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/api/ml");

            // GET /api/ml/export-dataset - Dump ML Training Dataset (JSON)
            group.MapGet("/export-dataset", (SqliteDatabaseService db, string? label, int? limit) =>
            {
                var list = new List<BehaviorTelemetryModel>();
                using var conn = db.CreateConnection();
                using var cmd = conn.CreateCommand();
                
                string query = "SELECT id, alert_id, timestamp, keypoints_json, bbox_json, aspect_ratio, velocity_hip, torso_angle, label, is_verified_label, created_at FROM behavior_telemetry";
                if (!string.IsNullOrWhiteSpace(label))
                {
                    query += " WHERE label = @label";
                    cmd.Parameters.AddWithValue("@label", label);
                }
                query += " ORDER BY id DESC LIMIT @limit;";
                cmd.Parameters.AddWithValue("@limit", limit ?? 5000);

                cmd.CommandText = query;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new BehaviorTelemetryModel
                    {
                        Id = reader.GetInt64(0),
                        AlertId = reader.IsDBNull(1) ? null : reader.GetString(1),
                        Timestamp = reader.GetString(2),
                        KeypointsJson = reader.GetString(3),
                        BboxJson = reader.GetString(4),
                        AspectRatio = reader.GetDouble(5),
                        VelocityHip = reader.GetDouble(6),
                        TorsoAngle = reader.GetDouble(7),
                        Label = reader.GetString(8),
                        IsVerifiedLabel = reader.GetInt32(9),
                        CreatedAt = reader.GetString(10)
                    });
                }

                return Results.Ok(new
                {
                    total_records = list.Count,
                    export_timestamp = DateTime.Now.ToString("o"),
                    dataset = list
                });
            });

            // POST /api/ml/telemetry - Record Skeleton & Behavior Telemetry
            group.MapPost("/telemetry", (BehaviorTelemetryModel model, SqliteDatabaseService db) =>
            {
                using var conn = db.CreateConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    INSERT INTO behavior_telemetry (alert_id, timestamp, keypoints_json, bbox_json, aspect_ratio, velocity_hip, torso_angle, label, is_verified_label, created_at)
                    VALUES (@alert_id, @ts, @kpts, @bbox, @ar, @vhip, @angle, @label, @verified, @created);
                ";
                cmd.Parameters.AddWithValue("@alert_id", (object?)model.AlertId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@ts", model.Timestamp ?? DateTime.Now.ToString("o"));
                cmd.Parameters.AddWithValue("@kpts", model.KeypointsJson ?? "[]");
                cmd.Parameters.AddWithValue("@bbox", model.BboxJson ?? "[]");
                cmd.Parameters.AddWithValue("@ar", model.AspectRatio);
                cmd.Parameters.AddWithValue("@vhip", model.VelocityHip);
                cmd.Parameters.AddWithValue("@angle", model.TorsoAngle);
                cmd.Parameters.AddWithValue("@label", model.Label ?? "NORMAL");
                cmd.Parameters.AddWithValue("@verified", model.IsVerifiedLabel);
                cmd.Parameters.AddWithValue("@created", DateTime.Now.ToString("o"));

                cmd.ExecuteNonQuery();
                return Results.Ok(new { message = "Behavior telemetry recorded successfully." });
            });

            // POST /api/ml/verify-label - Human Label Verification
            group.MapPost("/verify-label", (long id, string verifiedLabel, SqliteDatabaseService db) =>
            {
                using var conn = db.CreateConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE behavior_telemetry SET label = @label, is_verified_label = 1 WHERE id = @id;";
                cmd.Parameters.AddWithValue("@label", verifiedLabel);
                cmd.Parameters.AddWithValue("@id", id);
                int rows = cmd.ExecuteNonQuery();

                return rows > 0 ? Results.Ok(new { message = "Label verified successfully." }) : Results.NotFound();
            });
        }
    }
}
