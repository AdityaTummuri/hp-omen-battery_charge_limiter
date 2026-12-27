<div align="center">
  <img src="../assets/logo.png" alt="HP Battery Limiter logo" width="84" height="84" />
  <h1>HP Battery Limiter for Windows (<code>WMI 0x2B</code>)</h1>
  <p>Ultra-light, zero-dependency Windows system tray app with <strong>OMEN Conflict Guard</strong>.</p>
</div>

---

## Features

- **Zero external dependencies** — single-file C# 5 WinForms app compiled with Windows' built-in `.NET Framework 4.x` compiler (`csc.exe`) into a ~145 KB standalone `.exe` (including the 6-size embedded `app.ico`).
- **OMEN Conflict Guard (v2.0)** — coexists peacefully with **OMEN Gaming Hub** (`OmenCommandCenterBackground`, `OmenCap`, `HPOmenCap`):
  - Checks firmware `0x2B` before re-writing when Windows' charging flag lags behind `inhibit` (prevents WMI write contention & log spam).
  - Immediately restores `inhibit` or `auto` if OMEN Gaming Hub / BIOS flips `0x2B`, and displays the blocked-override count in the UI and tray menu.
  - Retries transient WMI busy/contention errors with backoff (`80 ms`, `200 ms`) and keeps a confirmed machine active instead of flipping to *Unsupported*.
  - Adaptive drift checks: **15 s** while OMEN Gaming Hub is running, **10 s** for 2 minutes after blocking an override, **30 s** when idle.
  - Dual-stage wake reconcile (`t+0.5s` and `t+5s`) after sleep/resume.
- **Ultra-light footprint** — zero-allocation `GetSystemPowerStatus` battery polling, cached WMI scope/instance/schema metadata, lazy UI log updates, clean GDI/handle disposal, and automatic working-set trimming when hidden to the tray.
- **Battery-safe, never-expiring autostart** — registers a Task Scheduler v1.2 XML task with `DisallowStartIfOnBatteries=false`, `StopIfGoingOnBatteries=false`, `ExecutionTimeLimit=PT0S` (never stopped on battery or after 72 hours), and `RestartOnFailure`.
- **Safe firmware whitelist** — writes only `auto` (`0x0000`), `inhibit` (`0x0500`), and `hold` (`0x0300`). Force-discharge (`0x0200`) and shipping modes (`0x0600` / `0x0700`) are never sent.

---

## Quick Start

### Option A: Download Pre-Built `.exe`
Download [`HpBatteryLimiter.exe`](https://github.com/AdityaTummuri/hp-omen-battery_charge_limiter/releases/latest/download/HpBatteryLimiter.exe) directly from [GitHub Releases](https://github.com/AdityaTummuri/hp-omen-battery_charge_limiter/releases/latest) (SHA-256 available in `SHA256SUMS.txt`).

### Option B: Build from Source
1. **(Optional, read-only check)** Open **PowerShell as Administrator** in this folder and run:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\probe.ps1
   ```
   Confirm it prints `SUPPORTED!`.
2. **Build** — double-click `build.bat` (or pass `--nopause` from CLI). It embeds `app.ico`, compiles `HpBatteryLimiter.exe`, and runs the 8 built-in self-tests (`ALL 8 SELF-TESTS PASSED`).

### Running & Configuring
1. Double-click `HpBatteryLimiter.exe` and accept the UAC prompt (required for `root\wmi`).
2. Set **Max charge (Stop %)** (`50–95%`, default `80%`) and **Min charge (Resume %)** (`20%` to `Stop - 1%`, default `75%`), keep **OMEN Conflict Guard** checked, and click **Apply**.
3. Closing (`X`) or clicking **Hide to Tray** keeps the limiter running silently and trims memory. Relaunching the `.exe` simply brings the existing window to the front.
4. *(Optional)* Check **Start at Windows login (no UAC, battery-safe task)** to start silently in the tray on boot.
5. Use **Quit** (or tray → **Exit**) to stop cleanly and apply the off-state policy (`hold` or `auto`).

---

## Configuration (`%ProgramData%\HpBatteryLimiter\config.ini`)

| Key | Default | Description |
| --- | --- | --- |
| `enabled` | `true` | Enable or pause charge limiting |
| `stop_pct` | `80` | Max charge limit (`50–95%`) → writes `inhibit` (`0x0500`) |
| `start_pct` | `75` | Resume threshold (`20%` to `stop_pct - 1%`) → writes `auto` (`0x0000`) |
| `off_hold` | `true` | Attempt `hold` (`0x0300`) across sleep/shutdown when above `start_pct` |
| `bypass` | `false` | One-shot charge to 100% (auto-clears at `>= 99%`) |
| `omen_guard` | `true` | Tighten drift checks while OMEN Gaming Hub runs / after overrides |
| `hold_unsupported` | `false` | Auto-set if firmware rejects `hold` (click **Retry** after a BIOS update) |

Logs rotate automatically at 512 KB in `%ProgramData%\HpBatteryLimiter\limiter.log` (with previous archive in `limiter.log.old`).

---

## CLI Options

```bat
HpBatteryLimiter.exe --minimized
HpBatteryLimiter.exe --probe
HpBatteryLimiter.exe --status
HpBatteryLimiter.exe --set-mode auto|inhibit|hold
HpBatteryLimiter.exe --selftest
HpBatteryLimiter.exe --no-elevate
```

---

## OMEN Gaming Hub Conflicts

You **do not** have to uninstall OMEN Gaming Hub for the limiter to work. With **OMEN Conflict Guard** enabled:
- Running `OmenCommandCenterBackground` / `OmenCap` is detected automatically.
- Any transient WMI lock contention is retried transparently.
- Any overwrite of `0x2B` is restored on the next check (every `15 s`, tightening to `10 s` for 2 minutes after an override).
- Tip: if OMEN Gaming Hub's Battery Optimizer is enabled and you want zero firmware contention at all, turning that optimizer off keeps the blocked-override counter at `0`.

---

## Uninstall

1. Uncheck **Start at Windows login** (or run `schtasks /Delete /TN "HpBatteryLimiter" /F` as Admin).
2. Click **Quit** in the tray menu so charging returns to `auto` (or `hold`).
3. Delete `HpBatteryLimiter.exe` (or this folder) and `%ProgramData%\HpBatteryLimiter\`.
