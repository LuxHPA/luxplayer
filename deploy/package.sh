#!/usr/bin/env bash

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Builds the LuxPlayer archive of one platform, on a host of that platform, in <artifacts>:
#   luxplayer-<platform>.tar.gz, or luxplayer-windows-<arch>.zip, with one folder luxplayer/ holding
#     luxplayer[.exe]   the player, published self-contained as one executable;
#     the output library next to it: libluxoutput.so, libluxoutput.dylib or luxoutput.dll;
#     on FreeBSD, the libunwind libraries of the build host next to it, which the player finds through its
#       RUNPATH $ORIGIN;
#     doc/              luxplayer.pdf, luxplayer.1 and doc/licenses/;
#     service/          the service files of the system; Windows has none.
# <work> holds the build.
#
# <sources> holds the clones of luxplayer, luxoutput and luxprotocol side by side. deploy/output-library.sh says where the
# output library builds; Linux builds in the Debian bullseye container of deploy/linux/Dockerfile, so the library asks
# for the glibc of bullseye.
#
# Usage: deploy/package.sh <sources> <work> <artifacts> <version> <rid>
#   rid: linux-x64 linux-arm64 osx-arm64 osx-x64 win-x64 win-arm64 freebsd.15-x64
# Environment, on Windows:
#   ASIO_SDK_ROOT  the Steinberg ASIO SDK folder, the one holding common/asio.h
set -euo pipefail

if [ $# -ne 5 ]; then
  echo "usage: $0 <sources> <work> <artifacts> <version> <rid>" >&2
  exit 2
fi

command -v bsdtar >/dev/null || { echo "missing: bsdtar" >&2; exit 1; }

sources=$(cd "$1" && pwd)
for library in luxplayer/LuxPlayer.slnx luxoutput/LuxOutput.slnx luxprotocol/LuxProtocol.slnx; do
  [ -f "$sources/$library" ] || { echo "missing repository in $sources: $(dirname "$library")" >&2; exit 1; }
done
repo="$sources/luxplayer"
# The man page and the PDF that packaging/manual.sh of luxdesign renders from it.
for file in docs/luxplayer.1 docs/luxplayer.pdf; do
  [ -f "$repo/$file" ] || { echo "missing $file" >&2; exit 1; }
done
mkdir -p "$2" "$3"
work=$(cd "$2" && pwd)
artifacts=$(cd "$3" && pwd)
version=$4
rid=$5

case "$rid" in
  linux-x64)      platform=linux-x64;   archive=tar.gz; library=libluxoutput.so;    service=linux ;;
  linux-arm64)    platform=linux-arm64; archive=tar.gz; library=libluxoutput.so;    service=linux ;;
  osx-arm64)      platform=macos-arm64; archive=tar.gz; library=libluxoutput.dylib; service=macos ;;
  osx-x64)        platform=macos-x64;   archive=tar.gz; library=libluxoutput.dylib; service=macos ;;
  freebsd.15-x64) platform=freebsd-x64; archive=tar.gz; library=libluxoutput.so;    service=freebsd ;;
  win-x64)        platform=windows-x64;   archive=zip; library=luxoutput.dll;     service= ;;
  win-arm64)      platform=windows-arm64; archive=zip; library=luxoutput.dll;     service= ;;
  *) echo "unknown runtime identifier: $rid" >&2; exit 2 ;;
esac

# shellcheck source=output-library.sh
. "$repo/deploy/output-library.sh"
prepare_output "$rid"

