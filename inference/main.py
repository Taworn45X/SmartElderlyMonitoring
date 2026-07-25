"""
Edge AI Inference Main Loop
~~~~~~~~~~~~~~~~~~~~~~~~~~~~

Handles RTSP camera ingestion, motion gating, ONNX YOLOv8-pose inference,
multi-person behavior analysis (Fall, Inactivity, Danger Zone), and C# Web API alerting.
"""

from __future__ import annotations

from concurrent.futures import Future, ThreadPoolExecutor
import json
import logging
import os
import queue
import sys
import threading
import time
from pathlib import Path
import cv2
import numpy as np
import requests

# Add repository root to path so we can import modules
sys.path.append(str(Path(__file__).parent.parent))

from inference.config import (
    RuntimeConfigLoader,
    RuntimeConfig,
    RegionOfInterest,
    describe_camera_endpoint,
)
from inference.cadence import AdaptiveInferenceCadence
from inference.detector import PoseDetector
from utils.cloud_storage import upload_image

# Configure logging
logging.basicConfig(
    level=logging.INFO,
    format="%(asctime)s [%(levelname)s] %(threadName)s: %(message)s",
    handlers=[logging.StreamHandler(sys.stdout)]
)
logger = logging.getLogger("edge_ai")


def _connect_websocket(url: str, **kwargs):
    """Load the optional WebSocket client only when telemetry is enabled."""
    from websockets.sync.client import connect

    return connect(url, **kwargs)


def resolve_model_path(models_dir: Path, config: RuntimeConfig) -> Path:
    """Resolve the ONNX model path from config first, then from known local fallbacks."""
    candidates: list[Path] = []

    configured_name = (config.model_settings.model_name or "").strip()
    if configured_name:
        candidates.append(models_dir / configured_name)

    candidates.extend([
        models_dir / "yolov8n-pose.onnx",
        models_dir / "best.onnx",
        models_dir / "best_320.onnx",
        models_dir / "best_s.onnx",
        models_dir / "best_s_v5.onnx",
    ])

    seen: set[Path] = set()
    for candidate in candidates:
        if candidate in seen:
            continue
        seen.add(candidate)
        if candidate.exists():
            logger.info("Resolved pose model: %s", candidate)
            return candidate

    raise FileNotFoundError(
        f"No pose estimation model found in {models_dir}. Tried: "
        + ", ".join(str(p.name) for p in candidates)
    )


class WebSocketTelemetrySender:
    """Thread-safe WebSocket sender that sends real-time coordinates using a single background worker thread."""
    def __init__(self, api_base: str):
        ws_base = api_base.replace("http://", "ws://").replace("https://", "wss://")
        self.url = f"{ws_base}/ws/telemetry"
        self._queue = queue.Queue(maxsize=2)
        self._stop_event = threading.Event()
        self._thread = threading.Thread(target=self._worker, name="TelemetryWorker", daemon=True)
        self._thread.start()

    def send(self, telemetry_data: dict) -> None:
        # If queue is full, drop the oldest item to prevent lag accumulation
        try:
            if self._queue.full():
                self._queue.get_nowait()
        except queue.Empty:
            pass
        
        try:
            self._queue.put_nowait(telemetry_data)
        except queue.Full:
            pass

    def _worker(self) -> None:
        ws = None
        while not self._stop_event.is_set():
            try:
                try:
                    telemetry_data = self._queue.get(timeout=0.1)
                except queue.Empty:
                    continue

                if ws is None:
                    logger.info("Connecting to C# telemetry WebSocket at %s...", self.url)
                    ws = _connect_websocket(self.url, close_timeout=1.0)

                ws.send(json.dumps(telemetry_data))
                self._queue.task_done()
            except Exception as e:
                logger.debug("Failed to send WebSocket telemetry: %s. Resetting connection.", e)
                if ws is not None:
                    try:
                        ws.close()
                    except:
                        pass
                    ws = None
                time.sleep(0.5)


class HttpJpegFramePusher:
    """Non-blocking, keep-alive JPEG uploader with a single in-flight frame."""
    def __init__(self, api_base: str, session=None, executor=None):
        self.url = f"{api_base.rstrip('/')}/api/stream/push"
        self._session = session or requests.Session()
        self._executor = executor or ThreadPoolExecutor(max_workers=1, thread_name_prefix="JpegPush")
        self._owns_executor = executor is None
        self._pending: Future | None = None
        self._lock = threading.Lock()

    def send(self, jpeg_bytes: bytes) -> bool:
        """Queue a frame, or drop it when the previous HTTP POST is still running."""
        with self._lock:
            if self._pending is not None and not self._pending.done():
                return False
            self._pending = self._executor.submit(self._post_frame, jpeg_bytes)
            return True

    def _post_frame(self, jpeg_bytes: bytes) -> None:
        try:
            response = self._session.post(
                self.url,
                data=jpeg_bytes,
                headers={"Content-Type": "application/octet-stream"},
                timeout=1.0,
            )
            response.raise_for_status()
        except requests.RequestException as exc:
            logger.debug("Failed to push JPEG frame: %s", exc)

    def close(self) -> None:
        if self._owns_executor:
            self._executor.shutdown(wait=False, cancel_futures=True)
        self._session.close()


class FrameBuffer:
    """Thread-safe single-frame buffer that always holds the latest frame and motion state."""
    def __init__(self) -> None:
        self._frame: np.ndarray | None = None
        self._is_moving: bool = False
        self._lock = threading.Lock()

    def set(self, frame: np.ndarray, is_moving: bool = False) -> None:
        with self._lock:
            self._frame = frame.copy()
            self._is_moving = is_moving

    def get(self) -> tuple[np.ndarray | None, bool]:
        with self._lock:
            if self._frame is None:
                return None, False
            frame = self._frame
            is_moving = self._is_moving
            self._frame = None
            return frame, is_moving



