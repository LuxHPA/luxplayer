# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# What the publish of a program that plays through luxoutput needs to build its native library, sourced by the
# deploy/extras.sh of LuxPlayer and of LuxController inside the packaging scripts of luxdesign, whose need and fail it
# uses. Cargo builds the library for the host, or for Intel on an Apple Silicon Mac. Windows builds in the MSYS2 bash of
# a Visual Studio developer shell of its processor and adds ASIO.
# Environment, on Windows:
#   ASIO_SDK_ROOT  the Steinberg ASIO SDK folder, the one holding common/asio.h

# Sets the environment of cargo for a platform, and adds to $options those of dotnet publish.
# prepare_output <rid>
prepare_output() {
  local asio=false target='' msvc_arch='' msvc_host linker_variable
  need cargo
  # The library leaves its symbols out.
  export CARGO_PROFILE_RELEASE_STRIP=symbols
  case "$1" in
    osx-x64)
      target=x86_64-apple-darwin
      # The cargo of the rustup toolchain, which holds the standard library of the target, before any other cargo.
      need rustup
      rustup target list --installed | grep -qx "$target" || fail "missing rust target: $target"
      PATH="$(dirname "$(rustup which cargo)"):$PATH"
      ;;
    win-x64)   msvc_arch=x64;   msvc_host=Hostx64;   linker_variable=CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER ;;
    win-arm64) msvc_arch=arm64; msvc_host=Hostarm64; linker_variable=CARGO_TARGET_AARCH64_PC_WINDOWS_MSVC_LINKER ;;
  esac
  if [ -n "$msvc_arch" ]; then
    # The ASIO shim compiles with the compiler of the developer shell and links the static C++ runtime, as the Rust
    # code links the static C runtime.
    [ -f "${ASIO_SDK_ROOT:-}/common/asio.h" ] || fail "ASIO_SDK_ROOT does not name the ASIO SDK"
    [ -n "${VCToolsInstallDir:-}" ] || fail "run from a Visual Studio developer shell"
    export CXX=cl.exe AR=lib.exe
    # The linker of Visual Studio by its path: the link of MSYS2 comes first on the PATH of bash.
    export "$linker_variable=${VCToolsInstallDir}bin\\$msvc_host\\$msvc_arch\\link.exe"
    # The flags are separated by the unit separator: the path of Visual Studio holds spaces.
    export CARGO_ENCODED_RUSTFLAGS=$'-Ctarget-feature=+crt-static\x1f-L\x1fnative='"${VCToolsInstallDir}lib\\$msvc_arch"
    asio=true
  fi
  options+=(-nodeReuse:false -p:LuxOutputAsio="$asio" -p:LuxOutputTarget="$target")
}

# Puts the licenses of what the native library of a platform carries in a folder: on Windows the one of the ASIO SDK.
# add_output_licenses <rid> <folder>
add_output_licenses() {
  if [[ "$1" = win-* ]]; then
    mkdir -p "$2/asio"
    cp "$ASIO_SDK_ROOT/LICENSE.txt" "$2/asio/LICENSE.txt"
  fi
}
