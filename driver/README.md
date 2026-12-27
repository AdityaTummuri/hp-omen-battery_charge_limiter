# `hp-wmi` Kernel Module (`battery_charge_mode` / WMI `0x2B`)

Linux kernel module providing `/sys/devices/platform/hp-wmi/battery_charge_mode` (HP WMI command type `0x2B`, `GBCC` / `SBCC`) on HP OMEN / Victus laptops that lack native `charge_control_end_threshold`.

> **License:** This directory (`hp-wmi.c` and binaries built from it) is licensed under **GPL-2.0-or-later** — see [`LICENSE`](LICENSE). It is sourced from [`omen-space`](https://github.com/yunusemreyl/OmenCtl), which extends the upstream Linux kernel `hp-wmi` driver and [`TUXOV/hp-wmi-fan-and-backlight-control`](https://github.com/TUXOV/hp-wmi-fan-and-backlight-control). The rest of this repository (`windows/`, `linux/`) remains MIT-licensed.

> **Already running `omen-space`?** You already have `hp-wmi` with `battery_charge_mode` loaded — do **not** install a second copy on top of `omen-space`'s `hp-omen-extra` DKMS package.

## Build Only

```bash
make
```

## Temporary Test Load (lost on reboot)

```bash
make
sudo rmmod hp-wmi
sudo modprobe led_class_multicolor
sudo insmod hp-wmi.ko
cat /sys/devices/platform/hp-wmi/battery_charge_mode
```

## Persistent Install (DKMS)

```bash
sudo make install-dkms
```

To remove:

```bash
sudo make uninstall-dkms
```
