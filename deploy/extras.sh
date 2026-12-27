# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# What LuxPlayer adds to its program, sourced by the packaging scripts of luxdesign: the native output library, the
# licenses of what the executable carries and the service files of the system.

# Prepares the build of the output library.
# add_options <rid>
add_options() {
  # shellcheck source=output-library.sh
  . "$repo/deploy/output-library.sh"
  prepare_output "$1"
}

# Checks the output library next to the player, and puts the licenses into doc/licenses and the service files into
# service/; Windows has none.
# add_extras <work> <rid> <publish>
add_extras() {
  local work=$1 rid=$2 publish=$3 licenses=$3/doc/licenses library runtime_version packages notices
  case "$rid" in
    osx-*) library=libluxoutput.dylib ;;
    win-*) library=luxoutput.dll ;;
    *)     library=libluxoutput.so ;;
  esac
  [ -f "$publish/$library" ] || fail "missing $library in the publish"

  # The .NET runtime inside the executable comes with its license and notices: those of its runtime pack in the NuGet
  # folder or, with the SDK of the FreeBSD ports, which carries the runtime pack itself, those of the SDK.
  runtime_version=$(sed -n 's/.*"version": *"\([^"]*\)".*/\1/p' \
    "$work/artifacts/bin/LuxHPA.Player.Cli/release_$rid/luxplayer.runtimeconfig.json")
  packages=$(dotnet nuget locals global-packages --list | sed 's/^global-packages: //; s/[\\/]*$//')
  notices="$packages/microsoft.netcore.app.runtime.$rid/$runtime_version"
  if [ -d "$notices" ]; then
    dotnet_license=$notices/LICENSE.TXT
    dotnet_notices=$notices/THIRD-PARTY-NOTICES.TXT
  fi
  mkdir -p "$licenses/dotnet"
  cp "$dotnet_license" "$licenses/dotnet/LICENSE.TXT"
  cp "$dotnet_notices" "$licenses/dotnet/THIRD-PARTY-NOTICES.TXT"
  add_output_licenses "$rid" "$licenses"

  case "$rid" in
    linux-*)
      mkdir -p "$publish/service"
      cp "$repo/deploy/linux/templates/service" "$publish/service/luxplayer.service"
      cp "$repo/deploy/linux/luxplayer.env.example" "$publish/service/"
      ;;
    osx-*)
      mkdir -p "$publish/service"
      cp "$repo/deploy/macos/io.github.luxhpa.luxplayer.plist" "$publish/service/"
      ;;
    freebsd.*)
      mkdir -p "$publish/service"
      cp "$repo/deploy/freebsd/templates/service" "$publish/service/luxplayer"
      chmod 0755 "$publish/service/luxplayer"
      ;;
  esac
}
