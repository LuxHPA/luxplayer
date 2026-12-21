#!/bin/sh

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Creates the user and group the service runs LuxPlayer as, and /var/db/luxplayer, where the player keeps its ID.
# An existing user, group or folder stays as it is; the folder stays when the package goes away, and so does the ID.
set -eu

if ! pw groupshow luxplayer >/dev/null 2>&1; then
  pw groupadd luxplayer
fi
if ! pw usershow luxplayer >/dev/null 2>&1; then
  pw useradd luxplayer -g luxplayer -d /nonexistent -s /usr/sbin/nologin -c LuxPlayer
fi
if [ ! -d /var/db/luxplayer ]; then
  install -d -o luxplayer -g luxplayer -m 0700 /var/db/luxplayer
fi
