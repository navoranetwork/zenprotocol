# The CGP payout: created by the node, relayed, and protected from a wrong one

## In one paragraph

In the block that pays the winner of a CGP payout vote, the protocol requires a transaction that executes the CGP contract's
`Payout` command with exactly the recipient and amounts the vote decided. Release 1.0.13 never creates that transaction: it
waits for someone to send it. If nobody does, every block at that height is rejected (`No payout Tx`), and the chain stops
until the transaction arrives. This release makes the node create the transaction and relay it to its peers. It also refuses
a payout transaction whose outputs are not the winner's, so a wrong one sent first cannot push out the right one. **No
consensus rule changes:** the same blocks are valid and invalid as before. Only the node now builds and forwards the
transaction that the rules already require.

## What the protocol requires (unchanged)

- Every CGP interval (10,000 blocks on mainnet) has a snapshot, nominations and a vote. If a payout candidate wins, the CGP fund
  pays it at the payout block. That is the block whose number modulo the interval equals the coinbase maturity (100), so it is
  the 100th block of the next interval.
- Every node checks that this block contains exactly the payout the vote decided, recipient and amounts. A block without it, or
  with a different payout, is invalid. Nobody can change the recipient or the amount, hold the money back, or redirect it.
- The CGP contract accepts `Payout` only in the payout block itself.
- The transaction needs no key and no permission. Anyone can send it, and it only carries out what the vote decided.

## What this release does

All the code is in `src/Blockchain/Handler.fs`. While the next block is a payout block with a winner, the node does three things.

1. **It accepts only the canonical right payout.** That is a transaction whose only witness is one execution of the CGP
   contract with exactly the winner's outputs, the form the node creates itself. Anything else that executes the CGP
   contract is refused before it enters the mempool (`Refusing the CGP payout transaction …`). This covers a wrong amount or
   recipient, a second CGP execution, another contract's execution, or a signature in the same transaction. Such a
   transaction can still reach the mempool another way, for example as an orphan whose parent arrives later, or after a
   reorg. The node then drops it, together with anything built on it, on its next tick (once a second):
   `Dropping the CGP payout …`.
2. **The miner builds the payout block from its own payout.** The template for the payout block leaves out every CGP
   transaction in the mempool. In its place goes a payout that the node makes from the CGP contract's **confirmed** coins
   only, so no other transaction can take its coins away, and nothing else in it can fail later (`Miner created the CGP
   payout transaction …`). The transaction is read back from its own bytes first, because `Serialization.Data.size` counts
   one byte too many for a list, and the size function itself is consensus code that stays unchanged.
3. **Every node relays a payout.** On every tick, if no canonical payout is in its mempool, the node makes one the same
   way and sends it to its peers like any transaction (`Relaying the CGP payout transaction …`). It tries again every 30
   seconds until it works, and again after a reorg to another tip. It needs no wallet and no coins, and it does not run
   during the initial block download.

`ZEN_CGP_PAYOUT=off` switches all three off, so the node behaves exactly like 1.0.13. The tests use it to play a 1.0.13 miner.

**What it does not protect: a miner that still runs 1.0.13.** Such a miner builds its template from whatever its own
mempool holds. When nobody sends a payout, the relay gives it one and its payout block is valid. But an attacker can send
a wrong payout straight to it before the relayed one arrives. The two conflict on the CGP coins, and the miner then builds
an invalid payout block. Only miners that run this release are protected against that, so the miners need to upgrade.

Diagnostics only, with no effect on results: `BlockConnection.fs` and `BlockValidation.fs` log which check failed on a
`commitments mismatch`. In `Chain.fs`, the `local` chain (private development networks) makes a block every 2 s instead of
60 s. The mainnet and testnet parameters are those of 1.0.13.

## Tests

| Test | Result |
|---|---|
| `src/Blockchain.Tests/CgpPayoutTests.fs`: which transactions count as the right payout and which as wrong (amount ±1, recipient, missing or extra output, no outputs, a second CGP execution, another contract's execution, a signature, outputs in another order) | PASS, 13 of 13 (2026-10-25). The full Blockchain.Tests and Consensus.Tests pass as before (96 and 215) |
| Full CGP cycle on a private network (`local` chain): contracts activated, voters funded, allocation votes, 4 nominations, payout votes, and the payout block mined by the node itself | PASS (2026-10-25, this release's code): the payout block accepted |
| The same with a wrong payout (the winner's amount less 1) sent while the tip is the block before the payout block | PASS (2026-10-25, this release's code): refused, the payout block accepted |
| Relay: a two-node network where the miner runs as 1.0.13 (`ZEN_CGP_PAYOUT=off`) and the second node does not mine | PASS (2026-10-25, this release's code): the first payout block failed (`No payout Tx`) until the relayed payout arrived, then the chain went on |
| Mainnet replay of the .NET 10 build from genesis against the reference made by 1.0.13 | PASS (docs/NET10.md). The payout change touches no validation code |
| Live mainnet, side by side with the official 1.0.13 node through an interval's payout (2026-10-25/26) | PASS: payout block 1,060,100 (interval 106) and every block around it identical on both nodes, the CGP state identical before and after it (docs/NET10.md, "Side by side") |

The full-cycle runs use a vote simulator and test contracts that are not part of this release.

## Activating the CGP contract for the payout (1.1.1)

On mainnet the CGP contract is usually not active: it is activated only for a payout that needs it, and a payout cannot be
made while it is not. Release 1.0.13 leaves that to someone with a wallet. 1.1.1 can do it, off by default:

- `ZEN_CGP_KEEP_ACTIVE=on`, the wallet's password in `ZEN_CGP_WALLET_PASSWORD` (the node's environment only), and the contract's
  code in `ZEN_CGP_CODE_FILE` (default `contract-tool/cgp-contract.fst`; it must hash to the CGP contract's id, or it is not used).
- From 95 blocks before a payout block, and only when that payout has a winner (no winner, nothing to do), the wallet:
  activates the contract with its code if it is not active; extends it if it is active but would expire before; does nothing if
  it is active through the payout block. In both cases until a few blocks (5) after the payout block, so it costs little.
- Once per payout block (tried again at the next block if it failed), only for blocks made in the last two hours (a node catching up does not act on old payouts), paid
  from this wallet's ZP. The node still creates and relays the payout itself.
- Two nodes doing this for the same payout pay twice; the second finds the contract active only if the first's transaction
  is already mined. Run it on one node; a stand-by takes a smaller
  `ZEN_CGP_LEAD_BLOCKS` (5 to 95, default 95), for example 60, and does nothing when the first one worked.

## Rollout

A miner needs this release to be protected (see above). A non-mining node on this release relays the payout, which helps a
1.0.13 miner when nobody sends a payout, and otherwise neither gains nor loses anything. Until the miners upgrade, the payout
can still be sent by hand to a 1.0.13 miner: `POST /blockchain/contract/execute` with the CGP contract's `Payout` command and
the winner's outputs, then `POST /blockchain/publishtransaction`, while the tip is the block just before the payout block.
