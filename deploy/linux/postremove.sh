#!/bin/sh
# Makes systemd forget the removed unit. The user luxplayer stays.
set -e

if [ -d /run/systemd/system ]; then
  systemctl daemon-reload
fi
