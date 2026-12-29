zen-node 1.1.2 (.NET 10)
========================

The Zen Protocol (ZP) node, release 1.0.13, ported from Mono to .NET 10, with one fix to how the
Common Goods Pool (CGP) payout gets into a block, and fixes for crashes and memory use ([CHANGELOG.md](CHANGELOG.md)). It follows the same consensus rules as 1.0.13, so it accepts and
rejects exactly the same blocks and transactions.

This repository holds the node only: the node, the command line client, the contract toolchain the node
needs to activate contracts, the tests, and the Docker files.

## What is different from 1.0.13

| | 1.0.13 | This release |
| --- | --- | --- |
| Runtime | Mono 6.12 (no longer maintained) | .NET 10 (LTS). Only the F\* contract tool still runs on Mono, as a separate process |
| CGP payout | Someone has to send the payout transaction by hand. If nobody does, every block at the payout height is rejected and the chain stops | The mining node creates the payout itself, and every upgraded node relays it to miners that still run 1.0.13 |
| A wrong payout transaction sent by anyone | Can push the right payout out of the mempool and stall the chain at the payout block | Refused before it enters the mempool, and dropped from block templates |
| Consensus rules | | Unchanged |

Details: [docs/NET10.md](docs/NET10.md) covers the port and its checks. [docs/CGP-PAYOUT.md](docs/CGP-PAYOUT.md) covers
the payout change and its tests. [CHANGELOG.md](CHANGELOG.md) lists the release notes. [docs/UPSTREAM.md](docs/UPSTREAM.md) shows how to
diff this release against the original 1.0.13 code, and what changed.

## Build and run

### With Docker (Linux, macOS, Windows)

```
docker build -f Docker/Dockerfile.net10 -t zen-node:net10 .
docker compose up -d
curl -s http://127.0.0.1:11567/blockchain/info
```

The node is synced when `blocks` equals `headers`. For settings, snapshots, the wallet and mining, see
[Docker/README.md](Docker/README.md).

### From source (Linux)

You need the .NET SDK 10, Mono 6.8 or newer (for the contract tool only), and lmdb (`liblmdb0` on Ubuntu).

```
dotnet build src/ContractTool/ContractTool.fsproj -c Release
dotnet build src/Node/Node.fsproj -c Release
dotnet build src/Cli/Cli.fsproj -c Release
cd src/Node/bin/Release && dotnet zen-node.dll
```

To use the client, go to the same folder and run `dotnet zen-cli.dll --help`.

## Check it yourself

`replay/reference/mainnet-1052892/` was made from the official 1.0.13 node. It holds the block hashes every
1,000 blocks up to 1,052,892, plus the CGP and supply state at that height. Sync this node past that height
(from genesis, if you want to check every block), then run:

```
API=127.0.0.1:11567 bash scripts/check-against-reference.sh
```

The result `RESULT: node matches the reference` means this build validated the whole chain the way 1.0.13 does.
Every block header commits to its parent, so a matching tip hash proves the whole history is the same.

## License

This software is available under the Zen Protocol Software License, which may be viewed at LICENSE.md.
