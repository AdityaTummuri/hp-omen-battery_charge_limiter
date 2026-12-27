<div align="center">
  <img src="assets/logo.png" alt="HP Battery Limiter logo" width="128" height="128" />
  <h1>HP Battery Limiter</h1>
  <p>
    <strong>Ultra-light HP WMI <code>0x2B</code> (<code>GBCC</code>/<code>SBCC</code>) hysteretic battery charge limiter for Windows &amp; Linux</strong><br />
    Built for HP OMEN &amp; Victus laptops without native percentage charge-limit thresholds.
  </p>
  <p>
    <a href="https://github.com/AdityaTummuri/hp-omen-battery_charge_limiter/releases/latest">
      <img src="https://img.shields.io/github/v/release/AdityaTummuri/hp-omen-battery_charge_limiter?style=for-the-badge&color=10b981&label=Release" alt="Latest Release" />
    </a>
    <a href="https://github.com/AdityaTummuri/hp-omen-battery_charge_limiter/releases/latest/download/HpBatteryLimiter.exe">
      <img src="https://img.shields.io/badge/Download-HpBatteryLimiter.exe-10b981?style=for-the-badge&logo=windows&logoColor=white" alt="Download Windows EXE" />
    </a>
    <img src="https://img.shields.io/badge/OS-Windows%2010%2F11%20%7C%20Linux-2563eb?style=for-the-badge" alt="OS Support" />
    <img src="https://img.shields.io/badge/License-MIT%20%2F%20GPL--2.0--or--later-475569?style=for-the-badge" alt="License" />
  </p>
</div>

---

## Download (Windows)

Grab the standalone executable directly — **no Python, Visual Studio, or extra runtimes required**:

