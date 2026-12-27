# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# What the publish of a program that plays through luxoutput needs to build its native library, sourced in bash by
# deploy/package.sh and by the packaging of LuxController. Cargo builds the library for the host, or for Intel on an
# Apple Silicon Mac. Windows builds in the MSYS2 bash of a Visual Studio developer shell of its processor and adds ASIO.
# Environment, on Windows:
#   ASIO_SDK_ROOT  the Steinberg ASIO SDK folder, the one holding common/asio.h

# Sets the environment of cargo for a platform, and $output_options, the options of dotnet publish.
# prepare_output <rid>
prepare_output() {
  local tool asio=false target='' msvc_arch='' msvc_host linker_variable
  for tool in cargo dotnet; do
    command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 1; }
  done
  # The library leaves its symbols out.
  export CARGO_PROFILE_RELEASE_STRIP=symbols
  case "$1" in
    osx-x64)
      target=x86_64-apple-darwin
      # The cargo of the rustup toolchain, which holds the standard library of the target, before any other cargo.
      command -v rustup >/dev/null || { echo "missing: rustup" >&2; exit 1; }
      rustup target list --installed | grep -qx "$target" || { echo "missing rust target: $target" >&2; exit 1; }
      PATH="$(dirname "$(rustup which cargo)"):$PATH"
      ;;
    win-x64)   msvc_arch=x64;   msvc_host=Hostx64;   linker_variable=CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER ;;
    win-arm64) msvc_arch=arm64; msvc_host=Hostarm64; linker_variable=CARGO_TARGET_AARCH64_PC_WINDOWS_MSVC_LINKER ;;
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
  output_options=(-nodeReuse:false -p:LuxOutputAsio="$asio" -p:LuxOutputTarget="$target")
}

# Puts the licenses of what the native library of a platform carries in a folder: on Windows the one of the ASIO SDK.
# add_output_licenses <rid> <folder>
add_output_licenses() {
  if [[ "$1" = win-* ]]; then
    mkdir -p "$2/asio"
    cp "$ASIO_SDK_ROOT/LICENSE.txt" "$2/asio/LICENSE.txt"
  fi
}
