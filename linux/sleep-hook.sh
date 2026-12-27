#!/bin/sh
# Install to: /usr/lib/systemd/system-sleep/hp-battery-limiter (chmod 755)
# Notifies the daemon before suspend (SIGUSR1) and after resume (SIGUSR2).

SERVICE="hp-battery-limiter.service"

case "$1" in
    pre)
        systemctl kill --signal=SIGUSR1 "$SERVICE" 2>/dev/null || true
        sleep 0.2
        ;;
    post)
        systemctl kill --signal=SIGUSR2 "$SERVICE" 2>/dev/null || true
        ;;
esac
