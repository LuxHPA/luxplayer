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
# <sources> holds the clones of luxplayer, luxoutput and luxprotocol side by side. The output library is built by
# cargo for the host, or for Intel on an Apple Silicon Mac: Linux builds in the Debian bullseye container of
# deploy/linux/Dockerfile, so the library asks for the glibc of bullseye. Windows builds in the MSYS2 bash of a
# Visual Studio developer shell of its processor and adds ASIO.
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

for tool in dotnet cargo bsdtar; do
  command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 1; }
done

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

# The Rust target of the output library when it is not the processor of the host.
cargo_target=
if [ "$rid" = osx-x64 ]; then
  cargo_target=x86_64-apple-darwin
  # The cargo of the rustup toolchain, which holds the standard library of the target, before any other cargo.
  command -v rustup >/dev/null || { echo "missing: rustup" >&2; exit 1; }
  rustup target list --installed | grep -qx "$cargo_target" || { echo "missing rust target: $cargo_target" >&2; exit 1; }
  PATH="$(dirname "$(rustup which cargo)"):$PATH"
fi

asio=false
case "$rid" in
  win-x64)   msvc_arch=x64;   msvc_host=Hostx64;   linker_variable=CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER ;;
  win-arm64) msvc_arch=arm64; msvc_host=Hostarm64; linker_variable=CARGO_TARGET_AARCH64_PC_WINDOWS_MSVC_LINKER ;;
  *)         msvc_arch= ;;
esac
if [ -n "$msvc_arch" ]; then
  # The ASIO shim compiles with the compiler of the developer shell and links the static C++ runtime, as the Rust
  # code links the static C runtime.
  [ -f "${ASIO_SDK_ROOT:-}/common/asio.h" ] || { echo "ASIO_SDK_ROOT does not name the ASIO SDK" >&2; exit 1; }
  [ -n "${VCToolsInstallDir:-}" ] || { echo "run from a Visual Studio developer shell" >&2; exit 1; }
  export CXX=cl.exe AR=lib.exe
  # The linker of Visual Studio by its path: the link of MSYS2 comes first on the PATH of bash.
  export "$linker_variable=${VCToolsInstallDir}bin\\$msvc_host\\$msvc_arch\\link.exe"
  # The flags are separated by the unit separator: the path of Visual Studio holds spaces.
  export CARGO_ENCODED_RUSTFLAGS=$'-Ctarget-feature=+crt-static\x1f-L\x1fnative='"${VCToolsInstallDir}lib\\$msvc_arch"
  asio=true
fi

# The symbols go inside the assemblies, so the stack traces keep their line numbers and no symbol file sits next
# to the executable; the output library leaves its symbols out.
export CARGO_PROFILE_RELEASE_STRIP=symbols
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
dotnet publish "$repo/LuxHPA.Player.Cli/LuxHPA.Player.Cli.csproj" -nodeReuse:false -c Release -r "$rid" --self-contained \
  -p:Version="$version" -p:DebugType=embedded -p:LuxOutputAsio="$asio" -p:LuxOutputTarget="$cargo_target" \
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
if [ "$asio" = true ]; then
  mkdir -p "$root/doc/licenses/asio"
  cp "$ASIO_SDK_ROOT/LICENSE.txt" "$root/doc/licenses/asio/LICENSE.txt"
fi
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
