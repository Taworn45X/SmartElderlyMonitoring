"""
EdgeAI Inference Engine
~~~~~~~~~~~~~~~~~~~~~~~

YOLOv8-Pose fall detection & behavior analysis for Raspberry Pi 5.
Runs on ONNX Runtime (no PyTorch required).

Exports:
    InferenceEngine  — Main orchestrator (camera → detect → analyze → notify)
    PoseDetector     — ONNX-based YOLOv8-Pose person + keypoint detector
    PoseEstimator    — Skeleton extraction & joint angle computation
    BehaviorAnalyzer — Fall detection & inactivity detection via keypoint history
    Notifier         — REST API notifier to C# ASP.NET Core backend
"""

from inference.config import RuntimeConfig, RegionOfInterest, RuntimeConfigLoader
from inference.detector import PoseDetector

__all__ = [
    "RuntimeConfig",
    "RegionOfInterest",
    "RuntimeConfigLoader",
    "PoseDetector",
]

__version__ = "0.1.0"
