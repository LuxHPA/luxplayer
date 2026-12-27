#!/bin/sh

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Stops the running player on removal. An upgrade leaves it running: pkg ends every process its scripts start, so the
# player restarts with the new version at the next service restart. The luxplayer user stays.
set -eu

if [ "${PKG_UPGRADE:-}" != true ] && service luxplayer onestatus >/dev/null 2>&1; then
  service luxplayer onestop
fi
