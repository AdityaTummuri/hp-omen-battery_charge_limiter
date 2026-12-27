#!/usr/bin/env python3
"""Standalone HP Battery Charge Limiter daemon & CLI for Linux.

Zero external dependencies (Python 3 stdlib only).

Backend priority (same as omen-space battery_limit.rs):
  1. Native kernel threshold: /sys/class/power_supply/BAT*/charge_control_end_threshold
  2. HP WMI 0x2B sysfs node : /sys/devices/platform/hp-wmi/battery_charge_mode
     with a hysteretic auto (0x0000) <-> inhibit (0x0500) <-> hold (0x0300) loop.

Signals (for systemd & /usr/lib/systemd/system-sleep/ hook):
  SIGTERM / SIGINT : apply off-state policy and exit
  SIGHUP           : reload config file without aborting active charge cycle
  SIGUSR1          : pre-sleep pause + apply off-state policy
  SIGUSR2          : post-resume 500 ms EC settle + reconcile
"""

from __future__ import annotations

import argparse
import configparser
import glob
import os
import signal
import sys
import threading
import time
from dataclasses import dataclass
from pathlib import Path
from typing import Callable, Optional, Protocol

HP_WMI_MODE_PATH = Path("/sys/devices/platform/hp-wmi/battery_charge_mode")
POWER_SUPPLY_DIR = Path("/sys/class/power_supply")
DEFAULT_CONFIG_PATH = Path("/etc/hp-battery-limiter/config.ini")
DEFAULT_STATE_DIR = Path("/var/lib/hp-battery-limiter")
HOLD_UNSUPPORTED_NAME = "battery_hold_unsupported"

ALLOWED_MODES = ("auto", "inhibit", "hold")
POLL_INTERVAL_S = 5.0
DRIFT_CHECK_EVERY_TICKS = 6  # 6 * 5s = 30s


def fw_is_inhibited(mode: str) -> bool:
    return mode in ("inhibit", "inhibit_variant")


def fw_is_blocking(mode: str) -> bool:
    return mode in ("inhibit", "inhibit_variant", "hold")


@dataclass
class LimiterConfig:
    enabled: bool = True
    stop_pct: int = 80
    start_pct: int = 75
    off_hold: bool = True
    bypass: bool = False

    def sanitized(self) -> "LimiterConfig":
        stop = max(50, min(95, int(self.stop_pct)))
        max_start = max(20, stop - 1)
        start = max(20, min(max_start, int(self.start_pct)))
        bypass = bool(self.bypass) if self.enabled else False
        return LimiterConfig(
            enabled=bool(self.enabled),
            stop_pct=stop,
            start_pct=start,
            off_hold=bool(self.off_hold),
            bypass=bypass,
        )

    @classmethod
    def load(cls, path: Path) -> "LimiterConfig":
        cfg = cls()
        if not path.is_file():
            return cfg
        parser = configparser.ConfigParser()
        parser.read(path, encoding="utf-8")
        sec = parser["limiter"] if parser.has_section("limiter") else parser["DEFAULT"]
        cfg.enabled = sec.getboolean("enabled", fallback=cfg.enabled)
        cfg.stop_pct = sec.getint("stop_pct", fallback=cfg.stop_pct)
        cfg.start_pct = sec.getint("start_pct", fallback=cfg.start_pct)
        cfg.off_hold = sec.getboolean("off_hold", fallback=cfg.off_hold)
        cfg.bypass = sec.getboolean("bypass", fallback=cfg.bypass)
        return cfg.sanitized()

    def save(self, path: Path) -> None:
        clean = self.sanitized()
        path.parent.mkdir(parents=True, exist_ok=True)
        content = (
            "[limiter]\n"
            f"enabled = {'true' if clean.enabled else 'false'}\n"
            f"stop_pct = {clean.stop_pct}\n"
            f"start_pct = {clean.start_pct}\n"
            f"off_hold = {'true' if clean.off_hold else 'false'}\n"
            f"bypass = {'true' if clean.bypass else 'false'}\n"
        )
        tmp = path.with_suffix(".tmp")
        tmp.write_text(content, encoding="utf-8")
        os.replace(tmp, path)