class CameraState:
    """Thread-safe camera connection state shared between the ingest thread
    (writer) and the inference thread (reader — reported over telemetry)."""
    def __init__(self) -> None:
        self._connected = False
        self._lock = threading.Lock()

    def set_connected(self, connected: bool) -> None:
        with self._lock:
            self._connected = connected

    @property
    def connected(self) -> bool:
        with self._lock:
            return self._connected


class CentroidTracker:
    """
    Lightweight tracker to match bounding boxes across frames using centroid Euclidean distance.
    Returns stable tracking IDs.
    """
    def __init__(self, max_disappeared: int = 30) -> None:
        self.next_id = 0
        self.objects: dict[int, np.ndarray] = {}  # track_id -> centroid (x, y)
        self.disappeared: dict[int, int] = {}  # track_id -> frame count
        self.max_disappeared = max_disappeared

    def register(self, centroid: np.ndarray) -> int:
        obj_id = self.next_id
        self.objects[obj_id] = centroid.copy()
        self.disappeared[obj_id] = 0
        self.next_id += 1
        return obj_id

    def deregister(self, obj_id: int) -> None:
        if obj_id in self.objects:
            del self.objects[obj_id]
        if obj_id in self.disappeared:
            del self.disappeared[obj_id]

    def update(self, boxes: list[np.ndarray]) -> list[int]:
        """
        Update tracking with current frame boxes.
        Returns a list of track_id for each input box in order.
        """
        if len(boxes) == 0:
            for obj_id in list(self.disappeared.keys()):
                self.disappeared[obj_id] += 1
                if self.disappeared[obj_id] > self.max_disappeared:
                    self.deregister(obj_id)
            return []

        input_centroids = np.zeros((len(boxes), 2), dtype=np.float32)
        for i, box in enumerate(boxes):
            input_centroids[i] = ((box[0] + box[2]) / 2.0, (box[1] + box[3]) / 2.0)

        if len(self.objects) == 0:
            for i in range(len(input_centroids)):
                self.register(input_centroids[i])
        else:
            object_ids = list(self.objects.keys())
            object_centroids = np.array(list(self.objects.values()), dtype=np.float32)

            # Compute Euclidean distances between existing centroids and new centroids
            dists = np.linalg.norm(object_centroids[:, np.newaxis] - input_centroids, axis=2)

            rows = dists.min(axis=1).argsort()
            cols = dists.argmin(axis=1)[rows]

            used_rows = set()
            used_cols = set()

            for row, col in zip(rows, cols):
                if row in used_rows or col in used_cols:
                    continue
                # Reject match if distance is too large (e.g. > 180 pixels)
                if dists[row, col] > 180.0:
                    continue

                obj_id = object_ids[row]
                self.objects[obj_id] = input_centroids[col]
                self.disappeared[obj_id] = 0
                used_rows.add(row)
                used_cols.add(col)

            unused_rows = set(range(len(object_centroids))) - used_rows
            unused_cols = set(range(len(input_centroids))) - used_cols

            for row in unused_rows:
                obj_id = object_ids[row]
                self.disappeared[obj_id] += 1
                if self.disappeared[obj_id] > self.max_disappeared:
                    self.deregister(obj_id)

            for col in unused_cols:
                self.register(input_centroids[col])

        # Map current frame detections back to matched tracking IDs
        matched_ids = []
        for i in range(len(boxes)):
            cx, cy = input_centroids[i]
            matched_id = -1
            min_dist = float("inf")
            for obj_id, centroid in self.objects.items():
                dist = float(np.linalg.norm(centroid - [cx, cy]))
                if dist < min_dist:
                    min_dist = dist
                    matched_id = obj_id
            matched_ids.append(matched_id)

        return matched_ids


