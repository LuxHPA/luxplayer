#!/usr/bin/env bash

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Builds the deb and rpm packages of LuxPlayer with nFPM from the two Linux archives of deploy/package.sh in
# <artifacts>, and writes them there: luxplayer-amd64.deb, luxplayer-arm64.deb, luxplayer-x86_64.rpm,
# luxplayer-aarch64.rpm. <sources> holds the clone of luxplayer; <work> holds the extracted archives.
#
# Usage: deploy/linux/packages.sh <sources> <work> <artifacts> <version>
set -euo pipefail

if [ $# -ne 4 ]; then
  echo "usage: $0 <sources> <work> <artifacts> <version>" >&2
  exit 2
fi

for tool in nfpm tar gzip; do
  command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 1; }
done

repo=$(cd "$1/luxplayer" && pwd)
mkdir -p "$2"
work=$(cd "$2" && pwd)
artifacts=$(cd "$3" && pwd)
export PACKAGE_VERSION=$4

# One archive per architecture; its name, the nFPM architecture, and the deb and rpm names of the architecture.
for arch in "linux-x64 amd64 amd64 x86_64" "linux-arm64 arm64 arm64 aarch64"; do
  read -r platform nfpm_arch deb_arch rpm_arch <<<"$arch"
  archive="$artifacts/luxplayer-$platform.tar.gz"
  [ -f "$archive" ] || { echo "missing $archive" >&2; exit 1; }

  export PACKAGE_ARCH=$nfpm_arch
  folder="$work/$platform"
  rm -rf "$folder"
  mkdir -p "$folder"
  tar -xzf "$archive" -C "$folder"
  ln -s "$repo/deploy/linux" "$folder/deploy"
  # The manual pages of a package are compressed, with no name or time in the header.
  gzip -9n < "$folder/luxplayer/doc/luxplayer.1" > "$folder/luxplayer.1.gz"
  # The changelog of the package names the release.
  cat > "$folder/changelog.yml" <<CHANGELOG
- semver: $PACKAGE_VERSION
  date: $(date -u +%Y-%m-%dT%H:%M:%SZ)
  packager: Lux High Precision Audio <info@simonefilippini.it>
  changes:
    - note: LuxPlayer $PACKAGE_VERSION, https://github.com/LuxHPA/luxplayer/releases/tag/$PACKAGE_VERSION
CHANGELOG

  (
    cd "$folder"
    nfpm package --config deploy/nfpm.yaml --packager deb --target "$artifacts/luxplayer-$deb_arch.deb"
    nfpm package --config deploy/nfpm.yaml --packager rpm --target "$artifacts/luxplayer-$rpm_arch.rpm"
  )
done
