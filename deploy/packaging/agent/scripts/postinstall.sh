#!/bin/sh
# Runs after the hostlight-agent package is installed or upgraded (deb and rpm).
set -e
if ! getent group hostlight >/dev/null; then
    groupadd --system hostlight
fi
if ! getent passwd hostlight >/dev/null; then
    useradd --system --gid hostlight --home-dir /var/lib/hostlight --no-create-home \
        --shell /usr/sbin/nologin --comment "Hostlight agent" hostlight
fi
mkdir -p /var/lib/hostlight
chown hostlight:hostlight /var/lib/hostlight
chmod 0700 /var/lib/hostlight
chown root:hostlight /etc/hostlight /etc/hostlight/agent.yaml
chmod 0750 /etc/hostlight
chmod 0640 /etc/hostlight/agent.yaml
if [ -d /run/systemd/system ]; then
    systemctl daemon-reload >/dev/null 2>&1 || true
    # Upgrades restart a running agent; a fresh install waits until it is configured
    # (scripts/install-agent.sh enables and starts it).
    if systemctl is-active --quiet hostlight-agent; then
        systemctl restart hostlight-agent || true
    fi
fi
exit 0