class BehaviorEstimator:
    """Analyzes 17 skeleton keypoints to detect falls, inactivity, and danger zones."""

    HIGH_ANGLE_MIN_ASPECT_RATIO = 0.50
    HIGH_ANGLE_MIN_TORSO_ANGLE_DEGREES = 15.0
    HIGH_ANGLE_MAX_HEAD_HIP_VERTICAL_RATIO = 0.31
    HIGH_ANGLE_MIN_EXTENDED_KNEE_ANGLE_DEGREES = 150.0
    FALL_EVIDENCE_WINDOW_SECONDS = 2.4
    FALL_EVIDENCE_MIN_SPAN_SECONDS = 1.2
    FALL_EVIDENCE_MIN_RATIO = 0.50
    FALL_EVIDENCE_MIN_SAMPLES = 4
    FALL_EVIDENCE_MIN_CONSECUTIVE_SAMPLES = 4
    FALL_EVIDENCE_MAX_GAP_SECONDS = 1.0
    UPRIGHT_RECOVERY_MIN_HEIGHT_GROWTH_PER_SECOND = 0.25
    UPRIGHT_RECOVERY_MIN_HEIGHT_RATIO = 0.65

    def __init__(self, daily_profile_path: Path) -> None:
        self.daily_profile_path = daily_profile_path
        self.inactivity_history: dict[int, list[tuple[float, np.ndarray]]] = {}  # track_id -> [(time, keypoints)]
        self.person_history: dict[int, list[tuple[float, float, float]]] = {}  # track_id -> [(time, y_coord, bbox_height)]
        self.fall_evidence_history: dict[int, list[tuple[float, bool]]] = {}
        self.upright_recovery_counts: dict[int, int] = {}
        self.alert_timestamps: dict[str, float] = {}  # alert_type -> timestamp
        self.learning_data: list[float] = []
        self._load_daily_profile()

    def _load_daily_profile(self) -> None:
        if self.daily_profile_path.exists():
            try:
                with open(self.daily_profile_path, "r") as f:
                    data = json.load(f)
                    self.learning_data = data.get("movements", [])
                logger.info("Loaded daily behavior learning profile with %d entries", len(self.learning_data))
            except Exception as e:
                logger.warning("Could not load daily profile: %s", e)

    def _save_daily_profile(self) -> None:
        try:
            self.daily_profile_path.parent.mkdir(parents=True, exist_ok=True)
            with open(self.daily_profile_path, "w") as f:
                json.dump({"movements": self.learning_data[-1000:]}, f)
        except Exception as e:
            logger.warning("Could not save daily profile: %s", e)

    def check_fall(
        self,
        track_id: int,
        keypoints: np.ndarray,
        box: np.ndarray,
        fall_angle_deg: float = 60.0,
        min_conf: float = 0.35,
        timestamp: float | None = None,
        frame_shape: tuple[int, int] | None = None,
    ) -> bool:
        """
        Calculates torso angle, vertical velocity, and aspect ratio to identify a fall.

        ``timestamp`` accepts a source-media timestamp for deterministic offline
        evaluation. Live inference uses a monotonic clock so NTP corrections do
        not create false velocity or persistence spikes.
        """
        now = time.monotonic() if timestamp is None else float(timestamp)
        # Clean history for this track_id if no update for 30s
        if self.person_history.get(track_id):
            last_t = self.person_history[track_id][-1][0]
            if now - last_t > 30.0:
                self.person_history[track_id] = []
                self.fall_evidence_history.pop(track_id, None)
                self.upright_recovery_counts.pop(track_id, None)

        l_sh, r_sh = keypoints[5], keypoints[6]
        l_hip, r_hip = keypoints[11], keypoints[12]

        # Torso Visibility Guard: Ignore detections where the torso is occluded or not in frame.
        # We require at least one shoulder or one hip to be visible with min_conf.
        if (l_sh[2] < min_conf and r_sh[2] < min_conf and
            l_hip[2] < min_conf and r_hip[2] < min_conf):
            return False

        w = box[2] - box[0]
        h = box[3] - box[1]

        # 1. Fallback Hierarchy for vertical position tracking:
        # Hips midpoint -> Shoulders midpoint -> Bounding Box Centroid
        y_curr = None
        if l_hip[2] > min_conf and r_hip[2] > min_conf:
            y_curr = (l_hip[1] + r_hip[1]) / 2.0
        elif l_sh[2] > min_conf and r_sh[2] > min_conf:
            y_curr = (l_sh[1] + r_sh[1]) / 2.0
        else:
            y_curr = (box[1] + box[3]) / 2.0

        # 2. Torso Angle estimation (fallback to 90 degrees if body is horizontal but skeleton is occluded)
        if l_sh[2] > min_conf and r_sh[2] > min_conf and l_hip[2] > min_conf and r_hip[2] > min_conf:
            shoulder_mid = (l_sh[:2] + r_sh[:2]) / 2.0
            hip_mid = (l_hip[:2] + r_hip[:2]) / 2.0
            dx = shoulder_mid[0] - hip_mid[0]
            dy = shoulder_mid[1] - hip_mid[1]
            torso_angle = np.degrees(np.arctan2(abs(dx), abs(dy)))
        else:
            aspect_ratio_curr = w / max(1.0, h)
            torso_angle = 90.0 if aspect_ratio_curr > 1.3 else 0.0

        aspect_ratio = w / max(1.0, h)

        # 3. Calculate distance-invariant vertical velocity: v_y (s^-1)
        v_y = 0.0
        height_growth_rate = 0.0
        if track_id in self.person_history and len(self.person_history[track_id]) > 0:
            prev_t, prev_y, prev_h = self.person_history[track_id][-1]
            dt = now - prev_t
            if 0.001 < dt < 1.5:  # Skip spike calculation on extreme delays
                v_y = (y_curr - prev_y) / (h * dt)
                height_growth_rate = (h - prev_h) / (max(prev_h, 1.0) * dt)

        # Save to history
        if track_id not in self.person_history:
            self.person_history[track_id] = []
        self.person_history[track_id].append((now, y_curr, h))
        self.person_history[track_id] = self.person_history[track_id][-10:]

        # Update baseline height (only when standing vertically)
        if not hasattr(self, 'max_heights'):
            self.max_heights = {}
        if torso_angle < 35.0 and aspect_ratio < 0.8:
            if track_id not in self.max_heights:
                self.max_heights[track_id] = h
            else:
                self.max_heights[track_id] = max(self.max_heights[track_id], h)

        # Compute relative height drop ratio
        max_h = self.max_heights.get(track_id, 0.0)
        height_ratio = h / max_h if max_h > 1.0 else 1.0

        # Head-Hip Vertical Alignment Check (to detect straight backward/forward falls)
        # Face keypoints (0: Nose, 1: L-Eye, 2: R-Eye, 3: L-Ear, 4: R-Ear)
        head_pts = [keypoints[i] for i in range(5) if keypoints[i][2] > min_conf]
        valid_hips = [p for p in [l_hip, r_hip] if p[2] > min_conf]
        
        head_hip_vertical_ratio = None
        if len(head_pts) > 0 and len(valid_hips) > 0:
            y_head = float(np.mean([p[1] for p in head_pts]))
            y_hip_mid = float(np.mean([p[1] for p in valid_hips]))
            # Absolute distance avoids treating an inverted/noisy skeleton as flat.
            head_hip_vertical_ratio = abs(y_hip_mid - y_head) / max(h, 1.0)

        # A deep squat can match the high-angle torso and box features. Require
        # at least one visible, substantially extended leg for this ambiguous
        # path. Immediate horizontal/fast-fall paths below remain unchanged.
        knee_angles: list[float] = []
        for hip_index, knee_index, ankle_index in ((11, 13, 15), (12, 14, 16)):
            leg = keypoints[[hip_index, knee_index, ankle_index]]
            if min(leg[:, 2]) < min_conf:
                continue
            hip_to_knee = leg[0, :2] - leg[1, :2]
            ankle_to_knee = leg[2, :2] - leg[1, :2]
            denominator = float(
                np.linalg.norm(hip_to_knee) * np.linalg.norm(ankle_to_knee)
            )
            if denominator <= 1e-6:
                continue
            cosine = float(np.dot(hip_to_knee, ankle_to_knee) / denominator)
            knee_angles.append(
                float(np.degrees(np.arccos(np.clip(cosine, -1.0, 1.0))))
            )
        has_extended_leg = bool(
            knee_angles
            and max(knee_angles)
            >= self.HIGH_ANGLE_MIN_EXTENDED_KNEE_ANGLE_DEGREES
        )

        # Clear horizontal poses and fast horizontal falls remain immediate paths
        # only when the full person is visible. A box clipped by the frame edge
        # can turn a crouching person into a short, wide rectangle; require
        # temporal persistence for that uncertain geometry instead.
        touches_frame_edge = False
        if frame_shape is not None:
            frame_height, frame_width = frame_shape[:2]
            edge_margin = 1.0
            touches_frame_edge = (
                box[0] <= edge_margin
                or box[1] <= edge_margin
                or box[2] >= frame_width - edge_margin
                or box[3] >= frame_height - edge_margin
            )
        # A height/vertical-velocity trigger alone is not sufficient: walking toward
        # a high camera while crouching produces the same 2D signal.
        horizontal_geometry = torso_angle > fall_angle_deg and aspect_ratio > 1.5
        clear_horizontal = horizontal_geometry and not touches_frame_edge
        fast_horizontal = (
            v_y > 2.0
            and torso_angle > fall_angle_deg
            and aspect_ratio > 1.2
            and not touches_frame_edge
        )
        truncated_horizontal_posture = touches_frame_edge and (
            horizontal_geometry
            or (
                v_y > 2.0
                and torso_angle > fall_angle_deg
                and aspect_ratio > 1.2
            )
        )

        # High-angle lying can retain a vertical bounding box when the body points
        # along the camera-depth axis. Accumulate pose evidence so intermittent
        # keypoint noise does not erase the state and transient squats do not alert.
        high_angle_posture = (
            (
                aspect_ratio >= self.HIGH_ANGLE_MIN_ASPECT_RATIO
                and torso_angle >= self.HIGH_ANGLE_MIN_TORSO_ANGLE_DEGREES
                and head_hip_vertical_ratio is not None
                and head_hip_vertical_ratio
                <= self.HIGH_ANGLE_MAX_HEAD_HIP_VERTICAL_RATIO
                and has_extended_leg
            )
            or truncated_horizontal_posture
        )
        history = self.fall_evidence_history.setdefault(track_id, [])
        # From a ceiling camera, standing up makes the detected person box grow
        # rapidly while the torso rotates back toward vertical. Clear accumulated
        # lying evidence before it can retrigger during that recovery transition.
        rising_to_stand = (
            height_growth_rate
            >= self.UPRIGHT_RECOVERY_MIN_HEIGHT_GROWTH_PER_SECOND
            and height_ratio >= self.UPRIGHT_RECOVERY_MIN_HEIGHT_RATIO
            and torso_angle < 35.0
        )
        if rising_to_stand:
            self.upright_recovery_counts[track_id] = (
                self.upright_recovery_counts.get(track_id, 0) + 1
            )
        else:
            self.upright_recovery_counts[track_id] = 0
        if self.upright_recovery_counts[track_id] >= 2:
            history.clear()
            high_angle_posture = False
        if history and now - history[-1][0] > self.FALL_EVIDENCE_MAX_GAP_SECONDS:
            history.clear()
        history.append((now, high_angle_posture))
        cutoff = now - self.FALL_EVIDENCE_WINDOW_SECONDS
        history[:] = [sample for sample in history if sample[0] >= cutoff]
        evidence_span = history[-1][0] - history[0][0] if len(history) > 1 else 0.0
        evidence_ratio = sum(sample[1] for sample in history) / len(history)
        consecutive_samples = 0
        max_consecutive_samples = 0
        for _, supports_fall in history:
            consecutive_samples = consecutive_samples + 1 if supports_fall else 0
            max_consecutive_samples = max(
                max_consecutive_samples, consecutive_samples
            )
        persistent_high_angle = (
            len(history) >= self.FALL_EVIDENCE_MIN_SAMPLES
            and evidence_span >= self.FALL_EVIDENCE_MIN_SPAN_SECONDS
            and evidence_ratio >= self.FALL_EVIDENCE_MIN_RATIO
            and max_consecutive_samples
            >= self.FALL_EVIDENCE_MIN_CONSECUTIVE_SAMPLES
        )
        return clear_horizontal or fast_horizontal or persistent_high_angle

    def check_danger_zone(self, keypoints: np.ndarray, dz: RegionOfInterest, frame_shape: tuple[int, int]) -> bool:
        """
        Checks if the person's center/ankles lie within the normalized Danger Zone coordinates.
        """
        # H, W of original frame
        h, w = frame_shape[:2]
        
        # We track ankles (15, 16) or hip center if ankles are low confidence
        l_ankle, r_ankle = keypoints[15], keypoints[16]
        l_hip, r_hip = keypoints[11], keypoints[12]

        if l_ankle[2] > 0.35 and r_ankle[2] > 0.35:
            # Use average ankle position (ground contact)
            px, py = (l_ankle[0] + r_ankle[0]) / 2, (l_ankle[1] + r_ankle[1]) / 2
        elif l_hip[2] > 0.35 and r_hip[2] > 0.35:
            # Use hip center
            px, py = (l_hip[0] + r_hip[0]) / 2, (l_hip[1] + r_hip[1]) / 2
        else:
            return False

        # Convert to normalized coordinates
        norm_x = px / w
        norm_y = py / h

        # Check containment inside Danger Zone boundary box
        in_zone = (dz.x_min <= norm_x <= dz.x_max) and (dz.y_min <= norm_y <= dz.y_max)
        return in_zone

    def check_inactivity(
        self,
        track_id: int,
        keypoints: np.ndarray,
        timeout_seconds: int,
        enable_learning: bool
    ) -> bool:
        """
        Tracks displacement of keypoints over a history buffer to identify abnormal immobility.
        """
        # Torso Visibility Guard: Ignore inactivity tracking if the torso is occluded or not in frame
        # (e.g. only head is visible at the edge of the screen).
        # We require at least one shoulder or one hip to be visible with min_conf.
        min_conf = 0.35
        l_sh, r_sh = keypoints[5], keypoints[6]
        l_hip, r_hip = keypoints[11], keypoints[12]
        if (l_sh[2] < min_conf and r_sh[2] < min_conf and
            l_hip[2] < min_conf and r_hip[2] < min_conf):
            return False

        now = time.time()
        # Clean history for this track_id if no update for 30s
        if track_id in self.inactivity_history:
            last_t = self.inactivity_history[track_id][-1][0]
            if now - last_t > 30.0:
                self.inactivity_history[track_id] = []

        # Record current entry
        if track_id not in self.inactivity_history:
            self.inactivity_history[track_id] = []
        self.inactivity_history[track_id].append((now, keypoints.copy()))

        # Purge entries older than timeout_seconds
        history = self.inactivity_history[track_id]
        self.inactivity_history[track_id] = [h for h in history if now - h[0] <= timeout_seconds]
        history = self.inactivity_history[track_id]

        # Need at least 10 seconds of data to compute inactivity
        if not history or (now - history[0][0]) < min(10.0, timeout_seconds):
            return False

        # Calculate average displacement of active joints (any joints with confidence > 0.25)
        displacements = []
        for i in range(1, len(history)):
            curr_frame_kps = history[i][1]
            prev_frame_kps = history[i-1][1]

            frame_dists = []
            for j in range(17):
                # Check if joint j is visible in both frames (confidence > 0.25)
                if curr_frame_kps[j][2] > 0.25 and prev_frame_kps[j][2] > 0.25:
                    d = np.linalg.norm(curr_frame_kps[j][:2] - prev_frame_kps[j][:2])
                    frame_dists.append(d)

            if frame_dists:
                displacements.append(np.mean(frame_dists))

        if not displacements:
            # If no keypoints are visible across frames, we do not have enough data to flag inactivity
            return False

        mean_movement = np.mean(displacements)

        # Daily Behavior Learning toggle logic
        threshold = 8.0  # pixels of movement
        if enable_learning:
            self.learning_data.append(mean_movement)
            if len(self.learning_data) > 100:
                # Set threshold adaptively based on the 10th percentile of active movements
                threshold = max(3.0, np.percentile(self.learning_data[-500:], 10))
                # Periodically save profile
                if len(self.learning_data) % 100 == 0:
                    self._save_daily_profile()

        # If movement is below threshold for the full duration of timeout, flag inactivity
        is_inactive = mean_movement < threshold
        return is_inactive

    def throttle_alert(self, alert_type: str, cooldown_seconds: float = 60.0) -> bool:
        """Throttles alerts of the same type to prevent notification flooding."""
        now = time.time()
        last_t = self.alert_timestamps.get(alert_type, 0.0)
        if now - last_t < cooldown_seconds:
            return False
        self.alert_timestamps[alert_type] = now
        return True


