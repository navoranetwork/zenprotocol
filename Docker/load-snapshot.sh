#!/bin/bash
# Load a blockchain snapshot into /data so the node skips most of the initial sync. The wallet is never touched.
#
# Trust: a snapshot is accepted only when its sha256 is listed in Docker/snapshots.sha256, which is part of this
# repository and of the image (not taken from the server the snapshot comes from), or equals SNAPSHOT_SHA256, a hash you
# got yourself. The contract DLLs in a snapshot are deleted: the node builds them again from the contracts' code at start.
# A snapshot still means trusting whoever made it for the chain state; for no trust at all, skip it and sync from genesis.
#
# Where the snapshot comes from (first that works wins):
#   1. SNAPSHOT_URL  - a URL of a .zip, or a file path inside the container (e.g. /data/snapshots/<file>.zip)
#   2. every base address in network.json "snapshotSources". Each base publishes latest.json: {file, sha256, bytes, parts?}.
#      "parts" lists pieces of one big file (GitHub releases hold at most 2 GB per file); they are joined.
# Run with the node STOPPED, from the zenprotocol folder:
#   docker compose down
#   docker compose run --rm --no-deps --entrypoint /load-snapshot.sh zen-node
#   docker compose up -d
set -euo pipefail
set -f   # no file name expansion: words from a server never turn into local file names

NETWORK_URL="${NETWORK_URL:-https://navora.network/network.json}"
PINNED="${PINNED:-/snapshots.sha256}"
# used when network.json cannot be fetched
DEFAULT_SOURCES="https://navora.network/snapshots"
DATA=/data
TMP="$DATA/.snapshot-tmp"
CHAIN="${CHAIN:-main}"

mkdir -p "$TMP"
cd "$TMP"
# no progress bar when the output is not a terminal (it fills logs with one huge line)
Q=""; [ -t 1 ] || Q="-sS"

# Values from latest.json and network.json come from a server: none of them is ever used as a path or in a command. File and
# part names must be plain names (letters, digits, . _ -) and are only appended to the source's https address; the pieces
# are saved under fixed names (part.000, part.001 ...) in an empty folder. Only https sources are used.
sources() {
  local list
  list=$(curl -fsSL --proto '=https' -m 30 "$NETWORK_URL" 2>/dev/null | tr -d '\n' | sed -n 's/.*"snapshotSources" *: *\[\([^]]*\)\].*/\1/p' | grep -oE 'https://[A-Za-z0-9.-]+(:[0-9]+)?(/[A-Za-z0-9._~-]+)*' || true)
  [ -n "$list" ] && echo "$list" || tr ' ' '\n' <<<"$DEFAULT_SOURCES"
}
plain_name() { printf '%s\n' "$1" | grep -Eqx '[A-Za-z0-9][A-Za-z0-9._-]{0,200}'; }
is_sha256() { printf '%s\n' "$1" | grep -Eqx '[0-9a-f]{64}'; }
# pinned <sha256>: listed in Docker/snapshots.sha256, or the SNAPSHOT_SHA256 the user gave
pinned() { is_sha256 "$1" || return 1
           [ -n "${SNAPSHOT_SHA256:-}" ] && [ "$1" = "$SNAPSHOT_SHA256" ] && return 0
           [ -f "$PINNED" ] && grep -v '^#' "$PINNED" | awk '{print $1}' | grep -qxF -- "$1"; }
field() { sed -n "s/.*\"$1\" *: *\"\([^\"]*\)\".*/\1/p" "$2" | head -1; }
parts() { sed -n 's/.*"parts" *: *\[\([^]]*\)\].*/\1/p' "$1" | grep -o '"[^"]*"' | tr -d '"'; }

