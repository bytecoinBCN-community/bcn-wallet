#!/bin/sh
# Builds hlnative.dll: the curve arithmetic, CLSAG and Bulletproofs+ code of the hidden-amounts layer for the wallet.
# Needs Docker. The other sources are Bytecoin's own crypto-ops (src/crypto/bernstein of the bytecoin tree).
#   sh build-win.sh <bytecoin source tree>    -> out/hlnative.dll; its SHA-256 must be the one pinned in src/Hidden.cs
set -e
HERE=$(cd "$(dirname "$0")" && pwd); SRC=${1:?bytecoin source tree}; CTX=$(mktemp -d)
mkdir "$CTX/b" "$CTX/hl"; cp "$SRC"/src/crypto/bernstein/* "$CTX/b/"; cp "$HERE"/hlnative.c "$HERE"/*.inc "$CTX/hl/"
cat > "$CTX/Dockerfile" <<'EOF'
FROM ubuntu:24.04@sha256:fe81560990fae86dc4743202b2cb4d3df98d0bcf949173cecef15ce1127ef852 AS build
ARG SNAPSHOT=20261201T000000Z
ENV DEBIAN_FRONTEND=noninteractive TZ=UTC LC_ALL=C
ARG APTX="-o Acquire::https::Verify-Peer=false -o Acquire::https::Verify-Host=false"
RUN apt-get ${APTX} update --snapshot ${SNAPSHOT} \
    && apt-get ${APTX} install -y --no-install-recommends --snapshot ${SNAPSHOT} gcc-mingw-w64-x86-64-posix
COPY b /src/b
COPY hl /src/hl
WORKDIR /src/hl
RUN x86_64-w64-mingw32-gcc-posix -O2 -Wall -Wno-unused-function -I/src/b -DHL_OWN_SHA512 -DHL_RUNTIME_TABLE \
      -ffile-prefix-map=/src=. -shared -static -static-libgcc -s -Wl,--no-insert-timestamp \
      -Wl,--dynamicbase -Wl,--nxcompat -Wl,--high-entropy-va -o /hlnative.dll \
      hlnative.c /src/b/crypto-ops.c /src/b/crypto-ops-data_25_5.c /src/b/fe_25_5.c -lpthread
FROM scratch
COPY --from=build /hlnative.dll /
EOF
docker build -o "$HERE/out" "$CTX"; rm -rf "$CTX"; sha256sum "$HERE/out/hlnative.dll"