def apply_roi_mask(frame: np.ndarray, roi: RegionOfInterest) -> np.ndarray:
    """Black out pixels outside the configured active Region of Interest (ROI)."""
    h, w = frame.shape[:2]
    mask = np.zeros((h, w), dtype=np.uint8)
    x1, y1 = int(roi.x_min * w), int(roi.y_min * h)
    x2, y2 = int(roi.x_max * w), int(roi.y_max * h)
    cv2.rectangle(mask, (x1, y1), (x2, y2), 255, -1)
    return cv2.bitwise_and(frame, frame, mask=mask)


# Camera reconnect policy — covers every outage scenario:
# cold start (Pi boots before the camera), mid-run disconnects, half-dead
# connections that stop delivering frames, and URL changes while offline.
CAPTURE_OPEN_TIMEOUT_MS = 5_000
CAPTURE_READ_TIMEOUT_MS = 5_000
RECONNECT_BACKOFF_START_S = 2.0
RECONNECT_BACKOFF_MAX_S = 30.0
MAX_CONSECUTIVE_READ_FAILURES = 5


def open_capture(camera_url: str) -> cv2.VideoCapture:
    """Open a capture with hard open/read timeouts so a dead or half-dead
    camera can never hang the ingest thread forever."""
    # FFmpeg-level RTSP socket timeout (microseconds). Must be in the
    # environment before the first FFmpeg-backed VideoCapture is created.
    # `stimeout` covers FFmpeg 4.x, `timeout` covers FFmpeg >= 5; the
    # unmatched name is ignored by avformat.
    os.environ.setdefault(
        "OPENCV_FFMPEG_CAPTURE_OPTIONS",
        "rtsp_transport;tcp|stimeout;5000000|timeout;5000000",
    )
    cap = cv2.VideoCapture(
        camera_url,
        cv2.CAP_FFMPEG,
        [
            cv2.CAP_PROP_OPEN_TIMEOUT_MSEC, CAPTURE_OPEN_TIMEOUT_MS,
            cv2.CAP_PROP_READ_TIMEOUT_MSEC, CAPTURE_READ_TIMEOUT_MS,
        ],
    )
    if cap.isOpened():
        # Enforce minimal internal queue buffering in OpenCV
        cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
    return cap


