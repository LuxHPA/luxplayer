#!/bin/sh

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Creates the user and group the service runs LuxPlayer as. An existing user or group stays as it is.
set -eu

if ! pw groupshow luxplayer >/dev/null 2>&1; then
  pw groupadd luxplayer
fi
if ! pw usershow luxplayer >/dev/null 2>&1; then
  pw useradd luxplayer -g luxplayer -d /nonexistent -s /usr/sbin/nologin -c LuxPlayer
fi