@dataclass
class BatteryReading:
    capacity: int
    on_ac: bool
    is_full: bool
    is_charging: bool
    name: str = "BAT0"
    status: str = "Unknown"


class ChargeModeWriter(Protocol):
    def set_mode(self, mode: str) -> None: ...
    def read_mode(self) -> Optional[str]: ...


class HpWmiSysfsBackend:
    def __init__(self, path: Path = HP_WMI_MODE_PATH) -> None:
        self.path = path

    def read_mode(self) -> Optional[str]:
        try:
            text = self.path.read_text(encoding="utf-8").strip()
            return text or None
        except OSError:
            return None

    def is_supported(self) -> bool:
        mode = self.read_mode()
        return mode is not None and mode != "no_battery"

    def set_mode(self, mode: str) -> None:
        if mode not in ALLOWED_MODES:
            raise ValueError(f"Refusing unsafe/unknown mode {mode!r}; allowed: {ALLOWED_MODES}")
        self.path.write_text(f"{mode}\n", encoding="utf-8")


def find_native_threshold_paths(psy_dir: Path = POWER_SUPPLY_DIR) -> list[Path]:
    paths: list[Path] = []
    for raw in sorted(glob.glob(str(psy_dir / "BAT*" / "charge_control_end_threshold"))):
        p = Path(raw)
        try:
            with p.open("w", encoding="utf-8"):
                pass
            paths.append(p)
        except OSError:
            continue
    return paths


def apply_native_threshold(limit_pct: int, psy_dir: Path = POWER_SUPPLY_DIR) -> None:
    paths = find_native_threshold_paths(psy_dir)
    if not paths:
        raise RuntimeError("No writable charge_control_end_threshold node found")
    val = str(max(50, min(100, int(limit_pct))))
    wrote = False
    last_err: Optional[OSError] = None
    for p in paths:
        try:
            p.write_text(f"{val}\n", encoding="utf-8")
            wrote = True
        except OSError as exc:
            last_err = exc
    if not wrote:
        raise RuntimeError(f"Failed to write threshold: {last_err}")


def detect_backend(psy_dir: Path = POWER_SUPPLY_DIR, mode_path: Path = HP_WMI_MODE_PATH) -> str:
    if find_native_threshold_paths(psy_dir):
        return "native_threshold"
    if HpWmiSysfsBackend(mode_path).is_supported():
        return "hp_wmi_0x2b"
    return "none"


def _read_trimmed(path: Path) -> Optional[str]:
    try:
        val = path.read_text(encoding="utf-8").strip()
        return val or None
    except OSError:
        return None


def probe_ac_online(psy_dir: Path = POWER_SUPPLY_DIR) -> bool:
    if not psy_dir.is_dir():
        return False
    for entry in psy_dir.iterdir():
        if not entry.is_dir():
            continue
        scope = _read_trimmed(entry / "scope")
        if scope and scope.lower() == "device":
            continue
        psy_type = (_read_trimmed(entry / "type") or "").lower()
        name = entry.name
        is_ac = (
            psy_type in ("mains", "usb")
            or name.startswith("AC")
            or name.startswith("ADP")
            or name.startswith("ucsi")
        )
        if is_ac and _read_trimmed(entry / "online") == "1":
            return True
    return False


def find_battery_path(psy_dir: Path = POWER_SUPPLY_DIR) -> Optional[Path]:
    if not psy_dir.is_dir():
        return None
    candidates: list[tuple[int, str, Path]] = []
    for entry in psy_dir.iterdir():
        if not entry.is_dir():
            continue
        if (_read_trimmed(entry / "type") or "").lower() != "battery":
            continue
        scope = _read_trimmed(entry / "scope")
        if scope and scope.lower() == "device":
            continue
        if _read_trimmed(entry / "present") == "0":
            continue
        rank = 0 if entry.name == "BAT0" else (1 if entry.name == "BAT1" else 2)
        candidates.append((rank, entry.name, entry))
    if not candidates:
        return None
    candidates.sort(key=lambda item: (item[0], item[1]))
    return candidates[0][2]


