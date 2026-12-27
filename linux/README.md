# HP Battery Limiter — Linux

Zero-dependency Python 3 daemon (`hp_battery_limiter.py`) implementing:
1. Native `/sys/class/power_supply/BAT*/charge_control_end_threshold` when available.
2. HP WMI `0x2B` (`/sys/devices/platform/hp-wmi/battery_charge_mode`) with the 5 s / 30 s hysteretic `auto` ↔ `inhibit` ↔ `hold` loop.

## 1. Check Hardware Support (Read-Only)

```bash
chmod +x probe.sh
./probe.sh
```

If `/sys/devices/platform/hp-wmi/battery_charge_mode` is missing **and** you have no `charge_control_end_threshold`, build and install the bundled `hp-wmi` driver (`driver/`, GPL-2.0-or-later):

```bash
cd ../driver
make
sudo make install-dkms
```

(If you already have `omen-space` installed, skip this — it already loads `hp-wmi` with `battery_charge_mode`.)

## 2. Test Logic Without Touching Hardware

```bash
python3 hp_battery_limiter.py selftest
```

## 3. Install as a systemd Service

```bash
sudo install -Dm755 hp_battery_limiter.py /usr/local/bin/hp-battery-limiter
sudo install -Dm644 config.example.ini /etc/hp-battery-limiter/config.ini
sudo install -Dm644 hp-battery-limiter.service /etc/systemd/system/hp-battery-limiter.service
sudo install -Dm755 sleep-hook.sh /usr/lib/systemd/system-sleep/hp-battery-limiter
sudo systemctl daemon-reload
sudo systemctl enable --now hp-battery-limiter.service
```

Edit `/etc/hp-battery-limiter/config.ini` and reload without interrupting an active charge cycle:

```bash
sudo systemctl reload hp-battery-limiter.service
```

## 4. Check Logs / Manual Commands

```bash
journalctl -u hp-battery-limiter.service -f
sudo hp-battery-limiter probe
sudo hp-battery-limiter status
sudo hp-battery-limiter set-mode auto     # allowed: auto, inhibit, hold
```

## 5. Uninstall

```bash
sudo systemctl disable --now hp-battery-limiter.service
echo auto | sudo tee /sys/devices/platform/hp-wmi/battery_charge_mode
sudo rm -f /usr/local/bin/hp-battery-limiter \
           /etc/systemd/system/hp-battery-limiter.service \
           /usr/lib/systemd/system-sleep/hp-battery-limiter
sudo systemctl daemon-reload
```
