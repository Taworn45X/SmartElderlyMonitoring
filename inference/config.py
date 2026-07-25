"""
Runtime Configuration Loader
~~~~~~~~~~~~~~~~~~~~~~~~~~~~~

Fetches inference configuration from the C# ASP.NET Core backend at
``GET /api/config``.  Falls back to sane defaults if the API is
unreachable so the inference engine can always start.

The config JSON mirrors the C# ``AppConfig`` model (snake_case keys):

.. code-block:: json

    {
        "camera_url": "rtsp://...",
        "model_settings": {
            "model_name": "yolov8n-pose.onnx",
            "confidence_threshold": 0.50,
            "iou_threshold": 0.45
        },
        "behavior_rules": {
            "detect_fall": true,
            "detect_inactivity": true,
            "inactivity_timeout_seconds": 300,
            "active_roi": { "x_min": 0, "y_min": 0, "x_max": 1, "y_max": 1 }
        },
        "line_notifications": { ... }
    }
"""

from __future__ import annotations

import logging
import time
from dataclasses import dataclass, field
from typing import Optional
from urllib.parse import urlsplit

import requests

logger = logging.getLogger(__name__)


def describe_camera_endpoint(camera_url: str) -> str:
    """Return a log-safe endpoint without credentials, path, query, or fragment."""
    try:
        parsed = urlsplit(camera_url)
        hostname = parsed.hostname
        if not parsed.scheme or not hostname:
            return "<invalid-camera-url>"
        host = f"[{hostname}]" if ":" in hostname else hostname
        port = f":{parsed.port}" if parsed.port is not None else ""
        userinfo = "***@" if "@" in parsed.netloc else ""
        return f"{parsed.scheme}://{userinfo}{host}{port}"
    except ValueError:
        return "<invalid-camera-url>"


# ---------------------------------------------------------------------------
# Dataclasses — typed mirrors of the C# AppConfig model
# ---------------------------------------------------------------------------

@dataclass(frozen=True)
class RegionOfInterest:
    """Normalised bounding box (0.0 – 1.0 per axis)."""
    x_min: float = 0.0
    y_min: float = 0.0
    x_max: float = 1.0
    y_max: float = 1.0


@dataclass(frozen=True)
class ModelSettings:
    """YOLOv8 inference model parameters."""
    model_name: str = "yolov8n-pose.onnx"
    confidence_threshold: float = 0.50
    iou_threshold: float = 0.45
    inference_resolution: int = 320


@dataclass(frozen=True)
class BehaviorRules:
    """Behaviour detection rules applied by the inference engine."""
    detect_fall: bool = True
    detect_inactivity: bool = True
    inactivity_timeout_seconds: int = 300
    alert_cooldown_seconds: int = 60
    fall_angle_threshold_degrees: float = 55.0
    min_keypoint_confidence: float = 0.35
    motion_threshold: int = 100
    active_roi: RegionOfInterest = field(default_factory=RegionOfInterest)
    detect_danger_zone: bool = False
    danger_zone: RegionOfInterest = field(default_factory=RegionOfInterest)
    enable_daily_learning: bool = False


@dataclass(frozen=True)
class LineNotificationSettings:
    """LINE Messaging API push notification settings."""
    enabled: bool = False
    channel_access_token: str = ""
    target_id: str = ""
    notify_on_fall: bool = True
    notify_on_inactivity: bool = True


@dataclass(frozen=True)
class RuntimeConfig:
    """
    Complete runtime configuration fetched from the C# backend.

    Use :meth:`fetch` to obtain a fresh instance from the API, or call
    :meth:`refresh` on an existing :class:`RuntimeConfigLoader` to get
    the latest values.
    """
    camera_url: str = "rtsp://127.0.0.1:10554/tcp/av0_0"
    model_settings: ModelSettings = field(default_factory=ModelSettings)
    behavior_rules: BehaviorRules = field(default_factory=BehaviorRules)
    line_notifications: LineNotificationSettings = field(
        default_factory=LineNotificationSettings,
    )

    # Metadata (not from API)
    fetched_at: float = 0.0
    is_fallback: bool = True


# ---------------------------------------------------------------------------
# Loader — handles fetch + refresh + fallback logic
# ---------------------------------------------------------------------------