def read_battery_reading(psy_dir: Path = POWER_SUPPLY_DIR) -> Optional[BatteryReading]:
    bat_path = find_battery_path(psy_dir)
    if bat_path is None:
        return None
    cap_raw = _read_trimmed(bat_path / "capacity")
    if cap_raw is None:
        return None
    try:
        cap = max(0, min(100, int(cap_raw)))
    except ValueError:
        return None
    status = _read_trimmed(bat_path / "status") or "Unknown"
    st_low = status.lower()
    return BatteryReading(
        capacity=cap,
        on_ac=probe_ac_online(psy_dir),
        is_full=(st_low == "full"),
        is_charging=(st_low == "charging"),
        name=bat_path.name,
        status=status,
    )


class HysteresisLimiter:
    """Faithful port of omen-space battery_limit.rs (hp-charge-limit-rs)."""

    def __init__(self, logger: Optional[Callable[[str], None]] = None) -> None:
        self.state = "starting"
        self.last_written_mode: Optional[str] = None
        self.failing = False
        self.was_on_ac: Optional[bool] = None
        self.force_reconcile = False
        self.hold_supported = True
        self.hold_rejected = False
        self._log = logger

    def _emit(self, msg: str) -> None:
        if self._log is not None:
            self._log(msg)

    def _write_mode(
        self, writer: ChargeModeWriter, mode: str, reason: str, capacity: int
    ) -> bool:
        try:
            writer.set_mode(mode)
            if self.last_written_mode != mode or self.failing:
                self._emit(f"BatteryLimiter [{reason}]: cap={capacity}% -> {mode}")
            self.last_written_mode = mode
            self.failing = False
            return True
        except Exception as exc:
            if not self.failing:
                self._emit(
                    f"BatteryLimiter [{reason}]: cap={capacity}% -> {mode} failed: {exc}"
                )
            self.failing = True
            return False

    def reset_for_reconfigure(self) -> None:
        self.last_written_mode = None
        self.force_reconcile = True

    def on_resume(self) -> None:
        self.last_written_mode = None
        self.force_reconcile = True

    def tick(
        self,
        reading: BatteryReading,
        cfg: LimiterConfig,
        writer: ChargeModeWriter,
        check_fw_drift: bool = True,
    ) -> tuple[bool, LimiterConfig]:
        cleared_bypass = False
        cfg = cfg.sanitized()

        if not cfg.enabled:
            if (
                self.state != "disabled"
                or self.last_written_mode != "auto"
                or self.force_reconcile
            ) and self._write_mode(writer, "auto", "disable", reading.capacity):
                self.state = "disabled"
                self.force_reconcile = False
            return False, cfg

        if cfg.bypass and (reading.is_full or reading.capacity >= 99):
            self._emit("BatteryLimiter: 100% full charge reached; clearing one-shot bypass")
            cfg.bypass = False
            cleared_bypass = True

        # Do not alter EC flags while unplugged; remember AC drop so replug reconciles immediately.
        if not reading.on_ac:
            self.was_on_ac = False
            self.force_reconcile = True
            if self.state == "disabled":
                self.state = "starting"
            return cleared_bypass, cfg

        if self.was_on_ac is False:
            self.force_reconcile = True
            self.last_written_mode = None
        self.was_on_ac = True

        if cfg.bypass:
            if self.state == "bypassed":
                fw = writer.read_mode() if check_fw_drift else None
                fw_blocked = fw is not None and fw_is_blocking(fw)
                if (self.force_reconcile or fw_blocked) and self._write_mode(
                    writer, "auto", "bypass_keep", reading.capacity
                ):
                    self.force_reconcile = False
            elif self._write_mode(writer, "auto", "bypass", reading.capacity):
                self.state = "bypassed"
                self.force_reconcile = False
            return cleared_bypass, cfg

        if self.state in ("disabled", "starting", "bypassed"):
            if reading.capacity <= cfg.start_pct:
                target, nxt, reason = "auto", "charging", "start_below"
            else:
                target, nxt, reason = "inhibit", "limiting", "start_limit"
            if self._write_mode(writer, target, reason, reading.capacity):
                self.state = nxt
                self.force_reconcile = False
            return cleared_bypass, cfg

        if self.state == "charging":
            if reading.capacity >= cfg.stop_pct:
                if self._write_mode(writer, "inhibit", "stop_reached", reading.capacity):
                    self.state = "limiting"
                    self.force_reconcile = False
            else:
                fw = writer.read_mode() if check_fw_drift else None
                fw_blocked = fw is not None and fw_is_blocking(fw)
                if self.force_reconcile or fw_blocked:
                    if fw_blocked:
                        self.last_written_mode = None
                    if self._write_mode(writer, "auto", "reassert_auto", reading.capacity):
                        self.force_reconcile = False
        elif self.state == "limiting":
            if reading.capacity <= cfg.start_pct:
                if self._write_mode(writer, "auto", "resume_charge", reading.capacity):
                    self.state = "charging"
                    self.force_reconcile = False
            else:
                fw_drifted = False
                if check_fw_drift:
                    fw = writer.read_mode()
                    fw_drifted = fw is None or not fw_is_inhibited(fw)
                if self.force_reconcile or reading.is_charging or fw_drifted:
                    if reading.is_charging or fw_drifted:
                        self.last_written_mode = None
                    if self._write_mode(
                        writer, "inhibit", "reassert_inhibit", reading.capacity
                    ):
                        self.force_reconcile = False

        return cleared_bypass, cfg

    def on_shutdown(
        self,
        reading: Optional[BatteryReading],
        cfg: LimiterConfig,
        writer: ChargeModeWriter,
    ) -> Optional[str]:
        cap = reading.capacity if reading is not None else 100
        if not cfg.enabled or cfg.bypass:
            if self.state != "disabled":
                self._write_mode(writer, "auto", "shutdown_auto", cap)
            return "auto"

        want_hold = cfg.off_hold and cap > cfg.start_pct
        if want_hold and self.hold_supported:
            try:
                writer.set_mode("hold")
                self._emit(f"BatteryLimiter [shutdown]: cap={cap}% -> hold")
                self.last_written_mode = "hold"
                return "hold"
            except Exception as exc:
                # Never leave the EC in running-only `inhibit` across power-off.
                if self._write_mode(writer, "auto", "shutdown_hold_fallback", cap):
                    self._emit(
                        f"BatteryLimiter: firmware rejected 'hold' ({exc}); "
                        "treating it as unsupported on this machine"
                    )
                    self.hold_rejected = True
                    return "auto"
                return None

        return "auto" if self._write_mode(writer, "auto", "shutdown", cap) else None