def ingest_loop(
    config_loader: RuntimeConfigLoader,
    buffer: FrameBuffer,
    camera_state: CameraState,
    stop_event: threading.Event,
) -> None:
    """Thread 1: Ingests camera stream, performs ROI motion gating, and pushes frames to buffer.

    Never gives up on the camera: keeps retrying with exponential backoff
    (2 s → 30 s cap) until the camera appears, so starting the Pi before the
    camera no longer requires a service restart.
    """
    while config_loader.config is None and not stop_event.is_set():
        time.sleep(0.5)
    if stop_event.is_set():
        return

    logger.info("Starting Camera Ingest Thread")

    camera_url: str | None = None
    cap: cv2.VideoCapture | None = None
    fgbg = None
    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (3, 3))
    backoff = RECONNECT_BACKOFF_START_S
    consecutive_failures = 0
    last_pushed_time = 0.0

    def release_capture() -> None:
        nonlocal cap
        if cap is not None:
            cap.release()
            cap = None
        camera_state.set_connected(False)

    try:
        while not stop_event.is_set():
            config = config_loader.config

            # React to a camera URL change immediately — even while connected.
            if cap is not None and config.camera_url != camera_url:
                logger.info(
                    "Camera endpoint changed to %s — reconnecting...",
                    describe_camera_endpoint(config.camera_url),
                )
                release_capture()

            # (Re)connect — cold start, mid-run drop, or URL change all land here.
            if cap is None:
                camera_url = config.camera_url
                candidate = open_capture(camera_url)
                if not candidate.isOpened():
                    candidate.release()
                    logger.warning(
                        "Camera not reachable (%s) — retrying in %.0f s",
                        describe_camera_endpoint(camera_url),
                        backoff,
                    )
                    stop_event.wait(backoff)
                    backoff = min(backoff * 2, RECONNECT_BACKOFF_MAX_S)
                    continue
                cap = candidate
                consecutive_failures = 0
                backoff = RECONNECT_BACKOFF_START_S
                # Fresh background model — the previous one is stale after any gap.
                fgbg = cv2.createBackgroundSubtractorMOG2(history=300, varThreshold=32, detectShadows=False)
                camera_state.set_connected(True)
                logger.info("Camera connected: %s", describe_camera_endpoint(camera_url))

            ret, frame = cap.read()
            if not ret:
                consecutive_failures += 1
                logger.warning("Camera read failed (consecutive: %d)", consecutive_failures)
                if consecutive_failures >= MAX_CONSECUTIVE_READ_FAILURES:
                    logger.error("Camera stream lost — reconnecting with backoff...")
                    release_capture()
                else:
                    stop_event.wait(1.0)
                continue

            consecutive_failures = 0

            # Downscale the huge camera frame to 640x360 immediately at ingestion (matches model input size)
            frame = cv2.resize(frame, (640, 360))

            # Downscale frame to 320x180 for ultra-fast motion detection (~0.5ms CPU work)
            small_frame = cv2.resize(frame, (320, 180))

            # Step 1: Crop/mask ROI on optimized frame
            roi = config.behavior_rules.active_roi
            masked = apply_roi_mask(small_frame, roi)

            # Step 2: OpenCV Motion Gating
            fgmask = fgbg.apply(masked)
            fgmask = cv2.morphologyEx(fgmask, cv2.MORPH_OPEN, kernel)
            non_zero = cv2.countNonZero(fgmask)

            # Set motion detection pixel threshold dynamically from config
            motion_pixel_thresh = config.behavior_rules.motion_threshold
            is_moving = non_zero > motion_pixel_thresh

            now = time.time()
            if is_moving:
                buffer.set(frame, is_moving=True)
                last_pushed_time = now
            else:
                # When idle (no motion), we still push frames at 5 FPS (every 0.2s) to update
                # the web preview background without lagging the UI, but flag is_moving=False.
                if now - last_pushed_time >= 0.2:
                    buffer.set(frame, is_moving=False)
                    last_pushed_time = now

            # Prevent high CPU load on frames-grabbing loop
            time.sleep(0.01)
    finally:
        release_capture()
        logger.info("Camera Ingest Thread stopped.")


