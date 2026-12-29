#!/bin/bash
# Install or update a ZP node in one command (Linux on a 64-bit Intel or AMD processor):
#
#   curl -fsSL https://navora.network/install-node.sh | bash          or, in the unpacked source:  bash scripts/install-node.sh
#
# What it does: checks the disk and the ports, installs Docker if it is missing (Linux), downloads this version's source and checks
# its sha256 (the published copy of this script; from the unpacked source it uses that source), builds the node image from it, and
# starts the node, which syncs from genesis and checks every block (SNAPSHOT=1: starts from a chain snapshot instead, faster, but
# its balances and contract states are trusted: Docker/README.md). Run it again to update; the settings and the chain are kept.
#
# Options (environment variables; on a first install they are written to .env):
#   SNAPSHOT=1        load a snapshot instead of syncing from genesis
#   WALLET_API=0      no address index, no access for a wallet page (default 1: the ZP Wallet can use this node)
#   MINER_THREADS=2   mine with 2 CPU threads (own hardware only: cloud providers forbid mining)
#   PUBLIC_NODE=1     serve other users' wallets (server; see Docker/README.md)
#   DIR=...           install folder (default ~/zp-node)
set -euo pipefail
VERSION="${VERSION:-}"; SHA256="${SHA256:-}"   # filled in the published copy by scripts/make-release.sh
URL="${URL:-https://navora.network/download/zen-node-$VERSION.tar.gz}"
die() { echo "$*" >&2; exit 1; }

