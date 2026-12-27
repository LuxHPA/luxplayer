#!/bin/sh

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Creates the service user luxplayer, in the group audio of the output devices, and makes systemd read the unit.
# The first installation enables and starts the service; an upgrade restarts it when it runs.
set -e

if ! getent passwd luxplayer >/dev/null; then
  useradd --system --user-group --groups audio --home-dir /nonexistent --no-create-home \
    --shell /usr/sbin/nologin --comment "LuxPlayer" luxplayer
fi
if [ -d /run/systemd/system ]; then
  systemctl daemon-reload
  # dpkg passes "configure" and the version it replaces, empty on the first installation; rpm passes 1 on the first
  # installation and 2 or more on an upgrade.
  case "$1:${2:-}" in
    configure: | 1:) systemctl enable --now luxplayer.service ;;
    configure:* | [0-9]*:) systemctl try-restart luxplayer.service ;;
  esac
fi