fetch_from() {   # <base>: leaves zen-node.zip verified, returns 1 otherwise
  local base="$1" f sha p i list
  echo "== Trying $base"
  rm -f latest.json
  curl -fsSL --proto '=https' -m 30 --max-filesize 65536 -o latest.json "$base/latest.json" || { echo "   no latest.json"; return 1; }
  f=$(field file latest.json); sha=$(field sha256 latest.json)
  plain_name "$f" && is_sha256 "$sha" || { echo "   latest.json incomplete or malformed"; return 1; }
  pinned "$sha" || { echo "   its sha256 $sha is not in Docker/snapshots.sha256 (and not SNAPSHOT_SHA256): skipped"; return 1; }
  list=$(parts latest.json)
  for p in $list; do plain_name "$p" || { echo "   a part name is not a plain file name: skipped"; return 1; }; done
  rm -rf pieces zen-node.zip && mkdir pieces
  if [ -n "$list" ]; then
    i=0
    for p in $list; do curl -fL $Q --proto '=https' -o "pieces/part.$(printf %03d $i)" "$base/$p" || return 1; i=$((i+1)); done
    : > zen-node.zip
    for p in $(seq -f %03g 0 $((i-1))); do cat "pieces/part.$p" >> zen-node.zip; done
  else
    curl -fL $Q --proto '=https' -o zen-node.zip "$base/$f" || return 1
  fi
  rm -rf pieces
  echo "$sha  zen-node.zip" | sha256sum -c --status || { echo "   checksum mismatch - discarded"; rm -f zen-node.zip; return 1; }
  echo "   checksum ok ($f)"
}

echo "== Getting the snapshot (resumable)"
got=0; byurl=0
if [ -n "${SNAPSHOT_URL:-}" ]; then
  rm -f zen-node.zip
  if [ -f "$SNAPSHOT_URL" ]; then ln -f "$SNAPSHOT_URL" zen-node.zip 2>/dev/null || cp "$SNAPSHOT_URL" zen-node.zip; got=1; byurl=1
  elif curl -fL $Q --proto '=https' -o zen-node.zip "$SNAPSHOT_URL"; then got=1; byurl=1; fi
fi
if [ "$got" = 0 ]; then
  for base in $(sources); do fetch_from "$base" && { got=1; break; }; done
fi
[ "$got" = 1 ] || { echo "No snapshot with a pinned sha256 reachable. Sync from genesis instead (start the node without a snapshot)."; exit 1; }
if [ "${byurl:-0}" = 1 ]; then
  sha=$(sha256sum zen-node.zip | awk '{print $1}')
  pinned "$sha" || { echo "SNAPSHOT_URL: sha256 $sha is not in Docker/snapshots.sha256; set SNAPSHOT_SHA256 to a hash you trust"; rm -f zen-node.zip; exit 1; }
  echo "checksum ok (SNAPSHOT_URL)"
fi

echo "== Checking archive"
unzip -tq zen-node.zip || { rm -f zen-node.zip; echo "Archive is corrupt - deleted it. Run this script again to download a fresh copy."; exit 1; }

echo "== Extracting"
rm -rf extract && mkdir extract
unzip -q zen-node.zip -d extract
# a snapshot holds folders and files only
[ -z "$(find extract -type l -o -type b -o -type c -o -type p -o -type s | head -1)" ] || { echo "The snapshot contains links or special files: refused"; exit 1; }

# the chain folder holds blockchaindb (with its contracts folder), addressdb ...; find it by its database folder
SRC=$(find extract -type d -path "*/$CHAIN/blockchaindb" | head -1)
[ -n "$SRC" ] || { echo "No $CHAIN/blockchaindb folder found in the snapshot:"; find extract -maxdepth 4 -type d; exit 1; }
SRC_CHAIN=$(dirname "$SRC")
# the contract DLLs in the snapshot are not loaded: the node builds every contract from its stored code at start
n=$(find "$SRC/contracts" -type f 2>/dev/null | wc -l)
rm -rf "$SRC/contracts" && mkdir -p "$SRC/contracts"
echo "contracts: the snapshot's $n contract files removed; the node builds the contracts from their code at start"
echo "snapshot chain folder: $SRC_CHAIN"
ls -la "$SRC_CHAIN"

set +f   # from here on only the verified, extracted snapshot is listed
echo "== Replacing chain data (wallet kept)"
mkdir -p "$DATA/$CHAIN"
for item in "$SRC_CHAIN"/*; do
  name=$(basename "$item")
  case "$name" in
    wallet*) echo "skipped $name (wallet)"; continue;;
  esac
  rm -rf "${DATA:?}/$CHAIN/$name"
  mv "$item" "$DATA/$CHAIN/$name"
  echo "loaded $name"
done

cd "$DATA" && rm -rf "$TMP"
echo "== Done. Start the node: docker compose up -d"
