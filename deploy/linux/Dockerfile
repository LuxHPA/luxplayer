# SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
# SPDX-License-Identifier: GPL-3.0-or-later

# Build image of the Linux archives, for linux/amd64 and linux/arm64: Debian bullseye, so the output library asks
# for the glibc of bullseye, with Rust from rustup and the .NET SDK of the Microsoft image. deploy/package.sh runs
# inside it, with the sources mounted.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet

FROM debian:bullseye
ARG RUST_TOOLCHAIN=1.100.0
ENV DEBIAN_FRONTEND=noninteractive
# Bullseye and its security updates are served by the Debian archive.
RUN printf '%s\n' 'deb http://archive.debian.org/debian bullseye main' \
    'deb http://archive.debian.org/debian-security bullseye-security main' > /etc/apt/sources.list
RUN apt-get update && apt-get install -y --no-install-recommends \
    build-essential pkg-config curl ca-certificates libasound2-dev libarchive-tools \
    libgssapi-krb5-2 libicu67 libssl1.1 zlib1g \
    && rm -rf /var/lib/apt/lists/*
ENV RUSTUP_HOME=/opt/rustup CARGO_HOME=/opt/cargo DOTNET_ROOT=/usr/share/dotnet \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 PATH=/opt/cargo/bin:/usr/share/dotnet:$PATH
RUN curl -fsSL https://sh.rustup.rs | sh -s -- -y -q --no-modify-path --profile minimal \
    --default-toolchain "$RUST_TOOLCHAIN"
COPY --from=dotnet /usr/share/dotnet /usr/share/dotnet
WORKDIR /work