def send_alert_to_backend(api_base: str, message: str, image_url: str | None) -> None:
    """POSTs alert event and public snapshot URL back to C# Web API."""
    import requests
    url = f"{api_base}/api/notifications/trigger"
    payload = {"message": message}
    if image_url:
        payload["imageUrl"] = image_url

    try:
        resp = requests.post(url, json=payload, timeout=10)
        if resp.status_code == 200:
            logger.info("Alert POSTed successfully to C# backend: %s", message)
        else:
            logger.error("Backend returned error %d: %s", resp.status_code, resp.text)
    except Exception as e:
        logger.error("Failed to post alert to C# backend: %s", e)


_prev_total = 0
_prev_idle = 0

def get_cpu_temp() -> float:
    try:
        with open("/sys/class/thermal/thermal_zone0/temp", "r") as f:
            temp_raw = int(f.read().strip())
        return round(temp_raw / 1000.0, 1)
    except:
        return 0.0

def get_mem_free() -> int:
    try:
        with open("/proc/meminfo", "r") as f:
            lines = f.readlines()
        available = 0
        for line in lines:
            if line.startswith("MemAvailable:"):
                available = int(line.split()[1])
                break
            elif line.startswith("MemFree:"):
                available = int(line.split()[1])
        return available // 1024
    except:
        return 0

def get_cpu_usage() -> float:
    global _prev_total, _prev_idle
    try:
        with open('/proc/stat', 'r') as f:
            line = f.readline()
        parts = [int(x) for x in line.split()[1:5]]
        total = sum(parts)
        idle = parts[3]
        
        diff_total = total - _prev_total
        diff_idle = idle - _prev_idle
        
        _prev_total = total
        _prev_idle = idle
        
        if diff_total == 0:
            return 0.0
        return round((1.0 - (diff_idle / diff_total)) * 100.0, 1)
    except:
        return 0.0


# Interval for status telemetry while no frames are flowing (camera offline/idle)
HEARTBEAT_INTERVAL_S = 2.0


