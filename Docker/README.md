# Running a ZP node with Docker

Tested on Ubuntu 24.04, on Intel and AMD processors. Windows and macOS are not supported yet. The image is built from this source: the node runs on .NET 10,
and the F\* contract tool runs on Mono inside the same image.

## 1. Build, sync, start

One command installs the node, or updates it. It downloads the source of a release and checks its sha256, builds the image from it and
starts the node, which syncs the whole chain from genesis and so checks every block itself. It installs Docker if it is
missing.

```bash
curl -fsSL https://navora.network/install-node.sh | bash     # Linux
```

From the unpacked source: `bash scripts/install-node.sh`. An installer for Windows, `scripts/install-node.ps1`, is in the source but has not been
tried on a real Windows computer yet. The installer sets `WALLET_API=1`, so the ZP Wallet on the same computer can use the node (its address index takes about 5 GB).

Or step by step:

```bash
docker compose build
docker compose up -d
```

A full sync from genesis takes a few hours on .NET 10 (about 1.8 hours for the whole chain on a hosted runner, 2026-10;
longer on a small server). When it is done, `scripts/check-against-reference.sh` compares it with the reference made by the
official 1.0.13 node.

### Faster, with a snapshot (opt-in, trusted)

`SNAPSHOT=1` before the install command (`curl ... | SNAPSHOT=1 bash`), or before `up` in the steps above:
`docker compose run --rm --no-deps --entrypoint /load-snapshot.sh zen-node`. The snapshot is about 5 GB of chain data,
with no wallets, and it lets the node skip almost all of the initial sync. Run the loader from one terminal only, because
two parallel downloads corrupt the file.

What a snapshot asks you to trust (review, 2026-11):
- **The chain state in it: balances (the UTXO set) and contract states are trusted as made.** The node does not check
  them against the chain: ZP's block headers do not commit to the UTXO set, so a snapshot cannot be proved from the headers.
  What the node checks is only that the active contracts match the tip block's commitments. A node started from a snapshot
  checks every block after it, but not the blocks before it.
- The file itself: it is accepted only when its sha256 is listed in `Docker/snapshots.sha256`, a file in this repository (and
  in the image), or when it equals `SNAPSHOT_SHA256`, a hash you got yourself. A hash published by the server that serves
  the file is not enough.
- The contract DLLs in a snapshot are never loaded. The node builds every contract again from its code at the next start,
  after checking that the code hashes to the contract's id. Expect the first start to take a few minutes longer.

For no trust at all, use the default above: sync from genesis.

**Windows, step by step:** first run `Set-Content .env "ZEN_DATA=zen-data"` so the data lives in a Docker volume. A Windows folder
is about 4 times slower for the database.

Check sync:
```bash
curl -s http://127.0.0.1:11567/blockchain/info
```
The node is synced when `blocks` equals `headers` and `initialBlockDownload` is `false`.

## 2. A wallet for mining rewards

The miner pays rewards to the node's own wallet. Use a **new** wallet here, not the one holding your ZP.

```bash
docker compose exec zen-node dotnet zen-cli.dll wallet-create
docker compose exec zen-node dotnet zen-cli.dll mnemonicphrase
docker compose exec zen-node dotnet zen-cli.dll address
```
`mnemonicphrase` prints the 24 words. Write them down offline, and clear the screen before you share any screenshot.

## 3. Mining (own hardware only)

```bash
MINER_THREADS=2 ZEN_CPUS=2.0 docker compose up -d
```
You can also put `MINER_THREADS=2` and `ZEN_CPUS=2.0` in `.env`. Most cloud providers forbid mining. Rewards unlock after 100 blocks.

## Settings (`.env`)

| Variable | Default | Meaning |
| --- | --- | --- |
| `MINER_THREADS` | `0` | CPU mining threads, 0 = off |
| `ZEN_CPUS` | `1.0` | CPU cap for the container |
| `ZEN_MEM` | `2g` | Memory cap |
| `ZEN_DATA` | `./zen-data` | Data location; `zen-data` = Docker volume |
| `EXTERNAL_IP` | – | Public IP to advertise to peers |
| `WALLET_API` | `0` | `1` = serve a wallet program or page on this computer (address index and CORS). The node's own wallet is off then, unless the node mines |
| `PUBLIC_NODE` | `0` | `1` = public node for other wallets: no node wallet; expose it only through a reverse proxy |
| `NETWORK_URL` | `off` | A seed list to add at every start, e.g. `https://navora.network/network.json` (opt-in: by default the node uses the image's seeds only) |
| `SEEDS` | – | a comma-separated list of host names (port 9655) or IPv4 addresses with an optional port; replaces the seed list |
| `ZEN_CGP_PAYOUT` | on | `off` = do not create or relay the CGP payout (behaves like 1.0.13) |
| `ZEN_CGP_KEEP_ACTIVE` | off | `on` = this node's wallet activates the CGP contract before a payout that needs it, and pays for it (docs/CGP-PAYOUT.md) |

## Desktop Zen Wallet on this node

Add `WALLET_API=1` to `.env` and run `docker compose up -d`, then wait for `AddressDB synced` in the log. An address with hundreds of thousands of
transactions, such as a mining address, takes up to a minute to answer in this version, and the API answers nothing else meanwhile. In the wallet, open
⚙ → Node Connectivity and choose **Mainnet | Local Node | http://localhost:11567**. The wallet keeps its own keys; the node only serves chain data.

## Snapshots

`Docker/create-snapshot.sh` exports a wallet-free snapshot. Stop the node first.

## Notes
- The API (port 11567) is bound to localhost only. Never expose it: it controls the wallet.
- Port 9655 is P2P. Opening it lets other nodes connect to you.
