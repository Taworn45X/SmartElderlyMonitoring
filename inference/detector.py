"""
ONNX YOLOv8-Pose Detector
~~~~~~~~~~~~~~~~~~~~~~~~~~

Runs YOLOv8-Pose inference via ONNX Runtime on CPU (Raspberry Pi 5).
No PyTorch dependency — only ``onnxruntime``, ``numpy``, and ``cv2``.

The detector handles the full pipeline:
    preprocess → ONNX session.run → postprocess (NMS + keypoint extraction)

Output format per detection:
    - boxes  : ``(N, 4)`` — ``[x1, y1, x2, y2]`` in original pixel coords
    - keypoints: ``(N, 17, 3)`` — ``[x, y, confidence]`` per COCO keypoint
"""

from __future__ import annotations

import logging
from pathlib import Path
from typing import Tuple

import cv2
import numpy as np

logger = logging.getLogger(__name__)


class PoseDetector:
    """
    YOLOv8-Pose detector backed by ONNX Runtime.

    Parameters
    ----------
    model_path : str | Path
        Path to the exported ``.onnx`` model file.
    conf_threshold : float
        Minimum detection confidence (0–1).
    iou_threshold : float
        IoU threshold for Non-Maximum Suppression.
    imgsz : int
        Model input image size (square). Default 640.
    """

    # -----------------------------------------------------------------
    # COCO 17-keypoint indices
    # -----------------------------------------------------------------
    NOSE: int = 0
    LEFT_EYE: int = 1
    RIGHT_EYE: int = 2
    LEFT_EAR: int = 3
    RIGHT_EAR: int = 4
    LEFT_SHOULDER: int = 5
    RIGHT_SHOULDER: int = 6
    LEFT_ELBOW: int = 7
    RIGHT_ELBOW: int = 8
    LEFT_WRIST: int = 9
    RIGHT_WRIST: int = 10
    LEFT_HIP: int = 11
    RIGHT_HIP: int = 12
    LEFT_KNEE: int = 13
    RIGHT_KNEE: int = 14
    LEFT_ANKLE: int = 15
    RIGHT_ANKLE: int = 16

    NUM_KEYPOINTS: int = 17

    # Keypoint index → human-readable name
    KEYPOINT_NAMES: dict[int, str] = {
        0: "nose",       1: "left_eye",      2: "right_eye",
        3: "left_ear",   4: "right_ear",
        5: "left_shoulder", 6: "right_shoulder",
        7: "left_elbow",    8: "right_elbow",
        9: "left_wrist",   10: "right_wrist",
        11: "left_hip",    12: "right_hip",
        13: "left_knee",   14: "right_knee",
        15: "left_ankle",  16: "right_ankle",
    }

    def __init__(
        self,
        model_path: str | Path,
        conf_threshold: float = 0.5,
        iou_threshold: float = 0.45,
        imgsz: int = 640,
    ) -> None:
        import onnxruntime as ort

        self.model_path = Path(model_path)
        if not self.model_path.exists():
            raise FileNotFoundError(f"ONNX model not found: {self.model_path}")

        self.conf_threshold = conf_threshold
        self.iou_threshold = iou_threshold
        self.imgsz = imgsz

        # Create ONNX inference session (CPU) with multi-core options optimized for Pi 5 CPU
        sess_options = ort.SessionOptions()
        sess_options.intra_op_num_threads = 4  # Pi 5 has 4 ARM Cortex-A76 physical cores
        sess_options.inter_op_num_threads = 1
        sess_options.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
        sess_options.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        
        providers = ["CPUExecutionProvider"]
        self._session = ort.InferenceSession(
            str(self.model_path),
            sess_options,
            providers=providers,
        )

        # Cache input / output metadata
        inp = self._session.get_inputs()[0]
        self._input_name: str = inp.name
        self._input_shape: list[int] = inp.shape  # e.g. [1, 3, 640, 640]
        if len(self._input_shape) == 4 and isinstance(self._input_shape[2], int):
            self.imgsz = self._input_shape[2]

        self._output_names: list[str] = [
            o.name for o in self._session.get_outputs()
        ]

        logger.info(
            "PoseDetector loaded: %s (input=%s, outputs=%s)",
            self.model_path.name,
            self._input_shape,
            self._output_names,
        )

    # -----------------------------------------------------------------
    # Public API
    # -----------------------------------------------------------------

    def detect(
        self,
        frame: np.ndarray,
    ) -> Tuple[np.ndarray, np.ndarray]:
        """
        Run full detection pipeline on a BGR frame.

        Parameters
        ----------
        frame : np.ndarray
            Input image in BGR format (H, W, 3), uint8.

        Returns
        -------
        keypoints : np.ndarray
            Shape ``(N, 17, 3)`` — ``[x, y, conf]`` per keypoint per person,
            in original pixel coordinates.
        boxes : np.ndarray
            Shape ``(N, 4)`` — ``[x1, y1, x2, y2]`` per detection,
            in original pixel coordinates.
        """
        blob, (ratio, (pad_w, pad_h)) = self.preprocess(frame)

        # ONNX inference
        outputs = self._session.run(self._output_names, {self._input_name: blob})
        raw_output = outputs[0]  # shape: (1, 56, num_proposals)

        keypoints, boxes = self.postprocess(
            raw_output,
            original_shape=frame.shape[:2],
            ratio=ratio,
            pad=(pad_w, pad_h),
        )
        return keypoints, boxes

    # -----------------------------------------------------------------
    # Preprocessing
    # -----------------------------------------------------------------

    def preprocess(
        self,
        frame: np.ndarray,
    ) -> Tuple[np.ndarray, Tuple[float, Tuple[float, float]]]:
        """
        Resize, pad, normalize, and transpose a BGR frame for ONNX input.

        Steps:
            1. Letter-box resize to ``(imgsz, imgsz)`` preserving aspect ratio
            2. BGR → RGB
            3. Normalize pixel values to [0, 1]
            4. HWC → CHW transpose
            5. Add batch dimension → ``(1, 3, imgsz, imgsz)``

        Returns
        -------
        blob : np.ndarray
            ``float32`` tensor of shape ``(1, 3, imgsz, imgsz)``.
        (ratio, (pad_w, pad_h)) : tuple
            Scaling ratio and padding offsets for coordinate mapping.
        """
        h, w = frame.shape[:2]
        target = self.imgsz

        # Compute scale ratio (letter-box)
        ratio = min(target / w, target / h)
        new_w, new_h = int(round(w * ratio)), int(round(h * ratio))

        # Resize
        resized = cv2.resize(frame, (new_w, new_h), interpolation=cv2.INTER_LINEAR)

        # Compute padding
        pad_w = (target - new_w) / 2.0
        pad_h = (target - new_h) / 2.0
        top = int(round(pad_h - 0.1))
        bottom = int(round(pad_h + 0.1))
        left = int(round(pad_w - 0.1))
        right = int(round(pad_w + 0.1))

        # Pad with grey (114)
        padded = cv2.copyMakeBorder(
            resized, top, bottom, left, right,
            cv2.BORDER_CONSTANT, value=(114, 114, 114),
        )

        # BGR → RGB, normalize, HWC→CHW, add batch dim
        blob = padded[:, :, ::-1].astype(np.float32) / 255.0
        blob = np.ascontiguousarray(blob.transpose(2, 0, 1))
        blob = blob[np.newaxis, ...]  # (1, 3, H, W)

        return blob, (ratio, (pad_w, pad_h))

    # -----------------------------------------------------------------
    # Postprocessing
    # -----------------------------------------------------------------

    def postprocess(
        self,
        raw_output: np.ndarray,
        original_shape: Tuple[int, int],
        ratio: float,
        pad: Tuple[float, float],
    ) -> Tuple[np.ndarray, np.ndarray]:
        """
        Apply NMS and extract bounding boxes + keypoints.

        YOLOv8-Pose raw output shape: ``(1, 56, num_proposals)``
            - rows 0..3   : cx, cy, w, h  (box center + size, in model coords)
            - row  4       : person confidence
            - rows 5..55  : 17 keypoints × 3 (x, y, conf)

        Parameters
        ----------
        raw_output : np.ndarray
            Raw ONNX output, shape ``(1, 56, N)``.
        original_shape : (int, int)
            Original frame ``(H, W)``.
        ratio : float
            Letter-box scaling ratio.
        pad : (float, float)
            Padding ``(pad_w, pad_h)`` applied during preprocessing.

        Returns
        -------
        keypoints : np.ndarray
            ``(M, 17, 3)`` in original pixel coordinates.
        boxes : np.ndarray
            ``(M, 4)`` ``[x1, y1, x2, y2]`` in original pixel coordinates.
        """
        # Transpose: (1, 56, N) → (N, 56)
        predictions = raw_output[0].T  # (N, 56)

        # Extract confidence and filter
        confidences = predictions[:, 4]
        mask = confidences >= self.conf_threshold
        predictions = predictions[mask]
        confidences = confidences[mask]

        if len(predictions) == 0:
            return np.empty((0, 17, 3), dtype=np.float32), np.empty((0, 4), dtype=np.float32)

        # Convert cx, cy, w, h → x1, y1, x2, y2 (still in model coords)
        boxes_xywh = predictions[:, :4]
        boxes_xyxy = self._xywh_to_xyxy(boxes_xywh)

        # NMS via OpenCV
        indices = cv2.dnn.NMSBoxes(
            bboxes=boxes_xywh.tolist(),       # cv2 expects xywh (center)
            scores=confidences.tolist(),
            score_threshold=self.conf_threshold,
            nms_threshold=self.iou_threshold,
        )

        if len(indices) == 0:
            return np.empty((0, 17, 3), dtype=np.float32), np.empty((0, 4), dtype=np.float32)

        # Flatten indices (cv2 may return column vector)
        indices = np.array(indices).flatten()

        # Gather surviving detections
        boxes_xyxy = boxes_xyxy[indices]
        kpt_raw = predictions[indices, 5:]  # (M, 51) → 17 × 3

        # Rescale boxes to original coordinates
        pad_w, pad_h = pad
        boxes_xyxy[:, [0, 2]] = (boxes_xyxy[:, [0, 2]] - pad_w) / ratio
        boxes_xyxy[:, [1, 3]] = (boxes_xyxy[:, [1, 3]] - pad_h) / ratio

        # Clip to original frame bounds
        orig_h, orig_w = original_shape
        boxes_xyxy[:, [0, 2]] = np.clip(boxes_xyxy[:, [0, 2]], 0, orig_w)
        boxes_xyxy[:, [1, 3]] = np.clip(boxes_xyxy[:, [1, 3]], 0, orig_h)

        # Reshape keypoints: (M, 51) → (M, 17, 3) and rescale x,y
        keypoints = kpt_raw.reshape(-1, self.NUM_KEYPOINTS, 3).copy()
        keypoints[:, :, 0] = (keypoints[:, :, 0] - pad_w) / ratio  # x
        keypoints[:, :, 1] = (keypoints[:, :, 1] - pad_h) / ratio  # y

        # Clip keypoint coordinates
        keypoints[:, :, 0] = np.clip(keypoints[:, :, 0], 0, orig_w)
        keypoints[:, :, 1] = np.clip(keypoints[:, :, 1], 0, orig_h)

        return keypoints.astype(np.float32), boxes_xyxy.astype(np.float32)

    # -----------------------------------------------------------------
    # Helpers
    # -----------------------------------------------------------------

    @staticmethod
    def _xywh_to_xyxy(xywh: np.ndarray) -> np.ndarray:
        """Convert [cx, cy, w, h] to [x1, y1, x2, y2]."""
        xyxy = np.empty_like(xywh)
        half_w = xywh[:, 2] / 2.0
        half_h = xywh[:, 3] / 2.0
        xyxy[:, 0] = xywh[:, 0] - half_w
        xyxy[:, 1] = xywh[:, 1] - half_h
        xyxy[:, 2] = xywh[:, 0] + half_w
        xyxy[:, 3] = xywh[:, 1] + half_h
        return xyxy

    def update_thresholds(
        self,
        conf_threshold: float | None = None,
        iou_threshold: float | None = None,
    ) -> None:
        """Hot-update detection thresholds (e.g. from config refresh)."""
        if conf_threshold is not None:
            self.conf_threshold = float(conf_threshold)
        if iou_threshold is not None:
            self.iou_threshold = float(iou_threshold)
        logger.debug(
            "Thresholds updated: conf=%.2f, iou=%.2f",
            self.conf_threshold,
            self.iou_threshold,
        )
