module Blockchain.Tests.BlockByNumberTests

// BlockRepository.tryGetMainHeaderByNumber (2026-11-09): a block by number from the nearest main-chain checkpoint instead
// of a walk from the tip. The answer must be the walk's answer for every number, also after a reorganization replaces
// checkpointed blocks, and the walk from a checkpoint must be short.
open NUnit.Framework
open FsUnit
open Consensus
open Consensus.Types
open Blockchain

let private tempDir () = System.IO.Path.Combine (System.IO.Path.GetTempPath (), System.IO.Path.GetRandomFileName ())

/// headers from `parent` (number `from` - 1) up to `upTo`, all with `status`; `salt` makes another branch's hashes
let private chain (session: DatabaseContext.Session) (parent: Hash.Hash) (from: uint32) (upTo: uint32) salt status =
    let mutable parent = parent
    [ for n in from .. upTo do
        let header = { version = 0ul; parent = parent; blockNumber = n; commitments = Hash.zero
                       timestamp = uint64 n + salt; difficulty = 0ul; nonce = salt, 0UL }
        let ext : ExtendedBlockHeader.T =
            { hash = Block.hash header; header = header; status = status; chainWork = None
              txMerkleRoot = Hash.zero; activeContractSetMerkleRoot = Hash.zero; witnessMerkleRoot = Hash.zero; commitments = [] }
        BlockRepository.saveHeader session ext
        parent <- ext.hash
        yield ext ]

/// the old way: walk back from the tip header by header
let private byWalk (session: DatabaseContext.Session) (tip: ExtendedBlockHeader.T) (n: uint32) =
    if n = 0ul || n > tip.header.blockNumber then None
    else
        let rec walk (h: ExtendedBlockHeader.T) =
            if h.header.blockNumber = n then Some h.hash
            else walk (BlockRepository.getHeader session h.header.parent)
        walk tip

let private byNumber session tip n = BlockRepository.tryGetMainHeaderByNumber session tip n |> Option.map (fun h -> h.hash)

[<Test>]
let ``A block by number is the walk's block for every number, before and after a reorganization``() =
    use context = DatabaseContext.createEmpty (tempDir ())
    use session = DatabaseContext.createSession context
    let main = chain session Hash.zero 1ul 3500ul 0UL ExtendedBlockHeader.MainChain
    let tip = List.last main
    let numbers = [ 0ul; 1ul; 2ul; 999ul; 1000ul; 1001ul; 1999ul; 2000ul; 2500ul; 2999ul; 3000ul; 3001ul; 3499ul; 3500ul; 3501ul ]
    // twice: the first pass fills the checkpoints, the second uses them
    for _ in 1 .. 2 do
        for n in numbers do
            byNumber session tip n |> should equal (byWalk session tip n)
    // a reorganization from 1500: blocks 1500..3500 leave the main chain (as BlockHandler saves them: Connected), a longer
    // branch 1500..3700 becomes main; the checkpoints 2000 and 3000 now name blocks off the main chain
    for h in main |> List.filter (fun h -> h.header.blockNumber >= 1500ul) do
        BlockRepository.saveHeader session (ExtendedBlockHeader.unmarkAsMain h)
    let fork = main |> List.find (fun h -> h.header.blockNumber = 1499ul)
    let branch = chain session fork.hash 1500ul 3700ul 7UL ExtendedBlockHeader.MainChain
    let tip2 = List.last branch
    for _ in 1 .. 2 do
        for n in numbers @ [ 3600ul; 3700ul; 3701ul ] do
            byNumber session tip2 n |> should equal (byWalk session tip2 n)
    // and back: the old branch is main again (a second reorganization), its checkpoints valid again
    for h in branch do BlockRepository.saveHeader session (ExtendedBlockHeader.unmarkAsMain h)
    for h in main |> List.filter (fun h -> h.header.blockNumber >= 1500ul) do
        BlockRepository.saveHeader session (ExtendedBlockHeader.markAsMain h)
    for n in numbers do
        byNumber session tip n |> should equal (byWalk session tip n)

