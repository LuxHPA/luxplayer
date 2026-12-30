#!/usr/bin/env bash

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Builds the LuxPlayer archive of each runtime identifier given, in <release>, with packaging/archives.sh of luxdesign:
#   luxplayer-<platform>.tar.gz, or luxplayer-windows-<arch>.zip, with one folder luxplayer/ holding
#     luxplayer[.exe]   the player, published self-contained as one executable;
#     the output library next to it: libluxoutput.so, libluxoutput.dylib or luxoutput.dll;
#     on FreeBSD, the libunwind libraries of the build host next to it, which the player finds through its
#       RUNPATH $ORIGIN;
#     doc/              luxplayer.pdf, luxplayer.1 and doc/licenses/;
#     service/          the service files of the system; Windows has none.
#
# A platform builds on a host of that platform; deploy/output-library.sh says where the output library builds. Linux
# builds in the dotnet-rust stage of packaging/linux/Dockerfile of luxdesign, so the library asks for the glibc of
# bullseye.
#
# Usage: deploy/package.sh <sources> <work> <release> <version> <rid>...
#   sources  the folder with the clones of luxplayer, luxoutput, luxprotocol and luxdesign side by side
#   work     the folder of the builds
#   release  the folder of the release files
#   version  the release version, N.N.N
#   rid      linux-x64 linux-arm64 osx-arm64 osx-x64 win-x64 win-arm64 freebsd.15-x64
# Environment, on Windows:
#   ASIO_SDK_ROOT  the Steinberg ASIO SDK folder, the one holding common/asio.h
set -euo pipefail

if [ $# -lt 5 ]; then
  echo "usage: $0 <sources> <work> <release> <version> <rid>..." >&2
  exit 2
fi

exec bash "$1/luxdesign/packaging/archives.sh" luxplayer "$@"