main() {   # a function: the whole script is read before it runs, also from a pipe
  OS=$(uname); SUDO=""; [ "$(id -u)" -ne 0 ] && command -v sudo >/dev/null && SUDO="sudo"
  if [ -z "$SHA256" ]; then DIR="$(cd "$(dirname "${BASH_SOURCE[0]:-$0}")/.." && pwd)"; [ -f "$DIR/Docker/Dockerfile.net10" ] || die "Run this from the unpacked source: bash scripts/install-node.sh"
  else DIR="${DIR:-$HOME/zp-node}"; fi
  FIRST=0; [ -f "$DIR/.env" ] || FIRST=1

  echo "== Checks"
  # not tried on macOS, and the contract verifier (z3) in the image is an Intel/AMD program
  [ "$OS" = Linux ] || die "This installer is for Linux. Windows and macOS are not supported yet."
  case "$(uname -m)" in x86_64|amd64) ;; *) die "This needs a 64-bit Intel or AMD processor; this one is $(uname -m).";; esac
  # only into a folder that is empty or already this node's: an update replaces the files in it
  M="$DIR/.zen-node"
  if [ -n "$SHA256" ] && [ -n "$(ls -A "$DIR" 2>/dev/null)" ] && [ ! -f "$M" ] && [ ! -f "$DIR/Docker/Dockerfile.net10" ]; then
    die "$DIR is not empty and is not a ZP node's folder. Nothing was changed. Name an empty folder: DIR=..."
  fi
  if [ "$FIRST" = 1 ]; then
    NEED=25; [ "${SNAPSHOT:-0}" = 1 ] && NEED=30
    FREE=$(df -Pk "$HOME" | awk 'NR==2 {print int($4 / 1048576)}'); echo "free disk: $FREE GB (needs $NEED)"
    [ "$FREE" -ge "$NEED" ] || die "Not enough free disk."
    for p in 9655 11567; do if (exec 3<>"/dev/tcp/127.0.0.1/$p") 2>/dev/null; then die "Port $p is in use: is another ZP node running? Stop it first."; fi; done
  fi

  echo "== Docker"
  if ! command -v docker >/dev/null; then
    curl -fsSL https://get.docker.com | $SUDO sh
  fi
  D="docker"; docker info >/dev/null 2>&1 || D="$SUDO docker"
  $D info >/dev/null 2>&1 || die "Docker is not running. Start it (sudo systemctl start docker), then run this again."
  $D compose version >/dev/null 2>&1 || die "Docker Compose is missing: https://docs.docker.com/compose/install/"

  if [ -n "$SHA256" ]; then
    echo "== Download zen-node $VERSION"
    mkdir -p "$DIR"; [ -f "$M" ] || : > "$M"; T="$DIR/.download"; rm -rf "$T"; mkdir "$T"
    curl -fL --retry 3 -o "$T/src.tar.gz" "$URL"
    if command -v sha256sum >/dev/null; then GOT=$(sha256sum "$T/src.tar.gz"); else GOT=$(shasum -a 256 "$T/src.tar.gz"); fi
    [ "${GOT%% *}" = "$SHA256" ] || { rm -rf "$T"; die "The download does not match its sha256. Nothing was changed."; }
    tar -xzf "$T/src.tar.gz" -C "$T"
    # the new source in place of the old one: only the names that the release before put here (listed in .zen-node) are removed. The
    # settings (.env), the chain (zen-data or another folder) and anything else stay
    LIST="$M"; [ -s "$M" ] || { ls -A "$T/zen-node-$VERSION" > "$T/names"; LIST="$T/names"; }
    while IFS= read -r f; do
      case "$f" in ""|.|..|*/*|.env*|zen-data|.download|.zen-node) continue;; esac
      rm -rf -- "${DIR:?}/$f"
    done < "$LIST"
    (cd "$T/zen-node-$VERSION" && tar -cf - .) | tar -xf - -C "$DIR"; ls -A "$T/zen-node-$VERSION" > "$M"; rm -rf "$T"
  fi
  cd "$DIR"

  echo "== Settings"
  if [ "$FIRST" = 0 ]; then echo "keeping the existing .env"
  else
    CPUS=$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 1)
    { echo "MINER_THREADS=${MINER_THREADS:-0}"; echo "PUBLIC_NODE=${PUBLIC_NODE:-0}"; echo "WALLET_API=${WALLET_API:-1}"; [ "$CPUS" -ge 4 ] && echo "ZEN_CPUS=2.0"
      echo "EXTERNAL_IP=$(curl -fs -m 10 https://api.ipify.org || true)"; } > .env.new
  fi
  if command -v ufw >/dev/null && $SUDO ufw status | grep -q "Status: active"; then $SUDO ufw allow 9655/tcp comment 'zen-node p2p' >/dev/null; fi

  echo "== Building the node from its source (a few minutes the first time)"
  ENVF=.env; [ "$FIRST" = 1 ] && ENVF=.env.new
  $D compose --env-file "$ENVF" build
  if [ "$FIRST" = 1 ] && [ "${SNAPSHOT:-0}" = 1 ]; then
    echo "== Chain snapshot (about 5 GB; only one whose sha256 is listed in Docker/snapshots.sha256)"
    $D compose --env-file "$ENVF" run --rm --no-deps -T --entrypoint /load-snapshot.sh zen-node </dev/null ||
      die "The snapshot could not be loaded, so the node was not started. Run the same command again, or without SNAPSHOT=1 to check the whole chain instead (a few hours)."
  fi
  [ "$FIRST" = 1 ] && mv .env.new .env   # only now: an install that stopped halfway starts over as a first one

  echo "== Start"
  $D compose up -d
  for _ in $(seq 1 60); do curl -fs -m 5 http://127.0.0.1:11567/blockchain/info >/dev/null 2>&1 && break; sleep 5; done
  curl -s -m 10 http://127.0.0.1:11567/blockchain/info || echo "It is still starting. Its log: cd $DIR && $D compose logs -f --tail 50"
  cat <<MSG


Your ZP node runs from $DIR and starts again with Docker.
  Status:  curl -s http://127.0.0.1:11567/blockchain/info   (synced when "blocks" equals "headers" and "initialBlockDownload" is false)
  Log:     cd $DIR && $D compose logs -f --tail 50
  Stop:    cd $DIR && $D compose stop          Start: $D compose start
  Update:  run the install command again
MSG
}
main
