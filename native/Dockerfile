# Toolchain for the Linux and Windows builds of libdvdnav (see build.sh).
# Debian bookworm: glibc 2.36, so the .so loads on bookworm, Ubuntu 22.04 and anything newer.
FROM debian:bookworm-slim
RUN apt-get update \
 && apt-get install --no-install-recommends --yes \
        ca-certificates curl xz-utils python3-pip ninja-build pkg-config \
        gcc libc6-dev gcc-aarch64-linux-gnu libc6-dev-arm64-cross gcc-mingw-w64-x86-64 binutils-mingw-w64-x86-64 \
 && pip3 install --break-system-packages 'meson==1.4.1' \
 && rm -rf /var/lib/apt/lists/*
