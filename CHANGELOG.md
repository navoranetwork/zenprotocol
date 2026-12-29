# Changelog

All notable changes to this project will be documented in this file. See [standard-version](https://github.com/conventional-changelog/standard-version) for commit guidelines.

## zen-node 1.1.2 (.NET 10), 2026-12-27

1.1.1 (a review copy of 2026-11-01, not published: 1.1.0 with the review fixes, the last items of this list) with the fixes below. The consensus rules are unchanged: it accepts and rejects the same blocks and transactions.

* Crash fixes: bytes from a peer or an API client can no longer end the node. A list's count is not allocated before its
  items are read; lengths, amounts and subtypes out of range, and non-canonical transactions, are refused instead of thrown;
  deeply nested JSON and contract data are refused in transactions and API bodies; the address book is limited.
* Address index (`WALLET_API=1`, `PUBLIC_NODE=1`): building it on a long chain no longer runs out of memory. Blocks are asked for by number
  from checkpoints instead of reading every header for each batch, and each batch is freed once it is saved.
* A full sync from genesis no longer runs out of memory: while the node syncs, the address index takes the blocks from its database in
  batches (it took each from a queue without a limit, and fell behind); the block processing no longer queues its own events, each part
  of the node receives only the events it uses, and database cursors are closed after each read.
* While the address index is being built, its requests are answered at once with 503. Before, one such request held up the whole API until the
  build was done.
* From an independent review of the code (2026-12-26). None of it changes which blocks and transactions are accepted:
  * a transaction whose contract witnesses cover more inputs or outputs than it has, and any other that makes its validation throw,
    is refused; a peer's message that cannot be handled is logged. Before, these ended the node;
  * peer addresses have a largest length and one form; address times and the pruning of the address book use the current time;
  * replies that a peer has not read are limited (64 MB for one, 256 MB for all), and a request is answered with each transaction once;
  * the API reads a body of at most 32 MB within 30 s, each request by itself; a broken one is answered with an error, not the end of
    the node. `/blockchain/blocks` gives at most 1,000 blocks and `/blockchain/headers` 100,000 headers at once. The resyncs are refused
    while web pages may use the API, and other sites' pages are refused when they may not;
  * the address index starts again after a stop in the middle of a chain reorganization, and is rebuilt in batches;
  * the CGP contract's automatic activation counts as done once the contract is seen active, not when its transaction was sent;
  * the installer only uses an empty folder or its own, and an update removes only the files the release before put there;
  * the log is limited to 100 MB (Docker), without a second copy in the container.
* An API request that fails is answered with 500 and logged. Before, it could stop the node.
* The address index and the wallet no longer stop the node when a block event does not fit their tip (seen right after a start
  while syncing): a block already held is skipped, anything else syncs to the node's tip.
* Wallet: a node stopped in the middle of a chain reorganization starts again.
* Transactions waiting for an unknown input are limited to 10,000 and 100 MB (`ZP_ORPHAN_MAX`, `ZP_ORPHAN_MAX_MB`), the oldest
  dropped first, and a new transaction checks only those that spend it. A long chain of them no longer uses the stack for
  each link (a stack overflow ends the node).
* An installer for Linux that needs no git: it downloads the release's source, checks its sha256 and builds it
  (`scripts/install-node.sh`, made ready by `scripts/make-release.sh`). One for Windows is in the source, not yet tried on a real one.
* Docker: with `WALLET_API=1` the node's own wallet is off (unless the node mines), because any web page on the computer can then reach the API.
* Shutdown: sockets are closed in the order the network library expects.
* The contract tool: a call has a timeout (ZEN_CONTRACT_TOOL_TIMEOUT, default 600 s), and only a contract the compiler or F*
  refuses (the tool's exit 10) counts as an invalid contract. A failure of the tool itself (a crash, a timeout, Mono or the
  tool missing) is tried once more; then, for a call consensus depends on (compile, build-active, total-queries), the node
  stops with an error instead of rejecting the contract, or the block that carries it.
* The CGP contract activated for a payout that needs it: off by default, ZEN_CGP_KEEP_ACTIVE=on with the wallet's password in
  ZEN_CGP_WALLET_PASSWORD. From 95 blocks before the payout block (ZEN_CGP_LEAD_BLOCKS), when that payout has a winner, the wallet
  activates the contract with its code (ZEN_CGP_CODE_FILE, checked against the contract's id) if it is not active, or extends it
  if it would expire first, until a few blocks after the payout block; it tries again at the next block if it failed (docs/CGP-PAYOUT.md).
* Seeds: NETWORK_URL is opt-in (off by default), so no one server steers which peers a new node meets; the image's seed
  list (navora.network and the original seed1-7.zp.io) is the default.
* Snapshots are opt-in (SNAPSHOT=1): the default install syncs from genesis and checks every block. Docker/README.md says
  what a snapshot is trusted for: its balances and contract states.
* zen-cli wallet-create shows the recovery words only when the node answers that the account was imported.
* The feature tests (Gherkin, Consensus.Features.Tests) run again, on Reqnroll (SpecFlow's successor); scripts/run-tests.sh
  runs every test project and prints one line each.
* docs/UPSTREAM.md names the official v1.0.13 commit aad00c9 (the same tree as a0191cbc, named before).

Known limit: contract data nested very deep inside a specially made block, and the size of one network message, are not limited here;
that needs a change of the network's rules.
An address with hundreds of thousands of transactions (a mining address) answers slowly: its balance is added up from every coin it
ever received, about 50 s for the largest one on a small server, and the API answers nothing else meanwhile (one request at a time). The next version keeps
a balance per address.

## zen-node 1.1.0 (.NET 10), not released on its own

Same consensus rules as 1.0.13: it accepts and rejects the same blocks and transactions.

* The node runs on .NET 10 instead of Mono 6.12. The F\* contract tool runs unchanged on Mono, as a separate process, with
  the same compiler and libraries as 1.0.13, so contracts behave the same (docs/NET10.md).
* CGP payout: while the next block is a payout block, the node accepts only the canonical right payout (one CGP execution
  with the winner's outputs, nothing else in the transaction) and drops any other CGP transaction. The miner builds the payout
  block from its own payout, made from the CGP contract's confirmed coins, and every node relays one to its peers. A miner on
  this release can no longer be kept from building the payout block; a 1.0.13 miner still can, by a wrong payout sent straight
  to it. `ZEN_CGP_PAYOUT=off` turns all of it off (docs/CGP-PAYOUT.md).
* Docker: the image is built from this source (Docker/Dockerfile.net10). Each seed read from network.json must be a host name or an IPv4 address with an optional
  port before it is used, so a seed list can no longer inject commands. Seeds are read from https://navora.network/network.json
  (`NETWORK_URL=off` turns that off).
* Snapshots: Docker/load-snapshot.sh accepts only a snapshot whose sha256 is listed in Docker/snapshots.sha256 (in this
  repository and the image) or given as SNAPSHOT_SHA256, never one vouched for only by the server that serves it. It does not
  load the snapshot's contract DLLs: the node builds every contract with a missing DLL from its stored code (at start, and
  when a reorg brings back an expired contract), after checking that the code hashes to the contract id. It uses the contract
  tool's new `build-active` command, which extracts with F* `--lax` and compiles as at activation: the contract was verified when
  it was activated. On the mainnet snapshot of block 1,052,940 the three active contracts built this way have the same IL as the
  DLLs the 1.0.13 node built (only the compiler's generated names differ), and it refuses a database whose contract set does not match the tip block's
  commitments. Part and file names from the server are never used as paths. The old fallback to an unverified 2023 snapshot is
  gone.
* Mainnet only: the testnet of the revived network is not part of this release (the testnet parameters are those of 1.0.13).
* replay/reference/mainnet-1052892: block hashes and CGP state from the official 1.0.13 node, with
  scripts/check-against-reference.sh to check any build against them.
* Logary was replaced by a small built-in logger, and the unused Base58Check was removed.

### [1.0.12](https://gitlab.com/zenprotocol/zenprotocol/compare/v1.0.11...v1.0.12) (2023-10-27)


### Features

* update version expiry ([8c5fcaa](https://gitlab.com/zenprotocol/zenprotocol/commit/8c5fcaab3e3d472e32df638cdba22b081710755d))

### [1.0.11](https://gitlab.com/zenprotocol/zenprotocol/compare/v1.0.10...v1.0.11) (2023-04-27)


### Features

* add address discovery api via addressDB ([d0cbf79](https://gitlab.com/zenprotocol/zenprotocol/commit/d0cbf7942c0ecbf4a6b0d892ad95fb5c92f73bb6))
* update version expiry ([6f1b72b](https://gitlab.com/zenprotocol/zenprotocol/commit/6f1b72b590a1f3957bc1f15c6bdf85a4af4ee3f3))

### [1.0.10](https://gitlab.com/zenprotocol/zenprotocol/compare/v1.0.9...v1.0.10) (2022-10-27)


### Features

* update version expiry ([89e9c3d](https://gitlab.com/zenprotocol/zenprotocol/commit/89e9c3d6a9f92752764bb93d90416c9510beafe7))

### [1.0.9](https://gitlab.com/zenprotocol/zenprotocol/compare/v1.0.8...v1.0.9) (2022-06-28)


### Features

* update version expiry ([459ddb7](https://gitlab.com/zenprotocol/zenprotocol/commit/459ddb72898eefc7965d1dbcea2d59ed1a824ba1))

### [1.0.8](https://gitlab.com/zenprotocol/zenprotocol/compare/v1.0.7...v1.0.8) (2022-01-11)


### Features

* mono must be at least 6.12.0 ([2f8b08e](https://gitlab.com/zenprotocol/zenprotocol/commit/2f8b08e20400086d1f8847c09c3f85a6155c4225))
* update version expiry ([b56a04b](https://gitlab.com/zenprotocol/zenprotocol/commit/b56a04bfe367e8f93566fe1035a0804a4b635a52))
* use async in HTTP module ([2639633](https://gitlab.com/zenprotocol/zenprotocol/commit/263963360d096d3026294a32304376ba3468a718))

### Bug Fixes

* ContentType must be provided in POST ([992c167](https://gitlab.com/zenprotocol/zenprotocol/commit/992c167d9c88718a7c6252fdd482b894a8dadfbb))
* update mono image in gitlab ci ([d30e991](https://gitlab.com/zenprotocol/zenprotocol/commit/d30e9915a88332736ff51d84ce4b0b2f7c03e8fe))

## [1.0.7](https://gitlab.com/zenprotocol/zenprotocol/compare/v1.0.6...v1.0.7) (2021-06-28)


### Features

* update version expiry ([c1c080a](https://gitlab.com/zenprotocol/zenprotocol/commit/c1c080a6eb9520c5b17858a0933d7242cfb1f7af))

### Bug Fixes

* wrong subtraction when filtering ([9485a22](https://gitlab.com/zenprotocol/zenprotocol/commit/9485a225564be5b4c19f49f4071c4b08adc463e3))


## [1.0.6](https://gitlab.com/zenprotocol/zenprotocol/compare/v1.0.5...v1.0.6) (2021-03-17)


### Features

* add timestamp to address history ([cf3e023](https://gitlab.com/zenprotocol/zenprotocol/commit/cf3e023a60b68402b84b72cfdc6b983f2ba2e7d4))

## [1.0.5](https://gitlab.com/zenprotocol/zenprotocol/compare/v1.0.3...v1.0.5) (2021-02-11)


### Features

* add api testing module ([52384cd](https://gitlab.com/zenprotocol/zenprotocol/commit/52384cd9a0b7ad0c3d2355c90b939dd7d672ff1b))
* add blockchain/winner api ([3d4c428](https://gitlab.com/zenprotocol/zenprotocol/commit/3d4c428545f4b16cfc0790a31dc7b643dcf2f60b))
* add context blockNumber to contract mints and add mempool ([ad6a389](https://gitlab.com/zenprotocol/zenprotocol/commit/ad6a3892072e9a099f7186e369e1f52180cf0f34))
* add contract info api ([f2cc85d](https://gitlab.com/zenprotocol/zenprotocol/commit/f2cc85d4ffc600760fdd878a8d699822d6a9a819))
* add cors ([47f3949](https://gitlab.com/zenprotocol/zenprotocol/commit/47f39499776abceac9b7613edb7c6e069818ddd4))
* add origin flag for cors support ([c9638d5](https://gitlab.com/zenprotocol/zenprotocol/commit/c9638d5fcf93050107deeea845178677351d110e))
* add sender to contract assets ([9eae3c9](https://gitlab.com/zenprotocol/zenprotocol/commit/9eae3c9bb8157d8b2568566a3dac26b5eda86213))
* added block number in balance and output addressdb ([80f5a19](https://gitlab.com/zenprotocol/zenprotocol/commit/80f5a196355f1b50ea880c237d41531b56c7d35c))
* bind runtime FSharp Core 4.4.3 ([54c501a](https://gitlab.com/zenprotocol/zenprotocol/commit/54c501aad086e7ac438bae6ad80b98ae33a56d76))
* bump FSBech32 to 0.1.15 ([b9a6f0d](https://gitlab.com/zenprotocol/zenprotocol/commit/b9a6f0d93004e0570d44ea5f9aac38ee16c04de2))
* connect to a desktop wallet with -—connectwallet ([2311f85](https://gitlab.com/zenprotocol/zenprotocol/commit/2311f858b7e80d89a9fd3613200e6c18549519b0))
* keeps the wallet and addressdb always active ([2fbb9cd](https://gitlab.com/zenprotocol/zenprotocol/commit/2fbb9cdc6f4eeaae294530d82bb5e6afaff18175))
* return txHash and blocks in contracts activation ([3510483](https://gitlab.com/zenprotocol/zenprotocol/commit/3510483926fd6f4a314f65146f4e1f0aedd25136))
* update version expiry ([8c37db9](https://gitlab.com/zenprotocol/zenprotocol/commit/8c37db93c8b19298e4f44331f8f1c63ce860df8f))
* update zulib 0.3.42 ([c76b469](https://gitlab.com/zenprotocol/zenprotocol/commit/c76b4698fbd5f53ecdc59ca00f7353ca4363b906))
* use string instead of int for amounts ([9ea1be9](https://gitlab.com/zenprotocol/zenprotocol/commit/9ea1be9679e030654cb114c34dd3a659da92b698))
* fromString in Hash returns Option ([d934135](https://gitlab.com/zenprotocol/zenprotocol/commit/d934135e433fedc83b4622b86a56b4e4ce618a06))

### Bug Fixes

* api get cgp history ([01e7543](https://gitlab.com/zenprotocol/zenprotocol/commit/01e7543803a91bc34a0d9e6236b67ef6ed52c4f1))


## [1.0.4](https://gitlab.com/zenprotocol/zenprotocol/compare/v1.0.3...v1.0.4) (2020-10-11)


### Features

* add data path in logger ([306bfa5](https://gitlab.com/zenprotocol/zenprotocol/commit/306bfa54878c7b609232e5510360c0f59b482ee2))
* add expire block in contract encoder ([69b048a](https://gitlab.com/zenprotocol/zenprotocol/commit/69b048aedafa27db2be6c0a0303471e7eab28ff4))
* add get blocks endpoint ([5758c85](https://gitlab.com/zenprotocol/zenprotocol/commit/5758c8569863b219e7fcf7a676bbabafffaeb523))
* add rlimit in activation api ([522d5fe](https://gitlab.com/zenprotocol/zenprotocol/commit/522d5fee3fd36a4767d645dde612db08545e8301))
* add wallet utxo api ([734cdee](https://gitlab.com/zenprotocol/zenprotocol/commit/734cdeef6c274ddd8ba204aa34be98bc59301e3c))
* add witness information ([8193d60](https://gitlab.com/zenprotocol/zenprotocol/commit/8193d60563c5b82a33b1cad4d8ed4835c2ec03ea))
* bump db version in addressdb ([d8059e5](https://gitlab.com/zenprotocol/zenprotocol/commit/d8059e506e05c69ea698ab641da44ad425c129d4))
* bump db version in walletdb ([d7d2bc7](https://gitlab.com/zenprotocol/zenprotocol/commit/d7d2bc792a3d7c48bbec64e35af5eebcfef424ac))
* fast sync actor + refactor ([b9a7bd7](https://gitlab.com/zenprotocol/zenprotocol/commit/b9a7bd71d5f8d7c6517c34e6a919a8e4c8dfe6b0))
* get contract assets information ([a8c3847](https://gitlab.com/zenprotocol/zenprotocol/commit/a8c3847f8b72ffbd6a18e8915881a0295d7e5d3c))
* getHeaders api improved ([9041543](https://gitlab.com/zenprotocol/zenprotocol/commit/90415435d74e2c3a44f5b12cac3ba97190a293ca))
* improve Dockerfile ([8f71e3c](https://gitlab.com/zenprotocol/zenprotocol/commit/8f71e3c0964fd42cb89c8a16d4d29157cb2ca163))
* wallet can sync faster ([fc19ed9](https://gitlab.com/zenprotocol/zenprotocol/commit/fc19ed905e5e22d0f9a30652bdce65efe529200d))


### Bug Fixes

* improve candidates api ([2dd40a6](https://gitlab.com/zenprotocol/zenprotocol/commit/2dd40a65ff7d46a2ef65797d1a8273a7456e7133))
* made the syncronization faster ([845466b](https://gitlab.com/zenprotocol/zenprotocol/commit/845466b5b25a6b9fd1f8deddac67721c321bc6c3))
* MMR implementation ([fc103f3](https://gitlab.com/zenprotocol/zenprotocol/commit/fc103f33dd9af58098765ae057029aef4580eefe))
* removed unnecessary chainparams ([48523bb](https://gitlab.com/zenprotocol/zenprotocol/commit/48523bbe3cb7d753f26a19150e6c6f0787a22a53))
* use correct chain in local net ([36f0cc0](https://gitlab.com/zenprotocol/zenprotocol/commit/36f0cc0695c1b661b32964c5f38510d1a3acf889))
* utxo retrival during a reorg ([3782c6c](https://gitlab.com/zenprotocol/zenprotocol/commit/3782c6c2bff8c588f76b9a63abeb670b410c9c27))