- **Direct download:** [`HpBatteryLimiter.exe` (Latest Release)](https://github.com/AdityaTummuri/hp-omen-battery_charge_limiter/releases/latest/download/HpBatteryLimiter.exe)
- **All releases & checksums:** [GitHub Releases](https://github.com/AdityaTummuri/hp-omen-battery_charge_limiter/releases)
- **Prefer building yourself?** Run `windows\build.bat` (uses Windows' built-in `.NET Framework 4.x csc.exe` — ~145 KB including multi-res icon).

> **Windows SmartScreen note:** Because the release binary is unsigned and community-built, Windows Defender SmartScreen may show *"Windows protected your PC"* on first launch. Click **More info → Run anyway** (or verify the SHA-256 hash in `SHA256SUMS.txt` on the release page, or compile directly from `windows/HpBatteryLimiter.cs`).

---

## Key Features

- **Software hysteresis over HP WMI `0x2B`** — emulates **Min (`start_pct`)** and **Max (`stop_pct`)** thresholds by toggling the EC charge switch between `auto` (`0x0000`) and `inhibit` (`0x0500`), with optional `hold` (`0x0300`) across sleep/shutdown.
- **Strictly safe firmware write whitelist** — only `auto`, `inhibit`, and `hold` are ever sent. Force-discharge (`0x0200`) and shipping modes (`0x0600` / `0x0700`) are rejected by code.
- **OMEN Conflict Guard (v2.0)** — designed to coexist with **OMEN Gaming Hub** without losing the limit or getting killed:
  - Reads firmware `0x2B` before re-asserting when Windows' charging flag lags behind `inhibit` (eliminates unnecessary WMI writes and log spam).
  - Immediately restores `inhibit` or `auto` when OMEN Gaming Hub / BIOS overwrites `0x2B`, and displays the blocked-override count in the UI and tray menu.
  - Retries transient WMI contention errors (`CallCanceled`, `ServerTooBusy`, `Timedout`, `RPC_E_CALL_REJECTED`, etc.) with backoff and **never** drops a previously confirmed laptop into "Unsupported".
  - Dynamically tightens firmware drift checks to **15 s** while OMEN Gaming Hub is running (and **10 s** for 2 minutes after an override), relaxing back to **30 s** when idle.
  - Dual-stage resume reconciliation (`t+0.5s` and `t+5s`) catches post-wake EC/OMEN resets.
- **Ultra-lightweight** — zero-allocation `GetSystemPowerStatus` polling, cached WMI scope/instance/schema metadata, lazy UI log updates, clean GDI/handle disposal, and automatic working-set trimming when hidden to the tray.
- **Battery-safe, non-expiring autostart** — Task Scheduler XML (`v1.2`) configures `DisallowStartIfOnBatteries=false`, `StopIfGoingOnBatteries=false`, `ExecutionTimeLimit=PT0S` (never killed on battery or after 72 hours), and `RestartOnFailure` — zero UAC prompt at login.
- **Polished dark UI & tray controls** — custom embedded logo, High-DPI aware layout, live battery gauge bar with Min/Max threshold markers, quick presets (`80/75`, `70/65`, `60/55`, `90/85`), one-shot 100% bypass, single-instance bring-to-front, and copyable read-only diagnostics.
- **Dual-boot friendly** — handles `hold` (`0x03`) seamlessly when switching between Windows and Linux. Falls back cleanly to native Linux `charge_control_end_threshold` when available.

---

## Verified Hardware

| Model | Board | BIOS | OS | `0x2B` (`auto`/`inhibit`) | `hold` (`0x0300`) | Notes |
| --- | --- | --- | --- | --- | --- | --- |
| HP OMEN by HP Gaming Laptop 16-xd0xxx | `8BCD` | `F.31` | Windows 11 | Supported | Supported | Tested with `OmenCommandCenterBackground` & `OmenCap` running |
| HP OMEN 15-ek0xxx | `878A` | `F.20` | Linux / Windows protocol | Supported | Unsupported (`0x35`) | Auto-falls back to `auto` and persists `hold_unsupported=true` |

*Other HP OMEN / Victus models exposing `root\wmi:hpqBIntM` command `0x2B` should work — run the read-only probe first to check.*

---

## Quick Start

### Windows

1. **Optional read-only check** — open **PowerShell as Administrator** inside `windows\` and run:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\probe.ps1
   ```
   Confirm it prints `SUPPORTED!`.
2. **Download or build:**
   - **Recommended:** Download [`HpBatteryLimiter.exe`](https://github.com/AdityaTummuri/hp-omen-battery_charge_limiter/releases/latest/download/HpBatteryLimiter.exe) from GitHub Releases.
   - **Or build from source:** Double-click `windows\build.bat` (compiles with built-in `csc.exe` and runs `ALL 8 SELF-TESTS PASSED`).
3. **Run & configure:**
   - Double-click `HpBatteryLimiter.exe` and accept the UAC prompt (required for `root\wmi`).
   - Set **Max charge (Stop %)** (default `80`) and **Min charge (Resume %)** (default `75`), leave **OMEN Conflict Guard** checked, and click **Apply**.
   - Closing (`X`) or clicking **Hide to Tray** keeps the limiter running silently with minimal RAM.
   - *(Optional)* Check **Start at Windows login (no UAC, battery-safe task)** so it launches automatically on boot.

See [`windows/README.md`](windows/README.md) for CLI flags, config keys, OMEN Gaming Hub details, and uninstall steps.

### Linux

```bash
chmod +x linux/probe.sh
./linux/probe.sh
```

If native `charge_control_end_threshold` is missing, build/load [`driver/`](driver/README.md) (patched `hp-wmi` kernel module) and install the zero-dependency Python 3 daemon from [`linux/`](linux/README.md).

See [`GUIDE.md`](GUIDE.md) for the complete protocol specification, state machine diagram, and troubleshooting guide.

---

## Repository Layout

| Path | Description |
| --- | --- |
| [`assets/logo.png`](assets/logo.png) | App logo & README icon |
| [`windows/`](windows/README.md) | Single-file C# 5 WinForms tray app (`HpBatteryLimiter.cs`), multi-res `app.ico`, `build.bat`, and read-only `probe.ps1` |
| [`linux/`](linux/README.md) | Zero-dependency Python 3 daemon (`hp_battery_limiter.py`), systemd unit, sleep hook, read-only `probe.sh`, and example config |
| [`driver/`](driver/README.md) | Patched Linux `hp-wmi` kernel module (`battery_charge_mode` / WMI `0x2B`), licensed under **GPL-2.0-or-later** |
| [`GUIDE.md`](GUIDE.md) | Complete protocol reference, hysteresis state machine, Windows & Linux setup, and troubleshooting |

---

## Attribution & License

Architecture, hysteresis state machine, safe firmware mode whitelist, and shutdown `hold` fallback adapted from [`omen-space`](https://github.com/yunusemreyl/OmenCtl) and [`kralonur/hp-charge-limit-rs`](https://github.com/kralonur/hp-charge-limit-rs).

- Root, `assets/`, `windows/`, and `linux/`: **MIT** (see [`LICENSE`](LICENSE))
- `driver/` (`hp-wmi.c` and compiled `hp-wmi.ko`): **GPL-2.0-or-later** (see [`driver/LICENSE`](driver/LICENSE))
