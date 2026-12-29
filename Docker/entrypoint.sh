#!/bin/bash
# Starts zen-node on mainnet. MINER_THREADS>0 enables the CPU miner (needs a wallet - see Docker/README.md).
# EXTERNAL_IP lets other peers connect to this node.
# PUBLIC_NODE=1 public node for other users' wallets: no node wallet, address index, CORS (expose only through a reverse proxy).
# WALLET_API=1 serves a wallet program or page on this computer: address index + CORS, the node's own wallet off (unless it mines).
# SEEDS="host,ip:port" replaces the seed list. NETWORK_URL (off by default: opt-in, so no one server steers which peers a new
# node meets; review, 2026-11), e.g. https://navora.network/network.json, adds the seeds listed there at every
# start (best effort, 10 s). A seed is either a host name (the node uses port 9655) or an IPv4 address with an optional port.
set -ef
YAML=/zen/main.yaml; API_PORT=11567
seed_ok() { printf '%s\n' "$1" | grep -Eqx '[A-Za-z0-9][A-Za-z0-9.-]{0,252}|[0-9]{1,3}(\.[0-9]{1,3}){3}(:[0-9]{1,5})?'; }
add_seed() {   # written with awk, never into a sed script: a value from the network could otherwise run commands
  grep -qxF "  - $1" "$YAML" && return 0
  awk -v s="$1" '!done && /^seeds:/ {print; print "  - " s; done=1; next} {print}' "$YAML" > "$YAML.new" && mv "$YAML.new" "$YAML"
}
if [ -n "${SEEDS:-}" ]; then
  NETWORK_URL=off
  awk 'BEGIN{skip=0} /^seeds:/{print; skip=1; next} skip&&/^  - /{next} {skip=0; print}' "$YAML" > "$YAML.new" && mv "$YAML.new" "$YAML"
  for s in $(printf '%s' "$SEEDS" | tr ',' ' '); do
    if seed_ok "$s"; then add_seed "$s"; else echo "seed refused (not a host name or ip:port): $(printf '%s' "$s" | tr -c 'A-Za-z0-9.:-' '?')"; fi
  done
fi
NETWORK_URL="${NETWORK_URL:-off}"
if [ "$NETWORK_URL" != "off" ] && [ -n "$NETWORK_URL" ]; then
  NEW=$(curl -fsSL --proto '=https' -m 10 "$NETWORK_URL" 2>/dev/null | tr -d '\n' | sed -n 's/.*"seeds" *: *\[\([^]]*\)\].*/\1/p' | grep -o '"[^"]*"' | tr -d '"' || true)
  for s in $NEW; do
    if seed_ok "$s"; then add_seed "$s"; else echo "seed refused (not a host name or ip:port): $(printf '%s' "$s" | tr -c 'A-Za-z0-9.:-' '?')"; fi
  done
  [ -n "$NEW" ] && echo "seeds from network.json: $(echo $NEW)"
fi
ARGS=(--data-path /data)
# WALLET_API=1 lets any web page on this computer talk to the API (a wallet page needs it), so the node's own wallet is off then
# (--connectwallet also turns on the address index; --api after it puts the bind address back). Mining needs the node's wallet.
if [ "${WALLET_API:-0}" = "1" ] && [ "${PUBLIC_NODE:-0}" != "1" ] && [ "${MINER_THREADS:-0}" -eq 0 ]; then ARGS+=(--connectwallet); fi
ARGS+=(--api "*:$API_PORT")
[ "${MINER_THREADS:-0}" -gt 0 ] && ARGS+=(--miner "$MINER_THREADS")
[ -n "${EXTERNAL_IP:-}" ] && ARGS+=(--ip "$EXTERNAL_IP")
if [ "${PUBLIC_NODE:-0}" = "1" ]; then ARGS+=(--remote --origin any)
elif [ "${WALLET_API:-0}" = "1" ] && [ "${MINER_THREADS:-0}" -gt 0 ]; then
  echo "WARNING: WALLET_API=1 with mining: web pages on this computer can reach the node's own wallet (its password still guards sending)."
  ARGS+=(--addressdb --origin any)
fi
exec dotnet /zen/zen-node.dll "${ARGS[@]}" "$@"
