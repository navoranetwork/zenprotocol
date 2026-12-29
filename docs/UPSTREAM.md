# What this release changes in the original code

This repository starts from the original Zen Protocol code, release 1.0.13: commit
`aad00c9ac28087c4e405ae054016b43e030b8089` (tag v1.0.13, "Merge branch 'develop' into 'master'", 2024-10-29) of
https://gitlab.com/zenprotocol/zenprotocol, tree `57eb4661a3cbe3291ee99bf97a3a09046d032bd6`. Its history starts fresh (it is not a
continuation of the upstream history), so the way to review it is the diff between that commit and this repository.

Earlier versions of this file named `a0191cbc5c9f382f9c700cf8888c93ac722d3867`: the same commit as it appears in a re-imported
copy of the history (the same tree, author, time and message; only its parents' hashes differ). `git rev-parse aad00c9^{tree}`
prints the tree above, and the diff against either is the same (review, 2026-11).

## See the whole diff yourself

```
git clone https://github.com/navoranetwork/zen-node && cd zen-node
git fetch https://gitlab.com/zenprotocol/zenprotocol.git master
git diff --stat aad00c9ac28087c4e405ae054016b43e030b8089 HEAD
git diff aad00c9ac28087c4e405ae054016b43e030b8089 HEAD -- src/Consensus src/Blockchain
```

The two histories are not connected, but git compares any two trees.

## What changed, by area

**Consensus rules (`src/Consensus`): no rule changed.**
- `BlockConnection.fs`, `BlockValidation.fs`: log lines that say which check failed on a `commitments mismatch`. They only log.
- `Chain.fs`: the `local` chain (private development networks only) makes a block every 2 s instead of 60 s. Mainnet and
  testnet parameters are untouched.
- The logging library changed (Logary to `Infrastructure.Log`), and two unused `open` lines were removed.

**The CGP payout (`src/Blockchain/Handler.fs`).** While the next block is a payout block, only the canonical right payout is
accepted, the miner builds the payout block from its own payout, and every node relays one (docs/CGP-PAYOUT.md). Block
validation is unchanged.

**Contract DLLs (`src/Blockchain/ActiveContractSetRepository.fs`).** If a contract's DLL is missing at start, the node builds it
from the contract's stored code, after checking that the code hashes to the contract id, with the contract tool's new
`build-active` command (F* extraction with `--lax`, then the same compilation; `src/ContractTool`). The same happens when a reorg
brings back an expired contract (`BlockHandler.loadContract`). The snapshot loader deletes the DLLs
that come in a snapshot, so a node runs only contract code that it built itself. `src/Blockchain/main.fs` refuses to start when
the stored contract set does not match the commitments of the tip block.

**The port to .NET 10 (docs/NET10.md).**
- Projects are SDK-style on `net10.0`. The `*.fsproj` files are much shorter, and `src/Directory.Packages.props` pins every
  package to the version in 1.0.13's `paket.lock`.
- The F\* contract toolchain moved unchanged into `src/ContractTool`, a separate program that runs on Mono.
  `src/Infrastructure/ZFStar.fs` calls it.
- There are type annotations where .NET 10 added new overloads (`TryParse`, `Split`, `WriteAllText`), and the startup checks
  look for Mono and the contract tool.
- Generated test files (`test-contracts/*.fs`, `*.hints`) were removed from the repository. The tests make them again.

**Other node changes.**
- `src/Node/main.yaml` adds the community seed `navora.network` (and the snapshot loader reads its seed list, network.json, from there).
- Version expiry is removed, as in 1.0.13.
- The miner waits for the wallet account before it starts.
- The address index is built in batches, through a new blockchain service request (`GetMainBlocks`).

**Added (not in the original).**
- `Docker/` holds the .NET 10 image, a seed list check, and a snapshot loader that accepts only snapshots whose hashes are
  pinned in `Docker/snapshots.sha256`.
- `scripts/` has the installer, the reference check, and the shadow compare.
- `replay/reference/mainnet-1052892` holds block hashes and the CGP state from the official 1.0.13 node.

**Removed.** `.paket/paket.exe`, the original Mono `Docker/Dockerfile` (replaced by `Docker/Dockerfile.net10`), and
SpecFlow's `Setup.cs` (the feature tests wait for the move to Reqnroll).
