#!/bin/bash
# Makes the files of a release from a commit: out/zen-node-<version>.tar.gz (the complete source) and the two installers with its
# version and sha256 filled in, and SHA256SUMS. The same commit gives the same bytes. Usage: scripts/make-release.sh <version> [commit]
set -euo pipefail
V="${1:?version}"; C="${2:-HEAD}"; cd "$(dirname "$0")/.."; case "$V" in *[!0-9.]*) echo "version: digits and dots"; exit 1;; esac
rm -rf out; mkdir out
git archive --format=tar --prefix="zen-node-$V/" "$C" | gzip -n -9 > "out/zen-node-$V.tar.gz"
S=$(sha256sum "out/zen-node-$V.tar.gz" | cut -d' ' -f1)
git show "$C:scripts/install-node.sh" | sed "s|^VERSION=.*|VERSION=\"$V\"; SHA256=\"$S\"|" > out/install-node.sh
git show "$C:scripts/install-node.ps1" | sed "s|^  \$Version = .*|  \$Version = '$V'; \$Sha256 = '$S'|" > out/install-node.ps1
grep -q "^VERSION=\"$V\"; SHA256=\"$S\"$" out/install-node.sh && grep -q "^  \$Version = '$V'; \$Sha256 = '$S'$" out/install-node.ps1
bash -n out/install-node.sh; (cd out && sha256sum * > SHA256SUMS && cat SHA256SUMS)
