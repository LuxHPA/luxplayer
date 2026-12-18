#!/bin/sh

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Creates the service user luxplayer, in the group audio of the output devices, and makes systemd read the unit.
# The unit stays disabled.
set -e

if ! getent passwd luxplayer >/dev/null; then
  useradd --system --user-group --groups audio --home-dir /nonexistent --no-create-home \
    --shell /usr/sbin/nologin --comment "LuxPlayer" luxplayer
fi
if [ -d /run/systemd/system ]; then
  systemctl daemon-reload
fi
