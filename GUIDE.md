# HP Battery Charge Limiter — Complete Guide (Windows & Linux)

A step-by-step guide to the **HP WMI `0x2B` (`GBCC` / `SBCC`)** hysteretic battery charge limiter for both **Windows** and **Linux**, matching the design in `omen-space` (`battery_limit.rs` / `driver/hp-wmi.c`) and `kralonur/hp-charge-limit-rs`.

---

## 1. How It Works (and Hardware Limits)

Many HP OMEN / Victus laptops do **not** expose percentage charge-limit registers (such as Linux's `charge_control_end_threshold` or a BIOS 80% slider). Instead, their Embedded Controller (EC) exposes a **binary charge-control switch** via **HP WMI command type `0x2B` (`GBCC` / `SBCC`)**:

- `auto` (`0x0000`) — allow normal charging
- `inhibit` (`0x0500`) — block charging while the OS is running
- `hold` (`0x0300`) — block charging across sleep/shutdown (not supported by every BIOS)

Userspace emulates **min (`start_pct`)** and **max (`stop_pct`)** thresholds by polling battery percentage every **5 seconds** and flipping that firmware switch on and off.

> If a laptop supports **neither** native percentage thresholds **nor** HP WMI `0x2B`, no userspace software can stop current flowing into the battery while plugged into AC. Always run the read-only probe first.

---

## 2. Shared Firmware Protocol (`HP WMI 0x2B` — `GBCC` / `SBCC`)

### Envelope

| Field | Value |
| --- | --- |
| Signature | `0x55434553` (little-endian ASCII `"SECU"` = `0x53, 0x45, 0x43, 0x55`) |
| Command | `0x01` = Read (`GBCC`), `0x02` = Write (`SBCC`) |
| CommandType | `0x2B` (`43` decimal — `HPWMI_BATTERY_CHARGE_MODE`) |
| Read sizes | `insize = 4`, `outsize = 4` (if return code `0x05`, retry with `insize = 0`) |
| Write sizes | `insize = 4`, `outsize = 0` |
| WMI GUID (Linux) | `5FB7F034-2C63-45E9-BE91-3D44E2C707E4` (fallback from `1F4C91EB-DC5C-460B-951D-C7CB9B4B8D5E`) |
| WMI Path (Windows) | Namespace `root\wmi`, class `hpqBIntM`, input class `hpqBDataIn` |

### Read Response (`out[0]`)

| Byte | Mode name | Meaning |
| --- | --- | --- |
| `0x00` | `auto` | Normal charging enabled |
| `0x01` | `charging` | Actively charging |
| `0x02` | `discharging` | Discharging |
| `0x03` | `hold` | Holding charge across shutdown |
| `0x04` | `inhibit` | Charging inhibited while running |
| `0x05` | `inhibit_variant` | Firmware variant of inhibited |
| `0x06` | `inhibit_ship` | Shipping-mode inhibit (do not write) |
| `0xFF` | `no_battery` | No battery present |
| other | `unknown` | Unrecognized firmware byte |

### Write Whitelist (4-byte Little-Endian)

| Mode | Hex (LE `u32`) | Bytes `[0, 1, 2, 3]` | Purpose |
| --- | --- | --- | --- |
| `auto` | `0x0000` | `00 00 00 00` | Allow charging |
| `inhibit` | `0x0500` | `00 05 00 00` | Stop charging while running (`SBIS`) |
| `hold` | `0x0300` | `00 03 00 00` | Keep charge blocked across sleep/shutdown (`SBTC`) |

**Never send** force-discharge (`0x0200`) or shipping modes (`0x0600` / `0x0700`). Reject any mode outside `auto` / `inhibit` / `hold`.

### Common Firmware Return Codes

| Code | Meaning | Action |
| --- | --- | --- |
| `0x00` | Success | OK |
| `0x02` | Wrong signature | Match `"SECU"` bytes / `0x55434553` to MOF field type |
| `0x03` | Unknown command | Firmware rejected command |
| `0x04` | Unknown command type | `0x2B` is **not** supported on this BIOS |
| `0x05` | Invalid parameters | On read, retry with `Size = 0`; check `hpqBData` length |
| `0x35` | Rejected by firmware | Seen for `hold` (`0x0300`) on boards like OMEN `878A` — fall back to `auto` |

---

## 3. Shared Hysteresis State Machine

### Bounds & Timing

- `stop_pct`: clamped to `50..=95` (`100` disables the limiter and writes `auto`).
- `start_pct`: clamped to `20..=max(20, stop_pct - 1)`.
- **Fast poll every 5 s:** reads OS battery `%`, AC online, and charging flag.
- **Drift check every 30 s (every 6th tick):** reads `0x2B` back to catch silent EC resets.

### State Transitions

```mermaid
stateDiagram-v2
    [*] --> Starting
    Disabled --> Charging : "enabled, AC, cap <= start_pct -> auto"
    Disabled --> Limiting : "enabled, AC, cap > start_pct -> inhibit"
    Starting --> Charging : "AC, cap <= start_pct -> auto"
    Starting --> Limiting : "AC, cap > start_pct -> inhibit"
    Charging --> Limiting : "cap >= stop_pct -> inhibit"
    Limiting --> Charging : "cap <= start_pct -> auto"
    Limiting --> Bypassed : "bypass=true -> auto"
    Charging --> Bypassed : "bypass=true -> auto"
    Bypassed --> Limiting : "full or cap >= 99% -> clear bypass, inhibit"
    Charging --> Disabled : "enabled=false -> auto"
    Limiting --> Disabled : "enabled=false -> auto"
    Bypassed --> Disabled : "enabled=false -> auto"
```

### Edge Cases (Both OSes)

1. **Unplugged (`!on_ac`):** skip WMI writes on battery power. Mark `was_on_ac = false` and `force_reconcile = true` so replugging AC immediately reconciles even inside the `(start_pct, stop_pct)` deadband.
2. **Deadband while `Limiting`:** re-assert `inhibit` if OS reports `charging` (caught every 5 s), 30 s read-back is neither `inhibit` nor `inhibit_variant`, or `force_reconcile` is set.
3. **Deadband while `Charging`:** re-assert `auto` if 30 s read-back is `inhibit`, `inhibit_variant`, or `hold`, or `force_reconcile` is set.
4. **Reconfiguring mid-charge:** clear `last_written_mode` and set `force_reconcile = true` without resetting `Charging` vs `Limiting`, so nudging `stop_pct` up does not abort an active charge cycle.
5. **One-shot 100% bypass:** hold `auto` until `is_full || capacity >= 99`, persist `bypass = false`, and immediately resume limiting.
6. **Write failure:** keep the previous state and retry next tick.
7. **Suspend / shutdown / exit:**
   - If disabled or bypassed → write `auto`.
   - If `off_hold && cap > start_pct && !hold_unsupported` → write `hold` (`0x0300`).
   - If `hold` fails **and** writing `auto` succeeds → persist `hold_unsupported = true` so future shutdowns skip `hold` silently. Do **not** mark it unsupported if every write fails.
8. **Resume from sleep:** wait ~500 ms for the EC to settle, set `force_reconcile = true`, and reconcile immediately with drift check enabled.

---

## 4. Windows Guide

See [`windows/`](windows/README.md) for the complete unbuilt implementation (`HpBatteryLimiter.cs`, `build.bat`, `probe.ps1`).

### Step 1: Read-Only Probe (Admin PowerShell)

```powershell
powershell -ExecutionPolicy Bypass -File .\windows\probe.ps1
```

Checks `Win32_ComputerSystem`, `Win32_BaseBoard`, `Win32_BIOS`, `root\wmi:hpqBIntM`, `hpqBDataIn` schema, and executes a read-only `0x2B` (`GBCC`) call with `Size = 4` (and `Size = 0` fallback on return code `5`).

### Step 2: Build (Zero External Dependencies)

Double-click `windows\build.bat`. It uses Windows' built-in `.NET Framework 4.x` compiler (`%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`) to produce `HpBatteryLimiter.exe` (~40 KB) and runs `--selftest`.

> `HpBatteryLimiter.cs` sticks strictly to **C# 5** syntax so `v4.0.30319\csc.exe` compiles it with no SDK or Visual Studio installed.

### Step 3: Windows Details

- **Battery reading:** `SystemInformation.PowerStatus` (`BatteryLifePercent`, `PowerLineStatus`, `BatteryChargeStatus`).
- **WMI call safety:** dynamic `hpqBIntM` discovery (`SELECT * FROM hpqBIntM`), `Sign` type check (`byte[]` `"SECU"` vs `uint32` `0x55434553`), `MAX` buffer sizing (4-byte → 128-byte padded fallback), full `Dispose()` cleanup to prevent `WmiPrvSE.exe` leaks, background-thread lock serialization.
- **Sleep / resume / shutdown hooks:** `SystemEvents.PowerModeChanged` (`Suspend`, `Resume`, `StatusChange`) and `SystemEvents.SessionEnding`.
- **Silent elevated autostart:** Scheduled Task (`schtasks /Create /TN "HpBatteryLimiter" /TR "\"<exe>\" --minimized" /SC ONLOGON /RL HIGHEST /F`) so there is no UAC prompt at login.
- **Config & log:** `%ProgramData%\HpBatteryLimiter\config.ini` and `limiter.log`.

### Step 4: Windows Uninstall / Recovery

1. Uncheck autostart (or run `schtasks /Delete /TN "HpBatteryLimiter" /F` as Admin).
2. Quit from the tray menu so charging returns to `auto` (or `hold`).
3. Delete `windows\` output and `%ProgramData%\HpBatteryLimiter\`.

---

## 5. Linux Guide

See [`linux/`](linux/README.md) for the standalone Python 3 daemon (`hp_battery_limiter.py`), systemd unit, sleep hook, read-only `probe.sh`, and example config.

### Step 1: Read-Only Probe

```bash
chmod +x linux/probe.sh
./linux/probe.sh
```

Checks:
1. Writable `/sys/class/power_supply/BAT*/charge_control_end_threshold` (native kernel support — no `0x2B` needed).
2. `/sys/devices/platform/hp-wmi/battery_charge_mode` (patched `hp-wmi` support).
3. If neither exists, proceed to Step 2.

### Step 2: Load Patched `hp-wmi` Driver (Only When Native Threshold Is Missing)

Use the bundled [`driver/`](driver/README.md) directory (licensed separately under **GPL-2.0-or-later**):

```bash
# Temporary test (reverted on reboot)
cd driver
make
sudo rmmod hp-wmi
sudo modprobe led_class_multicolor
sudo insmod hp-wmi.ko
cat /sys/devices/platform/hp-wmi/battery_charge_mode

# Persistent via DKMS (skip if omen-space already provides hp-wmi)
sudo make install-dkms
```

### Step 3: Manual Sysfs Test

```bash
cat /sys/devices/platform/hp-wmi/battery_charge_mode
echo inhibit | sudo tee /sys/devices/platform/hp-wmi/battery_charge_mode
echo auto    | sudo tee /sys/devices/platform/hp-wmi/battery_charge_mode
# Optional (may return Input/output error / 0x35 on boards like 878A):
echo hold    | sudo tee /sys/devices/platform/hp-wmi/battery_charge_mode
```

### Step 4: Run the Standalone Daemon

```bash
python3 linux/hp_battery_limiter.py selftest
sudo install -Dm755 linux/hp_battery_limiter.py /usr/local/bin/hp-battery-limiter
sudo install -Dm644 linux/config.example.ini /etc/hp-battery-limiter/config.ini
sudo install -Dm644 linux/hp-battery-limiter.service /etc/systemd/system/hp-battery-limiter.service
sudo install -Dm755 linux/sleep-hook.sh /usr/lib/systemd/system-sleep/hp-battery-limiter
sudo systemctl daemon-reload
sudo systemctl enable --now hp-battery-limiter.service
```

Signal handling:
- `SIGTERM` / `SIGINT` — applies off-state policy (`hold` or `auto`) and exits cleanly.
- `SIGHUP` — reloads `/etc/hp-battery-limiter/config.ini` without aborting an active charge cycle.
- `SIGUSR1` — pre-sleep hook (`sleep-hook.sh pre`), pauses loop and applies off-state policy.
- `SIGUSR2` — post-resume hook (`sleep-hook.sh post`), waits 500 ms for EC settle and reconciles.

### Step 5: Linux Uninstall / Recovery

```bash
sudo systemctl disable --now hp-battery-limiter.service
echo auto | sudo tee /sys/devices/platform/hp-wmi/battery_charge_mode
sudo rm -f /usr/local/bin/hp-battery-limiter \
           /etc/systemd/system/hp-battery-limiter.service \
           /usr/lib/systemd/system-sleep/hp-battery-limiter
sudo systemctl daemon-reload
```

---

## 6. Verification & Troubleshooting

- **Confirm charging actually stopped:** plug in AC above `stop_pct`, wait 5 s, and verify firmware reads `inhibit` (or `inhibit_variant`), OS status reads `Not charging`, and battery `%` stops climbing during heavy gaming.
- **`hold` returns `0x35` / `Input/output error`:** expected on some HP boards (verified on OMEN 15-ek0xxx / `878A`, BIOS F.20). Both the Windows and Linux apps fall back to `auto` and persist `hold_unsupported` so future shutdowns skip `hold`. Delete the marker (or click **Retry** on Windows) after a BIOS update.
- **Limit resets while gaming / after wake:** check if **OMEN Gaming Hub** (Windows) or another HP power tool is also writing `0x2B`. The 5 s `is_charging` guard and 30 s drift check automatically re-assert `inhibit`.
- **`Unknown command type` (`0x04`) / `ENOTSUP`:** that BIOS does not implement HP WMI `0x2B` (`GBCC`/`SBCC`); userspace cannot emulate charge limits without firmware support.
- **Battery calibration:** every few months, trigger a one-shot bypass to 100% so the fuel gauge stays accurate.
