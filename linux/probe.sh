#!/bin/sh
# Read-only check: detects native charge_control_end_threshold or hp-wmi 0x2B.

echo "=== HP Battery Limiter Probe (Linux, Read-Only) ==="
echo "Board   : $(cat /sys/class/dmi/id/board_name 2>/dev/null || echo unknown)"
echo "Product : $(cat /sys/class/dmi/id/product_name 2>/dev/null || echo unknown)"
echo "BIOS    : $(cat /sys/class/dmi/id/bios_version 2>/dev/null || echo unknown)"
echo "Kernel  : $(uname -r)"
echo ""

echo "--- Native charge_control_* nodes ---"
found_native=0
for f in /sys/class/power_supply/BAT*/charge_control_*; do
    [ -e "$f" ] || continue
    found_native=1
    printf "  %s = %s\n" "$f" "$(cat "$f" 2>/dev/null || echo unreadable)"
done
[ "$found_native" -eq 0 ] && echo "  (none)"

echo ""
echo "--- HP WMI 0x2B node ---"
mode_node="/sys/devices/platform/hp-wmi/battery_charge_mode"
if [ -e "$mode_node" ]; then
    echo "  $mode_node = $(cat "$mode_node" 2>/dev/null || echo unreadable)"
else
    echo "  (missing — install patched hp-wmi driver if your laptop supports 0x2B)"
fi

echo ""
echo "--- Battery status ---"
for b in /sys/class/power_supply/BAT*; do
    [ -d "$b" ] || continue
    echo "  $b: status=$(cat "$b/status" 2>/dev/null) cap=$(cat "$b/capacity" 2>/dev/null)%"
done