def inference_loop(
    ort_model_path: Path,
    buffer: FrameBuffer,
    config_loader: RuntimeConfigLoader,
    estimator: BehaviorEstimator,
    camera_state: CameraState,
    logs_dir: Path,
    stop_event: threading.Event
) -> None:
    """Thread 2: Pulls motion frames, runs ONNX detector, evaluates multi-person risks, and sends alerts."""
    logger.info("Starting AI Inference Thread...")
    
    # Wait until config is ready
    while config_loader.config is None and not stop_event.is_set():
        time.sleep(0.5)

    config = config_loader.config
    detector = PoseDetector(
        model_path=ort_model_path,
        conf_threshold=config.model_settings.confidence_threshold,
        iou_threshold=config.model_settings.iou_threshold
    )

    telemetry_sender = WebSocketTelemetrySender(config_loader._api_base)
    frame_pusher = HttpJpegFramePusher(config_loader._api_base)
    
    inference_fps = 0.0
    cadence = AdaptiveInferenceCadence()

    last_stats_time = 0.0
    last_heartbeat_time = 0.0
    cpu_temp = 0.0
    cpu_usage = 0.0
    mem_free = 0

    tracker = CentroidTracker(max_disappeared=15)

    while not stop_event.is_set():
        frame, is_moving = buffer.get()
        now_t = time.time()
        cadence_now = time.monotonic()

        # Read system stats every 2.0 seconds
        if now_t - last_stats_time >= 2.0:
            cpu_temp = get_cpu_temp()
            cpu_usage = get_cpu_usage()
            mem_free = get_mem_free()
            last_stats_time = now_t

        if frame is None:
            # Heartbeat: no frames flowing (camera offline or fully idle) —
            # keep reporting real camera state + system stats so the C# backend
            # knows the worker is alive and the dashboard never looks frozen.
            if now_t - last_heartbeat_time >= HEARTBEAT_INTERVAL_S:
                last_heartbeat_time = now_t
                telemetry_sender.send({
                    "keypoints": [],
                    "boxes": [],
                    "fps": 0.0,
                    "status": "normal",
                    "camera_connected": camera_state.connected,
                    "cpu_temp": cpu_temp,
                    "cpu_usage": cpu_usage,
                    "mem_free": mem_free,
                })
            time.sleep(0.02)
            continue

        last_heartbeat_time = now_t  # frames flowing — the main telemetry below covers it

        # Refresh configurations on the fly
        config = config_loader.config
        detector.conf_threshold = config.model_settings.confidence_threshold
        detector.iou_threshold = config.model_settings.iou_threshold
        detector.imgsz = config.model_settings.inference_resolution

        keypoints = []
        boxes = []

        # Motion changes the inference rate, but never disables safety checks.
        # Only fresh model output is sent to tracking and behaviour analysis;
        # replaying cached poses would manufacture temporal evidence.
        did_infer = cadence.should_infer(now=cadence_now, is_moving=is_moving)
        if did_infer:
            t_detect_start = time.perf_counter()
            keypoints, boxes = detector.detect(frame)
            detect_time = time.perf_counter() - t_detect_start
            logger.debug(
                "YOLOv8-pose inference time: %.1f ms (%.1f FPS)",
                detect_time * 1000,
                1.0 / max(detect_time, 0.001),
            )
            cadence.note_observation(
                now=cadence_now,
                person_count=len(keypoints),
            )

            # Calculate instant FPS capability based on active processing latency.
            instant_fps = 1.0 / max(0.001, detect_time)
            if inference_fps == 0.0 or inference_fps < 2.0:
                inference_fps = instant_fps
            else:
                inference_fps = 0.9 * inference_fps + 0.1 * instant_fps

        inference_fps = round(inference_fps, 1)

        # A skipped frame is not a missed detection, so it must not age tracks.
        matched_ids = tracker.update(list(boxes)) if did_infer else []

        # Loop through all detected persons simultaneously (N >= 2)
        num_persons = len(keypoints)
        if num_persons > 0:
            logger.debug("Detected %d persons in frame", num_persons)

        status = "normal"
        for idx in range(num_persons):
            kp = keypoints[idx]
            box = boxes[idx]
            track_id = matched_ids[idx]

            # 1. Check Danger Zone
            if config.behavior_rules.detect_danger_zone:
                in_danger = estimator.check_danger_zone(kp, config.behavior_rules.danger_zone, frame.shape)
                if in_danger:
                    status = "danger_zone"
                    if estimator.throttle_alert(f"danger_zone_{track_id}", cooldown_seconds=config.behavior_rules.alert_cooldown_seconds):
                        msg = f"[แจ้งเตือน: เข้าพื้นที่อันตราย] ตรวจพบผู้สูงอายุเข้าสู่พื้นที่เขตหวงห้าม!"
                        trigger_alert(frame, msg, logs_dir, config_loader._api_base, "danger_zone", keypoints, boxes)

            # 2. Check Fall
            if config.behavior_rules.detect_fall:
                is_falling = estimator.check_fall(
                    track_id, kp, box,
                    fall_angle_deg=config.behavior_rules.fall_angle_threshold_degrees,
                    min_conf=config.behavior_rules.min_keypoint_confidence,
                    frame_shape=frame.shape[:2],
                )
                if is_falling:
                    status = "fall"
                    if estimator.throttle_alert(f"fall_{track_id}", cooldown_seconds=config.behavior_rules.alert_cooldown_seconds):
                        msg = f"[แจ้งเตือนอันตราย: ตรวจพบการหกล้ม] ตรวจพบเหตุการณ์ผู้สูงอายุหกล้มในพื้นที่เฝ้าระวัง!"
                        trigger_alert(frame, msg, logs_dir, config_loader._api_base, "fall", keypoints, boxes)


            # 3. Check Inactivity
            if status == "normal" and config.behavior_rules.detect_inactivity:
                is_inactive = estimator.check_inactivity(
                    track_id, kp,
                    config.behavior_rules.inactivity_timeout_seconds,
                    config.behavior_rules.enable_daily_learning
                )
                if is_inactive:
                    status = "inactivity"
                    if estimator.throttle_alert(f"inactivity_{track_id}", cooldown_seconds=config.behavior_rules.inactivity_timeout_seconds):
                        msg = f"[แจ้งเตือน: ตรวจพบการแน่นิ่งผิดปกติ] ผู้สูงอายุอยู่นิ่งไม่มีการเคลื่อนไหวเกิน {config.behavior_rules.inactivity_timeout_seconds} วินาที"
                        trigger_alert(frame, msg, logs_dir, config_loader._api_base, "inactivity", keypoints, boxes)

        if did_infer and status == "fall":
            cadence.note_observation(
                now=cadence_now,
                person_count=num_persons,
                risk_detected=True,
            )

        # Encode once, then push raw JPEG asynchronously over keep-alive HTTP.
        ret, jpeg = cv2.imencode('.jpg', frame, [cv2.IMWRITE_JPEG_QUALITY, 55])
        if ret:
            frame_pusher.send(jpeg.tobytes())

        # WebSocket carries lightweight telemetry only; video uses /api/stream.
        telemetry = {
            "keypoints": keypoints.tolist() if len(keypoints) > 0 else [],
            "boxes": boxes.tolist() if len(boxes) > 0 else [],
            "fps": inference_fps,
            "status": status,
            "camera_connected": camera_state.connected,
            "cpu_temp": cpu_temp,
            "cpu_usage": cpu_usage,
            "mem_free": mem_free
        }
        telemetry_sender.send(telemetry)

        # Thread yield
        time.sleep(0.01)

    frame_pusher.close()
    logger.info("AI Inference Thread stopped.")


