# hp-omen-battery_charge_limiter

Lightweight, standalone **HP WMI `0x2B` (`GBCC`/`SBCC`)** hysteretic battery charge limiter for **Windows** and **Linux**, designed for HP OMEN / Victus laptops that do not expose native percentage charge-limit thresholds.

- Emulates **min (`start_pct`)** and **max (`stop_pct`)** charge limits in software by toggling the firmware charge switch between `auto` (`0x0000`) and `inhibit` (`0x0500`), with optional `hold` (`0x0300`) across sleep/shutdown.
- Strictly whitelists firmware writes to `auto`, `inhibit`, and `hold` (force-discharge `0x0200` and shipping modes `0x0600`/`0x0700` are never sent).
- Falls back cleanly to native Linux `charge_control_end_threshold` when available.
- Source-only (nothing pre-built).

## Layout

| Path | Description |
| --- | --- |
| [`GUIDE.md`](GUIDE.md) | Complete protocol reference, hysteresis state machine, Windows & Linux setup, and troubleshooting |
| [`windows/`](windows/README.md) | Single-file C# 5 WinForms tray app (`HpBatteryLimiter.cs`), `build.bat` (uses Windows' built-in `csc.exe`), and read-only `probe.ps1` |
| [`linux/`](linux/README.md) | Zero-dependency Python 3 daemon (`hp_battery_limiter.py`), systemd unit, sleep hook, read-only `probe.sh`, and example config |
| [`driver/`](driver/README.md) | Patched Linux `hp-wmi` kernel module (`battery_charge_mode` / WMI `0x2B`), licensed separately under **GPL-2.0-or-later** |

## Quick Start

- **Windows:** Read [`windows/README.md`](windows/README.md) — run `probe.ps1` (read-only), then compile with `build.bat`.
- **Linux:** Read [`linux/README.md`](linux/README.md) — run `./probe.sh` (read-only), build/install [`driver/`](driver/README.md) if `battery_charge_mode` is missing, then enable `hp-battery-limiter.service`.
- **Full Technical Guide:** See [`GUIDE.md`](GUIDE.md).

## Attribution & License

Architecture, hysteresis state machine, safe firmware mode whitelist, and shutdown `hold` fallback adapted from [`omen-space`](https://github.com/yunusemreyl/OmenCtl) and [`kralonur/hp-charge-limit-rs`](https://github.com/kralonur/hp-charge-limit-rs).

- Root, `windows/`, and `linux/`: **MIT** (see [`LICENSE`](LICENSE))
- `driver/` (`hp-wmi.c` and compiled `hp-wmi.ko`): **GPL-2.0-or-later** (see [`driver/LICENSE`](driver/LICENSE))
