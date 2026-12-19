#!/usr/bin/env bash

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Builds the FreeBSD package of LuxPlayer, luxplayer-freebsd-x64.pkg, with pkg create from luxplayer-freebsd-x64.tar.gz
# of deploy/package.sh in <release>, and writes it there. Runs on FreeBSD 15 with the dependencies of the package
# installed, whose versions go into the manifest.
#
# Usage: deploy/freebsd/build-pkg.sh <sources> <work> <release> <version>
#   sources  the folder with the clone of luxplayer
#   work     the folder of the package tree
#   release  the folder of the release files
#   version  the release version, N.N.N
set -euo pipefail

if [ $# -ne 4 ]; then
  echo "usage: $0 <sources> <work> <release> <version>" >&2
  exit 2
fi

for tool in pkg bsdtar gzip; do
  command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 1; }
done

deploy="$(cd "$1" && pwd)/luxplayer/deploy/freebsd"
mkdir -p "$2"
work=$(cd "$2" && pwd)
release=$(cd "$3" && pwd)
version=$4
archive="$release/luxplayer-freebsd-x64.tar.gz"
[ -f "$archive" ] || { echo "missing $archive" >&2; exit 1; }

# The package tree under the prefix /usr/local: the folder luxplayer/ of the archive, without its service/, its doc/
# in share/doc/luxplayer and share/man, the command luxplayer in bin/ and the rc.d script in etc/rc.d.
root="$work/root"
prefix="$root/usr/local"
rm -rf "$root" "$work/meta" "$work/out"
mkdir -p "$prefix/bin" "$prefix/etc/rc.d" "$prefix/share/doc" "$prefix/share/man/man1" "$work/meta" "$work/out"
bsdtar -xf "$archive" -C "$prefix"
rm -r "$prefix/luxplayer/service"
mv "$prefix/luxplayer/doc" "$prefix/share/doc/luxplayer"
# The manual pages of a package are compressed, with no name or time in the header.
gzip -9n < "$prefix/share/doc/luxplayer/luxplayer.1" > "$prefix/share/man/man1/luxplayer.1.gz"
rm "$prefix/share/doc/luxplayer/luxplayer.1"
ln -s ../luxplayer/luxplayer "$prefix/bin/luxplayer"
cp "$deploy/luxplayer" "$prefix/etc/rc.d/luxplayer"

# Every file and link with its path under the prefix; the player, the libraries next to it and the rc.d script carry
# their owner, group and mode.
(
  cd "$prefix"
  find . \( -type f -o -type l \) ! -path './luxplayer/*' ! -path ./etc/rc.d/luxplayer | sed 's:^\./::' | LC_ALL=C sort
  find ./luxplayer -type f | sed 's:^\./::' | LC_ALL=C sort | sed 's:^:@(root,wheel,0755) :'
  echo "@(root,wheel,0555) etc/rc.d/luxplayer"
) > "$work/plist"

# The dependencies with the origin and the version installed on this host.
deps=$(pkg query '  "%n": { origin: "%o", version: "%v" }' krb5 libinotify)
[ "$(echo "$deps" | wc -l)" -eq 2 ] || { echo "missing dependencies on this host: $deps" >&2; exit 1; }
VERSION=$version DEPS=$deps awk '{ gsub(/@VERSION@/, ENVIRON["VERSION"]) } /^@DEPS@$/ { print ENVIRON["DEPS"]; next } { print }' \
  "$deploy/manifest.ucl" > "$work/meta/+MANIFEST"
cp "$deploy/luxplayer.display" "$work/meta/+DISPLAY"
cp "$deploy/pre-install.sh" "$work/meta/+PRE_INSTALL"
cp "$deploy/pre-deinstall.sh" "$work/meta/+PRE_DEINSTALL"

pkg create -f tzst -m "$work/meta" -r "$root" -p "$work/plist" -o "$work/out"
mv "$work/out/luxplayer-$version.pkg" "$release/luxplayer-freebsd-x64.pkg"
