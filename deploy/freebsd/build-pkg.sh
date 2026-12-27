#!/usr/bin/env bash

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Builds the FreeBSD package of LuxPlayer, luxplayer-freebsd-x64.pkg, from luxplayer-freebsd-x64.tar.gz of
# deploy/package.sh in <release>, with packaging/freebsd/build-pkg.sh of luxdesign, and writes it there. Runs on
# FreeBSD 15.
#
# Usage: deploy/freebsd/build-pkg.sh <sources> <work> <release> <version>
#   sources  the folder with the clones of luxplayer and luxdesign
#   work     the folder of the package tree
#   release  the folder of the release files
#   version  the release version, N.N.N
set -euo pipefail

exec bash "$1/luxdesign/packaging/freebsd/build-pkg.sh" luxplayer "$@"
