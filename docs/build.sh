#!/usr/bin/env bash

# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Renders the man page docs/luxplayer.1 into docs/luxplayer.pdf with groff's pdfroff, the command
# sox_ng2 uses for its manuals. Needs groff and Ghostscript.
#
# Usage: docs/build.sh
set -euo pipefail

docs="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if ! command -v pdfroff > /dev/null; then
    echo "pdfroff not found: install groff and Ghostscript" >&2
    exit 1
fi

# -t runs tbl; A4 for the page layout (-dpaper) and for the PostScript driver (-P-pa4)
pdfroff -t -man --no-toc-relocation -dpaper=a4 -P-pa4 -Tps "$docs/luxplayer.1" > "$docs/luxplayer.pdf"
