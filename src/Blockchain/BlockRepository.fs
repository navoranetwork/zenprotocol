module Blockchain.BlockRepository

open Consensus
open Types
open DataAccess
open DatabaseContext
open BlockState

open Blockchain.Serialization

let contains session blockHash =
    Collection.containsKey session.context.blocks session.session blockHash

let tryGetHeader session hash =
    Collection.tryGet session.context.blocks session.session hash

let getHeader session hash =
    Collection.get session.context.blocks session.session hash

let getAllMainHeader session =
    Collection.getAll session.context.blocks session.session
    |> List.filter (fun x -> x.status = ExtendedBlockHeader.BlockStatus.MainChain)
    |> List.sortBy (fun x -> x.header.blockNumber)
    
let getMainHeaderFrom session blockNumber =
    getAllMainHeader session
    |> fun xs -> if List.length xs <= blockNumber then [] else List.skip blockNumber xs

let getMainHeaderPaginate session blockNumber take =
    getAllMainHeader session
    |> List.rev
    |> fun xs -> if List.length xs <= blockNumber then [] else List.skip blockNumber xs
    |> List.truncate take

/// Every MainCheckpointEvery-th main-chain block's hash, filled by tryGetMainHeaderByNumber's walks. A request for a block
/// by number walked back from the tip one header at a time, on the Blockchain actor: about 3 microseconds a header, so
/// block 500,000 of mainnet took 1.2 s and block 1 about 3 s, and a few such requests held up the connection of new blocks
/// (2026-11-09; the API's /blockchain/block?blockNumber=, an explorer). With the
/// checkpoints a request walks at most MainCheckpointEvery headers. A checkpoint is used only while its header is still on
/// the main chain (status MainChain, saved with every reorganization) at its number; one that is not is dropped. Kept in
/// memory only (nothing in the database changes); shared by every database of the process, which the same check makes safe.
[<Literal>]
let MainCheckpointEvery = 1000u

let private mainCheckpoints = System.Collections.Concurrent.ConcurrentDictionary<uint32, Hash.Hash>()

/// The main-chain header at `blockNumber` (None for 0 and above the tip), walking back from the nearest checkpoint at or
/// above it (or from the tip).
let tryGetMainHeaderByNumber session (tip : ExtendedBlockHeader.T) (blockNumber : uint32) : ExtendedBlockHeader.T option =
    if tip = ExtendedBlockHeader.empty || blockNumber = 0ul || blockNumber > tip.header.blockNumber then
        None
    else
        let validCheckpoint (c : uint32) =
            match mainCheckpoints.TryGetValue c with
            | true, hash ->
                match tryGetHeader session hash with
                | Some header when header.status = ExtendedBlockHeader.BlockStatus.MainChain && header.header.blockNumber = c ->
                    Some header
                | _ ->
                    mainCheckpoints.TryRemove c |> ignore
                    None
            | _ -> None
        // the first checkpoint at or above blockNumber that is still on the main chain, else the tip
        let rec start (c : uint32) =
            if c >= tip.header.blockNumber then tip
            else
                match validCheckpoint c with
                | Some header -> header
                | None -> start (c + MainCheckpointEvery)
        let first = (blockNumber + MainCheckpointEvery - 1u) / MainCheckpointEvery * MainCheckpointEvery
        // from a main-chain header, every parent is on the main chain: record the checkpoints passed
        let rec walk (header : ExtendedBlockHeader.T) =
            if header.header.blockNumber % MainCheckpointEvery = 0u then
                mainCheckpoints.[header.header.blockNumber] <- header.hash
            if header.header.blockNumber = blockNumber then Some header
            elif header.header.blockNumber < blockNumber then None
            else
                match tryGetHeader session header.header.parent with
                | Some parent -> walk parent
                | None -> None
        walk (start first)

/// Main-chain headers with block numbers from .. from+take-1 (capped at the tip; numbers start at 1, the genesis block), ascending: the last by number (the checkpoints above),
/// then its parents. Reads at most MainCheckpointEvery + take headers. getMainHeaderFrom read and sorted every header in
/// the database per call: the AddressDB catch-up called it once per 5,000-block batch, 213 times for mainnet, and the
/// Blockchain actor ran out of memory on the public node (2026-11-10).
let getMainHeadersByNumber session (tip : ExtendedBlockHeader.T) (from : uint32) (take : int) : ExtendedBlockHeader.T list =
    if tip = ExtendedBlockHeader.empty || take <= 0 || from > tip.header.blockNumber then []
    else
        let last = min tip.header.blockNumber (from + uint32 (take - 1))
        // block numbers start at 1 (the genesis block); 0 is no block
        let lastHeader = if last = 0u then None else tryGetMainHeaderByNumber session tip last
        let rec back (header : ExtendedBlockHeader.T) acc =
            let acc = header :: acc
            if header.header.blockNumber <= from then acc
            else
                match tryGetHeader session header.header.parent with
                | Some parent when parent.header.blockNumber = header.header.blockNumber - 1u -> back parent acc
                | _ -> []   // a broken link: nothing, never a partial answer
        match lastHeader with
        | Some h -> back h []
        | None -> []

let saveHeader session (block:ExtendedBlockHeader.T) =
    Collection.put session.context.blocks session.session block.hash block

let getFullBlock session (block:ExtendedBlockHeader.T) =
    let transactions =
        Collection.get session.context.blockTransactions session.session block.hash
        |> Seq.map (Collection.get session.context.transactions session.session)
        |> Seq.toList

    {
        header=block.header
        txMerkleRoot=block.txMerkleRoot
        witnessMerkleRoot=block.witnessMerkleRoot
        activeContractSetMerkleRoot=block.activeContractSetMerkleRoot
        commitments=block.commitments
        transactions=transactions
    }

let saveFullBlock session blockHash (block:Block) =
    // Save all transactions
    List.iter (fun ex -> Collection.put session.context.transactions session.session ex.txHash ex) block.transactions

    // Save reference from block to transactions
    List.map (fun ex->ex.txHash) block.transactions
    |> List.toSeq
    |> Collection.put session.context.blockTransactions session.session blockHash

    // Save reference from transactions to block
    List.iter (fun ex ->
        MultiCollection.put session.context.transactionBlocks session.session ex.txHash blockHash) block.transactions

let saveBlockState (session : Session) (blockHash : Hash.Hash) (blockState : BlockState.T) : unit =
    Collection.put session.context.blockState session.session blockHash blockState

let getBlockState session blockHash =
    Collection.get session.context.blockState session.session blockHash

let getBlockChildren session (block:ExtendedBlockHeader.T) =
    Index.getAll session.context.blockChildrenIndex session.session block.hash

let saveGenesisHash session genesisHash =
    SingleValue.put session.context.genesis session.session genesisHash

let tryGetGenesisHeader session =
    match SingleValue.tryGet session.context.genesis session.session with
    | Some blockHash ->
        let header = getHeader session blockHash
        Some header
    | None -> None

let tryGetTip session =
    match SingleValue.tryGet session.context.tip session.session with
    | Some blockHash ->
        let header = getHeader session blockHash
        let blockState = getBlockState session blockHash

        Some (header,blockState.ema,blockState.cgp)
    | None -> None

let tryGetJustTip session =
    SingleValue.tryGet session.context.tip session.session

let updateTip session blockHash =
    SingleValue.put session.context.tip session.session blockHash