[<Test>]
let ``From a checkpoint a deep block is found without the headers above that checkpoint``() =
    use context = DatabaseContext.createEmpty (tempDir ())
    use session = DatabaseContext.createSession context
    let main = chain session Hash.zero 1ul 5000ul 11UL ExtendedBlockHeader.MainChain
    let tip = List.last main
    byNumber session tip 5ul |> should equal (byWalk session tip 5ul)    // fills the checkpoints
    // headers 2001..4999 saved again with a broken parent link: a walk from the tip cannot pass them, a walk from
    // checkpoint 1000 or 2000 never reads them
    for h in main |> List.filter (fun h -> h.header.blockNumber > 2000ul && h.header.blockNumber < 5000ul) do
        BlockRepository.saveHeader session { h with header = { h.header with parent = Hash.compute "broken"B } }
    for n in [ 1ul; 2ul; 999ul; 1000ul; 1001ul; 1500ul; 2000ul ] do
        byNumber session tip n |> should equal (Some (main.[int n - 1]).hash)

[<Test>]
let ``After a reorganization to a lower tip, checkpoints below it are used and those above it are not``() =
    use context = DatabaseContext.createEmpty (tempDir ())
    use session = DatabaseContext.createSession context
    let main = chain session Hash.zero 1ul 3500ul 13UL ExtendedBlockHeader.MainChain
    let tip = List.last main
    for n in [ 500ul; 1500ul; 2500ul; 3500ul ] do byNumber session tip n |> should equal (byWalk session tip n)
    // a shorter branch with more work from 2200 to 2400 becomes main: 2200..3500 leave the main chain
    for h in main |> List.filter (fun h -> h.header.blockNumber >= 2200ul) do
        BlockRepository.saveHeader session (ExtendedBlockHeader.unmarkAsMain h)
    let fork = main |> List.find (fun h -> h.header.blockNumber = 2199ul)
    let branch = chain session fork.hash 2200ul 2400ul 17UL ExtendedBlockHeader.MainChain
    let tip2 = List.last branch
    for n in [ 1ul; 999ul; 1000ul; 1999ul; 2000ul; 2199ul; 2200ul; 2400ul; 2401ul; 3000ul; 3500ul ] do
        byNumber session tip2 n |> should equal (byWalk session tip2 n)

[<Test>]
let ``Headers by number are the old full load's answer for every window, before and after a reorganization``() =
    // as the node: genesis is block 1 with no parent; GetMainBlocks/GetAllBlocks take `from` = headers to skip, so
    // their first block is from + 1 (getMainHeaderFrom's meaning). A wallet syncing from 0 must get the whole chain:
    // the first version of this change took `from` as a block number and answered nothing for 0 (the lab testnet's
    // wallet KeyNotFoundException, 2026-11-10 21:08 UTC).
    use context = DatabaseContext.createEmpty (tempDir ())
    use session = DatabaseContext.createSession context
    let main = chain session Hash.zero 1ul 2500ul 0UL ExtendedBlockHeader.MainChain
    let tip = List.last main
    let old from take = BlockRepository.getMainHeaderFrom session from |> List.truncate take |> List.map (fun h -> h.hash)
    let byNumber tip from take = BlockRepository.getMainHeadersByNumber session tip (uint32 from + 1u) take |> List.map (fun h -> h.hash)
    let windows = [ 0, 1; 0, 5000; 0, 2500; 0, 2501; 1, 3; 999, 2; 1000, 1000; 1500, 5000; 2498, 5; 2499, 1; 2499, 10; 2500, 5; 7, 0 ]
    (BlockRepository.getMainHeadersByNumber session tip 1u 2600 |> List.length) |> should equal 2500
    for _ in 1 .. 2 do
        for (from, take) in windows do
            byNumber tip from take |> should equal (old from take)
    // a reorganization: 2000..2500 leave, a branch 2000..2700 is main
    for h in main |> List.filter (fun h -> h.header.blockNumber >= 2000ul) do
        BlockRepository.saveHeader session (ExtendedBlockHeader.unmarkAsMain h)
    let fork = main |> List.find (fun h -> h.header.blockNumber = 1999ul)
    let branch = chain session fork.hash 2000ul 2700ul 7UL ExtendedBlockHeader.MainChain
    let tip2 = List.last branch
    for (from, take) in windows @ [ 1995, 10; 2600, 200; 0, 2700 ] do
        byNumber tip2 from take |> should equal (old from take)
