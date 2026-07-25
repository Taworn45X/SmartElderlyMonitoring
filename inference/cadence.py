"""Adaptive inference scheduling for low-power safety monitoring.

Motion remains a useful CPU-saving signal, but it must never become a hard
gate: a person who has fallen or stopped moving is exactly the case that still
needs periodic pose observations.
"""

from __future__ import annotations

from dataclasses import dataclass


@dataclass(frozen=True)
class CadenceConfig:
    """Intervals and state holds used by :class:`AdaptiveInferenceCadence`."""

    moving_interval_seconds: float = 0.2
    recent_person_interval_seconds: float = 0.5
    empty_interval_seconds: float = 1.0
    person_hold_seconds: float = 30.0
    risk_hold_seconds: float = 30.0

    def __post_init__(self) -> None:
        values = {
            "moving_interval_seconds": self.moving_interval_seconds,
            "recent_person_interval_seconds": self.recent_person_interval_seconds,
            "empty_interval_seconds": self.empty_interval_seconds,
            "person_hold_seconds": self.person_hold_seconds,
            "risk_hold_seconds": self.risk_hold_seconds,
        }
        invalid = [name for name, value in values.items() if value <= 0.0]
        if invalid:
            raise ValueError(f"Cadence values must be positive: {', '.join(invalid)}")


class AdaptiveInferenceCadence:
    """Choose an inference rate from motion and recent safety observations.

    The scheduler accepts an explicit monotonic timestamp so live inference and
    offline replay can exercise exactly the same policy.
    """

    def __init__(self, config: CadenceConfig | None = None) -> None:
        self.config = config or CadenceConfig()
        self.reset()

    def reset(self) -> None:
        """Forget timing and observations, for example after a camera restart."""
        self._last_inference_at: float | None = None
        self._last_person_seen_at: float | None = None
        self._risk_until: float | None = None
        self._was_moving = False

    def note_observation(
        self,
        *,
        now: float,
        person_count: int,
        risk_detected: bool = False,
    ) -> None:
        """Record results from an actual model inference, never from cached poses."""
        if person_count > 0:
            self._last_person_seen_at = now
        if risk_detected:
            self._risk_until = now + self.config.risk_hold_seconds

    def interval_seconds(self, *, now: float, is_moving: bool) -> float:
        """Return the active maximum gap between real model observations."""
        if self._risk_until is not None and now <= self._risk_until:
            return self.config.moving_interval_seconds
        if is_moving:
            return self.config.moving_interval_seconds
        if (
            self._last_person_seen_at is not None
            and 0.0 <= now - self._last_person_seen_at <= self.config.person_hold_seconds
        ):
            return self.config.recent_person_interval_seconds
        return self.config.empty_interval_seconds

    def should_infer(self, *, now: float, is_moving: bool) -> bool:
        """Return true and advance the schedule when a model run is due."""
        motion_started = is_moving and not self._was_moving
        self._was_moving = is_moving

        if self._last_inference_at is None or now < self._last_inference_at:
            if self._last_inference_at is not None:
                self.reset()
                self._was_moving = is_moving
            self._last_inference_at = now
            return True

        if motion_started or now - self._last_inference_at >= self.interval_seconds(
            now=now,
            is_moving=is_moving,
        ):
            self._last_inference_at = now
            return True
        return False