def log_line(msg: str) -> None:
    ts = time.strftime("%Y-%m-%d %H:%M:%S")
    print(f"{ts} {msg}", flush=True)


def run_daemon(config_path: Path, state_dir: Path) -> int:
    stop_event = threading.Event()
    wake_event = threading.Event()
    op_lock = threading.Lock()
    paused = {"value": False}
    reload_flag = {"value": False}
    sleep_flag = {"value": False}
    resume_flag = {"value": False}

    marker_path = state_dir / HOLD_UNSUPPORTED_NAME
    cfg = LimiterConfig.load(config_path)
    limiter = HysteresisLimiter(logger=log_line)
    limiter.hold_supported = not marker_path.exists()
    writer = HpWmiSysfsBackend()

    def apply_off_state(cause: str) -> None:
        with op_lock:
            paused["value"] = True
            backend = detect_backend()
            if backend != "hp_wmi_0x2b":
                return
            reading = read_battery_reading()
            limiter.hold_supported = not marker_path.exists()
            limiter.hold_rejected = False
            log_line(f"Applying off-state policy ({cause})...")
            limiter.on_shutdown(reading, cfg, writer)
            if limiter.hold_rejected:
                try:
                    state_dir.mkdir(parents=True, exist_ok=True)
                    marker_path.write_text("0x2B hold (0x0300) rejected\n", encoding="utf-8")
                except OSError as exc:
                    log_line(f"WARN: could not write hold-unsupported marker: {exc}")

    def handle_stop(signum: int, _frame: object) -> None:
        log_line(f"Received signal {signum}; shutting down...")
        stop_event.set()
        wake_event.set()

    def handle_reload(_signum: int, _frame: object) -> None:
        reload_flag["value"] = True
        wake_event.set()

    def handle_pre_sleep(_signum: int, _frame: object) -> None:
        sleep_flag["value"] = True
        wake_event.set()

    def handle_post_resume(_signum: int, _frame: object) -> None:
        resume_flag["value"] = True
        wake_event.set()

    signal.signal(signal.SIGTERM, handle_stop)
    signal.signal(signal.SIGINT, handle_stop)
    signal.signal(signal.SIGHUP, handle_reload)
    signal.signal(signal.SIGUSR1, handle_pre_sleep)
    signal.signal(signal.SIGUSR2, handle_post_resume)

    log_line(
        f"Starting hp-battery-limiter (backend={detect_backend()}, "
        f"enabled={cfg.enabled}, stop={cfg.stop_pct}%, start={cfg.start_pct}%, "
        f"off_hold={cfg.off_hold}, hold_supported={limiter.hold_supported})"
    )

    tick_count = 0
    while not stop_event.is_set():
        if sleep_flag["value"]:
            sleep_flag["value"] = False
            apply_off_state("pre-sleep")

        if resume_flag["value"]:
            resume_flag["value"] = False
            with op_lock:
                limiter.on_resume()
                paused["value"] = False
            time.sleep(0.5)  # Let EC/ACPI settle after wake.
            log_line("Post-resume wake; reconciling charge limit...")
            tick_count = 0  # Force firmware drift check immediately.

        if reload_flag["value"]:
            reload_flag["value"] = False
            with op_lock:
                cfg = LimiterConfig.load(config_path)
                limiter.reset_for_reconfigure()
            log_line(
                f"Reloaded config: enabled={cfg.enabled}, stop={cfg.stop_pct}%, "
                f"start={cfg.start_pct}%, off_hold={cfg.off_hold}, bypass={cfg.bypass}"
            )
            tick_count = 0

        if not paused["value"]:
            check_fw = (tick_count % DRIFT_CHECK_EVERY_TICKS) == 0
            with op_lock:
                backend = detect_backend()
                reading = read_battery_reading()
                if backend == "native_threshold":
                    cleared = False
                    if cfg.bypass and reading and (reading.is_full or reading.capacity >= 99):
                        cfg.bypass = False
                        cleared = True
                    target = 100 if (not cfg.enabled or cfg.bypass) else cfg.stop_pct
                    try:
                        apply_native_threshold(target)
                    except Exception as exc:
                        log_line(f"WARN: native threshold write failed: {exc}")
                    if cleared:
                        cfg.save(config_path)
                elif backend == "hp_wmi_0x2b" and reading is not None:
                    cleared, cfg = limiter.tick(reading, cfg, writer, check_fw_drift=check_fw)
                    if cleared:
                        cfg.save(config_path)
            tick_count += 1

        wake_event.wait(timeout=POLL_INTERVAL_S)
        wake_event.clear()

    apply_off_state("shutdown")
    return 0