# The symbols go inside the assemblies, so the stack traces keep their line numbers and no symbol file sits next
# to the executable.
stage="$work/stage"
root="$stage/luxplayer"
rm -rf "$stage" "$work/artifacts"
# The .NET host of the FreeBSD ports links libunwind.so.11 of devel/libunwind-devel, which the quarterly packages
# lack: the publish bundles the player into a copy of the single-file host with RUNPATH $ORIGIN, set by patchelf,
# and the two libraries of the build host go next to the player.
host=()
if [ "$rid" = freebsd.15-x64 ]; then
  command -v patchelf >/dev/null || { echo "missing: patchelf" >&2; exit 1; }
  templates=("$(dirname "$(readlink -f "$(command -v dotnet)")")/packs/Microsoft.NETCore.App.Host.$rid"/*/runtimes/$rid/native/singlefilehost)
  [ ${#templates[@]} -eq 1 ] && [ -f "${templates[0]}" ] || { echo "expected one single-file host: ${templates[*]}" >&2; exit 1; }
  mkdir -p "$work/host"
  cp "${templates[0]}" "$work/host/singlefilehost"
  patchelf --set-rpath '$ORIGIN' "$work/host/singlefilehost"
  host=(-p:SingleFileHostSourcePath="$work/host/singlefilehost")
fi
dotnet publish "$repo/LuxHPA.Player.Cli/LuxHPA.Player.Cli.csproj" -c Release -r "$rid" --self-contained \
  -p:Version="$version" -p:DebugType=embedded "${output_options[@]}" \
  ${host[@]+"${host[@]}"} \
  --artifacts-path "$work/artifacts" -o "$root"
[ -f "$root/$library" ] || { echo "missing $library in the publish" >&2; exit 1; }

# The .NET runtime inside the executable comes with its license and notices: those of its runtime pack in the NuGet
# folder or, with the SDK of the FreeBSD ports, which carries the runtime pack itself, those of the SDK.
runtime_version=$(sed -n 's/.*"version": *"\([^"]*\)".*/\1/p' \
  "$work/artifacts/bin/LuxHPA.Player.Cli/release_$rid/luxplayer.runtimeconfig.json")
packages=$(dotnet nuget locals global-packages --list | sed 's/^global-packages: //; s/[\\/]*$//')
notices="$packages/microsoft.netcore.app.runtime.$rid/$runtime_version"
[ -d "$notices" ] || notices=$(dirname "$(readlink -f "$(command -v dotnet)")")
mkdir -p "$root/doc/licenses/luxplayer" "$root/doc/licenses/dotnet"
cp "$repo/docs/luxplayer.1" "$repo/docs/luxplayer.pdf" "$root/doc/"
cp "$repo/LICENSE" "$root/doc/licenses/luxplayer/LICENSE"
cp "$notices/LICENSE.TXT" "$notices/THIRD-PARTY-NOTICES.TXT" "$root/doc/licenses/dotnet/"
add_output_licenses "$rid" "$root/doc/licenses"
if [ "$rid" = freebsd.15-x64 ]; then
  cp -L /usr/local/lib/libunwind.so.11 /usr/local/lib/libunwind-x86_64.so.11 "$root/"
  mkdir -p "$root/doc/licenses/libunwind"
  cp "/usr/local/share/licenses/libunwind-devel-$(pkg query %v libunwind-devel)/MIT" \
    "$root/doc/licenses/libunwind/LICENSE"
fi

case "$service" in
  linux)   mkdir -p "$root/service"
           cp "$repo/deploy/linux/luxplayer.service" "$repo/deploy/linux/luxplayer.env.example" "$root/service/" ;;
  macos)   mkdir -p "$root/service"
           cp "$repo/deploy/macos/io.github.luxhpa.luxplayer.plist" "$root/service/" ;;
  freebsd) mkdir -p "$root/service"
           cp "$repo/deploy/freebsd/luxplayer" "$root/service/"
           chmod 0755 "$root/service/luxplayer" ;;
esac

out="$artifacts/luxplayer-$platform.$archive"
rm -f "$out"
if [ "$archive" = zip ]; then
  (cd "$stage" && bsdtar --format zip -cf "$out" luxplayer)
else
  (cd "$stage" && bsdtar --uid 0 --gid 0 --uname root --gname root -czf "$out" luxplayer)
fi
echo "built $out"