_last_alert_times = {}
_alert_lock = threading.Lock()

def trigger_alert(frame: np.ndarray, message: str, logs_dir: Path, api_base: str, alert_type: str, keypoints: np.ndarray = None, boxes: np.ndarray = None) -> None:
    """Helper to save snapshot, upload to cloud, and invoke backend API async with global rate limiting."""
    global _last_alert_times
    now = time.time()
    
    # 5 seconds global cooldown for danger_zone, 10 seconds for fall/inactivity to prevent flooding
    cooldown = 10.0 if alert_type in ("fall", "inactivity") else 5.0
    with _alert_lock:
        last_t = _last_alert_times.get(alert_type, 0.0)
        if now - last_t < cooldown:
            logger.warning("Global rate limit hit for alert type '%s'. Suppressing duplicate trigger.", alert_type)
            return
        _last_alert_times[alert_type] = now

    # Create logs dir
    logs_dir.mkdir(parents=True, exist_ok=True)
    filename = f"incident_{int(time.time())}.jpg"
    filepath = logs_dir / filename
    
    # Draw skeleton and bounding boxes on a copy of the frame
    annotated_frame = frame.copy()
    if keypoints is not None:
        from utils.drawing import draw_skeleton
        for person_kps in keypoints:
            draw_skeleton(annotated_frame, person_kps, threshold=0.35)
    if boxes is not None:
        for box in boxes:
            x1, y1, x2, y2 = map(int, box[:4])
            cv2.rectangle(annotated_frame, (x1, y1), (x2, y2), (0, 255, 0), 2)

    # Save image
    cv2.imwrite(str(filepath), annotated_frame)
    logger.info("Saved incident snapshot locally: %s", filepath)

    def _async_alert_pipeline():
        # Upload
        image_url = upload_image(filepath)
        # Notify C# API
        send_alert_to_backend(api_base, message, image_url)

    # Trigger uploads and webhook API asynchronously in background thread to prevent halting the main loop
    threading.Thread(target=_async_alert_pipeline, name="AsyncAlertSender", daemon=True).start()


def main() -> None:
    # Directories setup
    base_dir = Path(__file__).parent.parent
    models_dir = base_dir / "models"
    data_dir = base_dir / "data"
    logs_dir = data_dir / "logs"
    daily_profile_path = data_dir / "processed" / "daily_profile.json"

    # Initialize Config Loader (C# runs on localhost:5000)
    config_loader = RuntimeConfigLoader(
        api_base=os.environ.get("EDGE_AI_API_BASE", "http://localhost:5000"),
        refresh_interval=10.0  # Sync config every 10 seconds
    )

    # Fetch initial config
    logger.info("Fetching initial configuration from C# backend...")
    config = config_loader.fetch()
    try:
        model_path = resolve_model_path(models_dir, config)
    except FileNotFoundError as exc:
        logger.error("%s", exc)
        sys.exit(1)
    
    # Initialize components
    buffer = FrameBuffer()
    estimator = BehaviorEstimator(daily_profile_path)
    camera_state = CameraState()
    stop_event = threading.Event()

    # Thread 1: Camera Ingestion
    ingest_thread = threading.Thread(
        target=ingest_loop,
        args=(config_loader, buffer, camera_state, stop_event),
        name="CameraIngestThread"
    )

    # Thread 2: AI Inference
    inference_thread = threading.Thread(
        target=inference_loop,
        args=(model_path, buffer, config_loader, estimator, camera_state, logs_dir, stop_event),
        name="InferenceThread"
    )

    # Start threads
    ingest_thread.start()
    inference_thread.start()

    try:
        # Main Thread: Config periodic refresher
        while not stop_event.is_set():
            time.sleep(5.0)
            config_loader.refresh()
    except (KeyboardInterrupt, SystemExit):
        logger.info("Shutdown signal received. Stopping threads...")
    finally:
        stop_event.set()
        ingest_thread.join(timeout=3.0)
        inference_thread.join(timeout=3.0)
        logger.info("Inference system offline.")


if __name__ == "__main__":
    main()