class RuntimeConfigLoader:
    """
    Stateful config loader that caches the latest :class:`RuntimeConfig`
    and can periodically re-fetch from the backend.

    Parameters
    ----------
    api_base : str
        Base URL of the C# backend (e.g. ``http://localhost:5000``).
    refresh_interval : float
        Minimum seconds between remote fetches (default 60).
    timeout : float
        HTTP request timeout in seconds (default 5).
    """

    def __init__(
        self,
        api_base: str = "http://localhost:5000",
        refresh_interval: float = 60.0,
        timeout: float = 5.0,
    ) -> None:
        self._api_base = api_base.rstrip("/")
        self._refresh_interval = refresh_interval
        self._timeout = timeout
        self._config: RuntimeConfig = RuntimeConfig()  # defaults
        self._last_fetch: float = 0.0
        self._last_fetch_succeeded: Optional[bool] = None

    # -- public API --------------------------------------------------------

    @property
    def config(self) -> RuntimeConfig:
        """Return the current cached config."""
        return self._config

    def fetch(self) -> RuntimeConfig:
        """
        Fetch configuration from ``GET /api/config``.

        Returns a new :class:`RuntimeConfig` on success, or the fallback
        defaults on any network / parse error.
        """
        url = f"{self._api_base}/api/config"
        try:
            resp = requests.get(url, timeout=self._timeout)
            resp.raise_for_status()
            data: dict = resp.json()
            self._config = self._parse(data)
            self._last_fetch = time.monotonic()
            log = logger.debug if self._last_fetch_succeeded is True else logger.info
            log("Config fetched from %s (fallback=%s)", url, self._config.is_fallback)
            self._last_fetch_succeeded = True
        except requests.RequestException as exc:
            log = logger.debug if self._last_fetch_succeeded is False else logger.warning
            log("Config fetch failed (%s), using fallback defaults", exc)
            self._last_fetch_succeeded = False
            self._config = RuntimeConfig(fetched_at=time.time(), is_fallback=True)
        return self._config

    def refresh(self, force: bool = False) -> RuntimeConfig:
        """
        Re-fetch config only if ``refresh_interval`` has elapsed since the
        last fetch, unless *force* is ``True``.

        Returns
        -------
        RuntimeConfig
            The (possibly updated) configuration.
        """
        elapsed = time.monotonic() - self._last_fetch
        if force or elapsed >= self._refresh_interval:
            return self.fetch()
        return self._config

    # -- parsing -----------------------------------------------------------

    @staticmethod
    def _parse(data: dict) -> RuntimeConfig:
        """Parse the raw JSON dict into a typed :class:`RuntimeConfig`."""
        ms_raw = data.get("model_settings", {})
        br_raw = data.get("behavior_rules", {})
        roi_raw = br_raw.get("active_roi", {})
        dz_raw = br_raw.get("danger_zone", {})
        ln_raw = data.get("line_notifications", {})

        model_settings = ModelSettings(
            model_name=ms_raw.get("model_name", "yolov8n-pose.onnx"),
            confidence_threshold=float(ms_raw.get("confidence_threshold", 0.50)),
            iou_threshold=float(ms_raw.get("iou_threshold", 0.45)),
            inference_resolution=int(ms_raw.get("inference_resolution", 320)),
        )

        roi = RegionOfInterest(
            x_min=float(roi_raw.get("x_min", 0.0)),
            y_min=float(roi_raw.get("y_min", 0.0)),
            x_max=float(roi_raw.get("x_max", 1.0)),
            y_max=float(roi_raw.get("y_max", 1.0)),
        )

        dz = RegionOfInterest(
            x_min=float(dz_raw.get("x_min", 0.0)),
            y_min=float(dz_raw.get("y_min", 0.0)),
            x_max=float(dz_raw.get("x_max", 1.0)),
            y_max=float(dz_raw.get("y_max", 1.0)),
        )

        behavior_rules = BehaviorRules(
            detect_fall=br_raw.get("detect_fall", True),
            detect_inactivity=br_raw.get("detect_inactivity", True),
            inactivity_timeout_seconds=int(br_raw.get("inactivity_timeout_seconds", 300)),
            alert_cooldown_seconds=int(br_raw.get("alert_cooldown_seconds", 60)),
            fall_angle_threshold_degrees=float(br_raw.get("fall_angle_threshold_degrees", 55.0)),
            min_keypoint_confidence=float(br_raw.get("min_keypoint_confidence", 0.35)),
            motion_threshold=int(br_raw.get("motion_threshold", 100)),
            active_roi=roi,
            detect_danger_zone=br_raw.get("detect_danger_zone", False),
            danger_zone=dz,
            enable_daily_learning=br_raw.get("enable_daily_learning", False),
        )

        line_notifications = LineNotificationSettings(
            enabled=ln_raw.get("enabled", False),
            channel_access_token=ln_raw.get("channel_access_token", ""),
            target_id=ln_raw.get("target_id", ""),
            notify_on_fall=ln_raw.get("notify_on_fall", True),
            notify_on_inactivity=ln_raw.get("notify_on_inactivity", True),
        )

        return RuntimeConfig(
            camera_url=data.get("camera_url", "rtsp://127.0.0.1:10554/tcp/av0_0"),
            model_settings=model_settings,
            behavior_rules=behavior_rules,
            line_notifications=line_notifications,
            fetched_at=time.time(),
            is_fallback=False,
        )
