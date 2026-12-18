#!/bin/sh

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Stops and disables the service when the package goes away; an upgrade keeps it as it is.
set -e

# dpkg passes "remove", rpm passes 0 when no version of the package stays installed.
if [ "$1" = remove ] || [ "$1" = 0 ]; then
  if [ -d /run/systemd/system ]; then
    systemctl disable --now luxplayer.service >/dev/null 2>&1 || true
  fi
fi
