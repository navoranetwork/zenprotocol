module Blockchain.OrphanPool

open Consensus
open Consensus.Types
open Infrastructure

/// The orphans by hash, with their arrival number; by arrival number; their count and bytes (kept, not counted: an add
/// counted the pool, ~1 ms per add at 10,000 orphans, measured 2026-11-08).
type T =
    {
        txs: Map<Hash.Hash, int64 * TransactionExtended>
        arrivals: Map<int64, Hash.Hash>
        next: int64
        count: int
        bytes: int64
        /// the orphans spending an output of each transaction hash (childrenOf without scanning the pool: 2.26 ms per call
        /// at 10,000 orphans)
        children: Map<Hash.Hash, Set<Hash.Hash>>
    }

let create () : T = { txs = Map.empty; arrivals = Map.empty; next = 0L; count = 0; bytes = 0L; children = Map.empty }

let private parentsOf (ex: TransactionExtended) =
    ex.tx.inputs |> List.choose (function Outpoint o -> Some o.txHash | Mint _ -> None) |> List.distinct

let private link (ex: TransactionExtended) children =
    parentsOf ex |> List.fold (fun m parent ->
        Map.add parent (Set.add ex.txHash (Map.tryFind parent m |> Option.defaultValue Set.empty)) m) children

let private unlink (ex: TransactionExtended) children =
    parentsOf ex |> List.fold (fun m parent ->
        match Map.tryFind parent m with
        | None -> m
        | Some set ->
            let set = Set.remove ex.txHash set
            if Set.isEmpty set then Map.remove parent m else Map.add parent set m) children

/// At most this many orphans (ZP_ORPHAN_MAX) and this many bytes of them (ZP_ORPHAN_MAX_MB): an orphan is a transaction
/// with an input the node does not know, which costs a sender nothing to make (random outpoints; no signature can be
/// checked without the input), and the pool had no limit and no expiry: a peer or an API caller could grow it until the
/// node ran out of memory, and every transaction accepted ran all of them again. Over the limit the oldest orphans make
/// room for the new one. Not consensus: which orphans a node keeps while it waits for their inputs.
let mutable maxCount =
    match System.Int32.TryParse (System.Environment.GetEnvironmentVariable "ZP_ORPHAN_MAX") with
    | true, n when n > 0 -> n
    | _ -> 10_000

let mutable maxBytes =
    match System.Int64.TryParse (System.Environment.GetEnvironmentVariable "ZP_ORPHAN_MAX_MB") with
    | true, n when n > 0L -> n * 1_048_576L
    | _ -> 100L * 1_048_576L

let remove txHash (pool: T) =
    match Map.tryFind txHash pool.txs with
    | None -> pool
    | Some (arrival, ex) ->
        { pool with
            txs = Map.remove txHash pool.txs
            arrivals = Map.remove arrival pool.arrivals
            count = pool.count - 1
            bytes = pool.bytes - int64 ex.raw.Length
            children = unlink ex pool.children }

/// Adds the orphan, making room by dropping the oldest over maxCount or maxBytes; an orphan larger than maxBytes alone is
/// not kept.
let add (ex: TransactionExtended) (pool: T) =
    if Map.containsKey ex.txHash pool.txs then pool
    elif int64 ex.raw.Length > maxBytes then pool
    else
        let rec room (pool: T) =
            if pool.count > 0 && (pool.count >= maxCount || pool.bytes + int64 ex.raw.Length > maxBytes) then
                room (remove (Seq.head pool.arrivals).Value pool)
            else pool
        let pool = room pool
        { txs = Map.add ex.txHash (pool.next, ex) pool.txs
          arrivals = Map.add pool.next ex.txHash pool.arrivals
          next = pool.next + 1L
          count = pool.count + 1
          bytes = pool.bytes + int64 ex.raw.Length
          children = link ex pool.children }

let count (pool: T) = pool.count

let toList (pool: T) = pool.txs |> Map.toList |> List.map (fun (_, (_, ex)) -> ex)

let containsTransaction txHash (pool: T) = Map.containsKey txHash pool.txs

let isEmpty (pool: T) = pool.count = 0

/// In the order of their hashes, as before.
let foldWriter f state (orphanPool: T) = Map.foldBack (fun _ (_, ex) state  ->
    Writer.bind state (fun state -> f state ex)) orphanPool.txs (Writer.ret state)

/// The orphans that spend an output of the transaction (txHash): the only ones its arrival can make valid, unless it
/// activates a contract (TransactionHandler.validateOrphansAfter).
let childrenOf (txHash: Hash.Hash) (pool: T) : TransactionExtended list =
    match Map.tryFind txHash pool.children with
    | None -> []
    | Some hashes -> hashes |> Set.toList |> List.choose (fun h -> Map.tryFind h pool.txs |> Option.map snd)
