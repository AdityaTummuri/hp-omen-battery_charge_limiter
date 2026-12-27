# HP Battery Limiter for Windows (`WMI 0x2B`)

A tiny, zero-dependency Windows system tray app that ports the **HP WMI `0x2B` hysteretic battery charge limiter** from `omen-space` (`battery_limit.rs` / `driver/hp-wmi.c`) to Windows.

- Compiles into a single ~40 KB `.exe` using Windows' **built-in** `.NET Framework 4.x` compiler (`csc.exe`) — no Visual Studio, Rust, or Python needed.
- Polls OS battery status every **5 s** and checks firmware drift every **30 s** (minimal CPU/RAM overhead while gaming).
- Strictly whitelists firmware writes to `auto` (`0x0000`), `inhibit` (`0x0500`), and `hold` (`0x0300`). Force-discharge (`0x0200`) and shipping modes (`0x0600` / `0x0700`) are never sent.

---

## Quick Start

1. **(Optional, read-only check)** Open **PowerShell as Administrator** in this folder and run:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\probe.ps1
   ```
   This makes zero writes and tells you whether your HP laptop exposes `root\wmi:hpqBIntM` command `0x2B`.

2. **Build** — double-click `build.bat`. It compiles `HpBatteryLimiter.exe` and runs the built-in `--selftest`.

3. **Run** — double-click `HpBatteryLimiter.exe` and accept the UAC prompt (required for `root\wmi`).
   - Closing the window (`X`) hides it to the system tray while keeping the limiter active.
   - Use **Quit** (or tray → **Exit**) to stop it cleanly and apply the off-state policy.
   - Check **Start automatically at Windows login** to register a high-privilege Scheduled Task (`HpBatteryLimiter`) so it launches silently in the tray with no UAC prompt.

---

## How It Works

Same hysteresis loop as `omen-space`:

- **Max charge (`Stop %`, 50–95%, default 80%)** → sends `inhibit` (`0x0500`) to stop charging while running on AC.
- **Min charge (`Resume %`, 20% to `Stop - 1%`, default 75%)** → sends `auto` (`0x0000`) to resume charging once it drops to or below the floor.
- **Between Min and Max** → keeps the current state (deadband), re-asserts `inhibit` immediately if Windows reports charging or if AC is replugged, and verifies the firmware flag every 30 s.
- **One-shot 100% Bypass** → lets the battery charge to 100% once, clears automatically at `>= 99%`, and re-enables limiting.
- **Hold when sleeping / shut down (`0x0300`)** → attempts `hold` on suspend/shutdown/exit when above `Resume %`. If your firmware rejects `hold` (like OMEN 15-ek0xxx / `878A` returning `0x35`), it falls back to `auto`, remembers `hold_unsupported=true`, and disables the checkbox automatically (click **Retry** after a BIOS update).

---

## CLI Options

```bat
HpBatteryLimiter.exe --minimized
HpBatteryLimiter.exe --probe
HpBatteryLimiter.exe --status
HpBatteryLimiter.exe --set-mode auto|inhibit|hold
HpBatteryLimiter.exe --selftest
```

Config and rolling log live in `%ProgramData%\HpBatteryLimiter\` (`config.ini` and `limiter.log`).

---

## Uninstall

1. Uncheck **Start automatically at Windows login** (or run `schtasks /Delete /TN "HpBatteryLimiter" /F` as Admin).
2. Click **Quit** in the tray menu so charging returns to `auto` (or `hold`).
3. Delete this folder and `%ProgramData%\HpBatteryLimiter\`.
