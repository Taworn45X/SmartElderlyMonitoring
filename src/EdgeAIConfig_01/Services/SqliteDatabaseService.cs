using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace EdgeAIConfig_01.Services
{
    public class SqliteDatabaseService
    {
        private readonly string _connectionString;
        private readonly ILogger<SqliteDatabaseService> _logger;

        public SqliteDatabaseService(ILogger<SqliteDatabaseService> logger)
        {
            _logger = logger;
            var dbPath = ResolveDatabasePath();
            var dbDirectory = Path.GetDirectoryName(dbPath);
            if (!string.IsNullOrWhiteSpace(dbDirectory))
                Directory.CreateDirectory(dbDirectory);

            _connectionString = $"Data Source={dbPath};Cache=Shared;";
            _logger.LogInformation("Using SQLite database at {DatabasePath}", dbPath);

            InitializeDatabase();
        }

        private static string ResolveDatabasePath()
        {
            var configuredDbPath = Environment.GetEnvironmentVariable("EDGE_AI_DB_PATH");
            if (!string.IsNullOrWhiteSpace(configuredDbPath))
                return Path.GetFullPath(configuredDbPath);

            var configuredConfigPath = Environment.GetEnvironmentVariable("EDGE_AI_CONFIG_PATH");
            if (!string.IsNullOrWhiteSpace(configuredConfigPath))
            {
                var configDirectory = Path.GetDirectoryName(
                    Path.GetFullPath(configuredConfigPath));
                if (!string.IsNullOrWhiteSpace(configDirectory))
                    return Path.Combine(configDirectory, "edgeai.db");
            }

            return Path.Combine(AppContext.BaseDirectory, "edgeai.db");
        }

        private void InitializeDatabase()
        {
            try
            {
                using var connection = new SqliteConnection(_connectionString);
                connection.Open();

                // Enable WAL mode for high concurrency between C# Web API and Python Inference Engine
                using (var walCmd = connection.CreateCommand())
                {
                    walCmd.CommandText = "PRAGMA journal_mode=WAL;";
                    walCmd.ExecuteNonQuery();
                }

                // 1. Alerts table (Web Dashboard History)
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        CREATE TABLE IF NOT EXISTS alerts (
                            id TEXT PRIMARY KEY,
                            event_type TEXT NOT NULL,
                            timestamp TEXT NOT NULL,
                            confidence REAL NOT NULL,
                            image_path TEXT NOT NULL,
                            status TEXT DEFAULT 'Pending',
                            acknowledged_at TEXT NULL
                        );
                        CREATE INDEX IF NOT EXISTS idx_alerts_timestamp ON alerts(timestamp DESC);
                        CREATE INDEX IF NOT EXISTS idx_alerts_event_type ON alerts(event_type);
                    ";
                    cmd.ExecuteNonQuery();
                }

                // 2. Behavior Telemetry table (ML Training Data Collector)
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        CREATE TABLE IF NOT EXISTS behavior_telemetry (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            alert_id TEXT NULL,
                            timestamp TEXT NOT NULL,
                            keypoints_json TEXT NOT NULL,
                            bbox_json TEXT NOT NULL,
                            aspect_ratio REAL NOT NULL,
                            velocity_hip REAL NOT NULL,
                            torso_angle REAL NOT NULL,
                            label TEXT NOT NULL,
                            is_verified_label INTEGER DEFAULT 0,
                            created_at TEXT DEFAULT CURRENT_TIMESTAMP
                        );
                        CREATE INDEX IF NOT EXISTS idx_telemetry_label ON behavior_telemetry(label);
                    ";
                    cmd.ExecuteNonQuery();
                }

                // 3. ROI Hazard Zones table (Region of Interest Polygons)
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = @"
                        CREATE TABLE IF NOT EXISTS roi_polygons (
                            polygon_id TEXT PRIMARY KEY,
                            camera_id TEXT NOT NULL DEFAULT 'cam_01',
                            zone_name TEXT NOT NULL,
                            vertices_json TEXT NOT NULL,
                            is_active INTEGER DEFAULT 1,
                            margin_buffer_px REAL DEFAULT 15.0,
                            min_dwell_frames INTEGER DEFAULT 5,
                            occlusion_policy TEXT DEFAULT 'ANKLE_FALLBACK_HIP',
                            created_at TEXT DEFAULT CURRENT_TIMESTAMP
                        );
                    ";
                    cmd.ExecuteNonQuery();
                }


                _logger.LogInformation("SQLite database initialized successfully with WAL mode.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize SQLite database.");
            }
        }

        public SqliteConnection CreateConnection()
        {
            var conn = new SqliteConnection(_connectionString);
            conn.Open();
            return conn;
        }
    }
}
