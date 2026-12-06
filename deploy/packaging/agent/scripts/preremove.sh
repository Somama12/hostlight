#!/bin/sh
# Runs before the package is removed. On deb upgrades $1 is "upgrade", on rpm
# upgrades $1 is 1: keep the agent running then.
set -e
case "$1" in
    upgrade|1) exit 0 ;;
esac
if [ -d /run/systemd/system ]; then
    systemctl disable --now hostlight-agent >/dev/null 2>&1 || true
fi
exit 0