def run_selftest() -> int:
    class FakeWriter:
        def __init__(self) -> None:
            self.calls: list[str] = []
            self.current = "auto"
            self.fail_next = False
            self.reject_hold = False
            self.fail_all = False

        def set_mode(self, mode: str) -> None:
            if mode not in ALLOWED_MODES:
                raise ValueError(f"Unsafe mode {mode}")
            if self.fail_next:
                self.fail_next = False
                raise OSError("simulated WMI error")
            if self.fail_all:
                raise OSError("sysfs node gone")
            if self.reject_hold and mode == "hold":
                raise OSError("Input/output error (0x35)")
            self.calls.append(mode)
            self.current = mode

        def read_mode(self) -> Optional[str]:
            return self.current

    # 1. Hysteresis band + deadband
    lim = HysteresisLimiter()
    fw = FakeWriter()
    c = LimiterConfig(enabled=True, stop_pct=80, start_pct=75, off_hold=True, bypass=False)
    _, c = lim.tick(BatteryReading(60, True, False, True), c, fw)
    assert lim.state == "charging" and fw.current == "auto"
    _, c = lim.tick(BatteryReading(78, True, False, True), c, fw)
    assert lim.state == "charging"
    _, c = lim.tick(BatteryReading(80, True, False, False), c, fw)
    assert lim.state == "limiting" and fw.current == "inhibit"
    _, c = lim.tick(BatteryReading(77, True, False, False), c, fw)
    assert lim.state == "limiting"
    _, c = lim.tick(BatteryReading(75, True, False, False), c, fw)
    assert lim.state == "charging" and fw.current == "auto"

    # 2. Unplugged skips writes; replug reconciles inside deadband
    lim = HysteresisLimiter()
    fw = FakeWriter()
    lim.tick(BatteryReading(82, True, False, False), c, fw)
    before = len(fw.calls)
    lim.tick(BatteryReading(50, False, False, False), c, fw)
    assert len(fw.calls) == before
    fw.current = "auto"
    lim.tick(BatteryReading(77, True, False, False), c, fw, check_fw_drift=False)
    assert fw.current == "inhibit" and lim.state == "limiting"

    # 3. Silent drift & charging flag inside deadband
    fw.current = "auto"
    lim.tick(BatteryReading(77, True, False, False), c, fw, check_fw_drift=True)
    assert fw.current == "inhibit"
    calls_now = len(fw.calls)
    lim.tick(BatteryReading(77, True, False, True), c, fw, check_fw_drift=False)
    assert len(fw.calls) == calls_now + 1 and fw.current == "inhibit"

    # 4. One-shot bypass auto-clears at 100%
    c.bypass = True
    cleared, c = lim.tick(BatteryReading(85, True, False, True), c, fw)
    assert not cleared and lim.state == "bypassed" and fw.current == "auto"
    cleared, c = lim.tick(BatteryReading(100, True, True, False), c, fw)
    assert cleared and not c.bypass and lim.state == "limiting" and fw.current == "inhibit"

    # 5. Hold rejected falls back to auto and marks hold_rejected
    lim = HysteresisLimiter()
    fw = FakeWriter()
    fw.current = "inhibit"
    fw.reject_hold = True
    assert lim.on_shutdown(BatteryReading(85, True, False, False), c, fw) == "auto"
    assert lim.hold_rejected and fw.current == "auto"

    # 6. All writes failing does NOT mark hold_rejected
    lim = HysteresisLimiter()
    fw = FakeWriter()
    fw.fail_all = True
    assert lim.on_shutdown(BatteryReading(85, True, False, False), c, fw) is None
    assert not lim.hold_rejected

    # 7. Whitelist enforcement
    try:
        HpWmiSysfsBackend().set_mode("discharge")
        raise AssertionError("Should have rejected unsafe mode")
    except ValueError:
        pass

    print("ALL 7 SELF-TESTS PASSED")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Standalone HP WMI 0x2B battery charge limiter")
    parser.add_argument("--config", type=Path, default=DEFAULT_CONFIG_PATH)
    parser.add_argument("--state-dir", type=Path, default=DEFAULT_STATE_DIR)
    sub = parser.add_subparsers(dest="cmd")
    sub.add_parser("run", help="Run background hysteresis daemon")
    sub.add_parser("probe", help="Read-only hardware backend check")
    sub.add_parser("status", help="Show battery reading and firmware mode")
    sub.add_parser("selftest", help="Run unit tests for hysteresis logic")
    set_p = sub.add_parser("set-mode", help="Manual whitelisted mode write (auto|inhibit|hold)")
    set_p.add_argument("mode", choices=ALLOWED_MODES)

    args = parser.parse_args()
    cmd = args.cmd or "run"

    if cmd == "selftest":
        return run_selftest()
    if cmd == "probe":
        backend = detect_backend()
        bat = read_battery_reading()
        fw = HpWmiSysfsBackend().read_mode()
        print(f"backend          : {backend}")
        print(f"battery          : {bat}")
        print(f"hp_wmi_mode_path : {HP_WMI_MODE_PATH} (exists={HP_WMI_MODE_PATH.exists()}, value={fw!r})")
        print(f"native_nodes     : {[str(p) for p in find_native_threshold_paths()]}")
        return 0 if backend != "none" else 1
    if cmd == "status":
        bat = read_battery_reading()
        fw = HpWmiSysfsBackend().read_mode()
        print(f"backend={detect_backend()} battery={bat} firmware_mode={fw!r}")
        return 0
    if cmd == "set-mode":
        HpWmiSysfsBackend().set_mode(args.mode)
        print(f"OK: set mode -> {args.mode}")
        return 0
    return run_daemon(args.config, args.state_dir)


if __name__ == "__main__":
    sys.exit(main())
