module Blockchain.Handler

open Infrastructure
open Result
open Writer
open ServiceBus.Agent
open Messaging.Services
open Consensus
open Blockchain
open EffectsWriter
open Consensus.Types
open State
open DatabaseContext
open Infrastructure.LogEvent
open Chain
open Environment

[<Literal>]
let THRESHOLD_DURATION = 10000UL

let getUnionCaseName (x:'a) =
    match Microsoft.FSharp.Reflection.FSharpValue.GetUnionFields(x, typeof<'a>) with
    | case, _ -> case.Name

let logStartAction actionType action =
    eventX (sprintf "Blockchain: Handling %s {action} started" actionType)
    >> setField "action" (getUnionCaseName action)
    |> Log.info

let logEndAction timestamp actionType action =
    if Timestamp.now() > timestamp + THRESHOLD_DURATION then
        eventX (sprintf "Blockchain: Handling %s {action} ended, action took more than 10 seconds" actionType)
        >> setField "action" (getUnionCaseName action)
        |> Log.warning
    else
        eventX (sprintf "Blockchain: Handling %s {action} ended" actionType)
        >> setField "action" (getUnionCaseName action)
        |> Log.info


// ---- The CGP payout transaction (docs/CGP-PAYOUT.md). No block-validity rule changes here: this is mempool and template policy.
// In the payout block of a CGP vote the block must carry exactly one execution of the CGP contract, with exactly the winner's
// outputs. Release 1.0.13 never creates it, and it builds its template from whatever its mempool holds, so anyone could keep
// the payout block from being built: a wrong payout sent first, a "right" one bundled with something that fails later, or
// one that spends coins that disappear. This node therefore
//   - accepts into its mempool, while the next block is a payout block, only the canonical right payout: a transaction
//     whose only witness is the CGP execution with the winner's outputs (isWrongPayout), and drops any other CGP
//     transaction that reaches its mempool another way (orphans, a reorg) on its next tick;
//   - builds the payout block's template without any CGP transaction from the mempool, with a payout it makes itself from
//     the CGP contract's confirmed coins only (templateState);
//   - relays a payout made the same way to its peers, so a miner running 1.0.13 can find one (relayCgpPayout). Such a miner
//     is still exposed to a wrong payout sent straight to it: only miners running this release are protected.
// ZEN_CGP_PAYOUT=off switches all of it off (exactly the 1.0.13 behaviour), for tests that need a 1.0.13 miner.
let private cgpPayoutOff = System.Environment.GetEnvironmentVariable "ZEN_CGP_PAYOUT" = "off"

/// The outputs the next block's payout must have, when the next block is a payout block with a winner.
let payoutOutputsDue chain session (state:State) : Output list option =
    let nextBlockNumber = state.tipState.tip.header.blockNumber + 1ul
    if cgpPayoutOff || not (CGP.isPayoutBlock chain nextBlockNumber) then None else
    // the winner of the vote that this payout block pays (state.cgp may still hold the previous interval's payout)
    (CGP.update (Tally.Handler.getWinner session (CGP.getInterval chain nextBlockNumber)) state.cgp).payout
    |> Option.map CGP.Connection.internalizeRecipient

/// The canonical right payout: the transaction's only witness is one CGP execution whose outputs are the ones due. That is
/// the form this node creates (the CGP contract's own coins, no other signature or contract), so nothing else in the
/// transaction can make it fail later; a block may hold only one CGP execution ("Multiple payout Txs").
let isRightPayout chain (due: Output list) (ex: TransactionExtended) =
    match ex.tx.witnesses with
    | [ ContractWitness cw ] when cw.contractId = chain.cgpContractId ->
        CGP.Contract.extractPayoutOutputs cw.messageBody
        |> Option.map (fun outputs -> List.sort outputs = List.sort due)
        |> Option.defaultValue false
    | _ -> false

/// A transaction that executes the CGP contract but is not the canonical right payout.
let isWrongPayout chain (due: Output list) (ex: TransactionExtended) =
    CGP.Connection.isPayoutTransaction chain ex && not (isRightPayout chain due ex)

/// A memory state with nothing from the mempool: the tip's confirmed coins, contracts and states only.
let private confirmedMemoryState (state:State) =
    { state.memoryState with
        utxoSet = UtxoSet.asDatabase
        activeContractSet = state.tipState.activeContractSet
        mempool = MemPool.empty
        contractStates = ContractStates.asDatabase }

/// The memory state without the mempool transactions that `drop` selects (and what was built on them): the rest of the
/// mempool validated again, in arrival order, from the tip, as after a block (BlockHandler.getMemoryState).
let private rebuildWithout chain session timestamp (state:State) (drop: TransactionExtended -> bool) : EffectsWriter<MemoryState> =
    let all = MemPool.getTransactions state.memoryState.mempool
    let tip = state.tipState.tip.header.blockNumber
    all
    |> List.filter (drop >> not)
    |> List.fold (fun writer ex ->
        Writer.bind writer (fun memoryState ->
            TransactionHandler.validateInputs chain session session.context.contractPath tip timestamp ex memoryState false))
        (ret (confirmedMemoryState state))

/// The mempool without its wrong payouts, when the next block is a payout block and it holds any.
let withoutWrongPayouts chain session timestamp (state:State) : EffectsWriter<MemoryState> =
    match payoutOutputsDue chain session state with
    | None -> ret state.memoryState
    | Some due ->
        let wrong = MemPool.getTransactions state.memoryState.mempool |> List.filter (isWrongPayout chain due)
        if List.isEmpty wrong then ret state.memoryState else
        wrong |> List.iter (fun ex ->
            eventX "Dropping the CGP payout transaction {hash}: it is not the vote winner's payout"
            >> setField "hash" (Hash.toString ex.txHash)
            |> Log.warning)
        let wrong = wrong |> List.map (fun ex -> ex.txHash) |> Set.ofList
        rebuildWithout chain session timestamp state (fun ex -> Set.contains ex.txHash wrong)

/// The most bytes of transactions sent for one request of a peer (it asks again for the rest)
[<Literal>]
let RequestedTransactionsBytes = 16_777_216

/// The first items whose lengths add up to at most `limit`; the first one always
let withinBytes limit (items: byte[] list) =
    let rec loop total acc = function
        | (item: byte[]) :: rest when List.isEmpty acc || total + item.Length <= limit -> loop (total + item.Length) (item :: acc) rest
        | _ -> List.rev acc
    loop 0 [] items

let handleCommand chainParams command session timestamp (state:State) =
    logStartAction "command" command

    let contractPath = session.context.contractPath

    let env : Env =
        {
            chainParams   = chainParams
            contractsPath = contractPath
            timestamp     = timestamp
            session       = session
        }

    let result =
        match command with
        | ValidateTransaction ex ->
            match payoutOutputsDue chainParams session state with
            | Some due when isWrongPayout chainParams due ex ->
                eventX "Refusing the CGP payout transaction {hash}: it is not the vote winner's payout"
                >> setField "hash" (Hash.toString ex.txHash)
                |> Log.warning
                ret state
            | _ ->
                effectsWriter {
                    let! memoryState =
                        TransactionHandler.validateTransaction chainParams session contractPath state.tipState.tip.header.blockNumber
                            timestamp ex state
                    return {state with memoryState = memoryState}
                }
        | RequestMemPool peerId ->
            effectsWriter {
                let txHashes = MemPool.getTxHashes state.memoryState.mempool
                do! sendMemPool peerId txHashes
                return state
            }
        | RequestTransactions (peerId, txHashes) ->
             effectsWriter {
                // each transaction once, and at most RequestedTransactionsBytes of them: a request that named one transaction
                // thousands of times was answered with as many copies
                let txs =
                    List.distinct txHashes
                    |> List.choose (fun txHash -> MemPool.getTransaction txHash state.memoryState.mempool)
                    |> List.map (fun ex-> ex.raw)
                    |> withinBytes RequestedTransactionsBytes

                if not <| List.isEmpty txs then
                    do! sendTransactions peerId txs

                return state
             }
        | HandleMemPool (peerId,txHashes)
        | HandleNewTransactions (peerId, txHashes) ->
            effectsWriter {
                if not <| List.exists (fun txHash -> Set.contains txHash state.memoryState.invalidTxHashes) txHashes then
                    let missingTxHashes = List.filter (fun txHash -> not <| MemPool.containsTransaction txHash state.memoryState.mempool) txHashes

                    if not <| List.isEmpty missingTxHashes then
                        do! getTransactions peerId missingTxHashes

                return state
            }
        | ValidateBlock (peerId,block) ->
            BlockHandler.validateBlock env (Some peerId) block state
        | ValidateMinedBlock block ->
            BlockHandler.validateBlock env None block state
        | HandleTip (peerId,header) ->
            BlockHandler.handleTip env peerId header state
        | ValidateNewBlockHeader (peerId, header) ->
            BlockHandler.validateNewBlockHeader env peerId header state
        | RequestTip peerId ->
            effectsWriter {
                if state.tipState.tip <> ExtendedBlockHeader.empty then
                    do! sendTip peerId state.tipState.tip.header

                return state
            }
        | RequestBlock (peerId, blockHash) ->
            effectsWriter {
                match BlockRepository.tryGetHeader session blockHash with
                | None -> return state
                | Some block ->
                    let block = BlockRepository.getFullBlock session block
                    do! sendBlock peerId block

                    return state
            }
        | RequestHeaders (peerId, from, endHash) ->
            effectsWriter {
                if state.tipState.tip.hash <> Hash.zero then
                    do! InitialBlockDownload.getHeaders session peerId from endHash

                return state
            }
        | HandleHeaders (peerId,headers) ->
           effectsWriter {
               let! initialBlockDownload = InitialBlockDownload.processHeaders chainParams session timestamp peerId headers state.initialBlockDownload
               return {state with initialBlockDownload = initialBlockDownload}
           }

    logEndAction timestamp "command" command

    result

/// The canonical payout for the next block, made from the CGP contract's confirmed coins only (nothing from the mempool), so
/// no other transaction can take its coins away. Needs no wallet and no coins of the node's own.
let createCgpPayout chain session timestamp (state:State) (due: Output list) : TransactionExtended option =
    let msgBody = CGP.Contract.createPayoutMsgBody due
    let confirmed = { state with memoryState = confirmedMemoryState state }
    match TransactionHandler.executeContract session TxSkeleton.empty timestamp chain.cgpContractId "Payout" None msgBody confirmed false with
    | Ok tx ->
        // Take the transaction through its byte form, as a transaction that arrives from a wallet or a peer does.
        // Serialization.Data.size counts one byte too many for a List (the payout message body holds one), so
        // Transaction.toExtended leaves a trailing zero byte in `raw` and its hashes are not the hashes of the bytes
        // the block carries ("commitments mismatch" at the payout block). Reading the bytes back hashes exactly those.
        match Serialization.TransactionExtended.deserialize (Transaction.toExtended tx).raw with
        | Some ex when isRightPayout chain due ex -> Some ex
        | Some _ ->
            eventX "Could not create the CGP payout transaction: the contract did not return the canonical payout" |> Log.error
            None
        | None ->
            eventX "Could not create the CGP payout transaction: it does not read back from its bytes" |> Log.error
            None
    | Error e ->
        eventX "Could not create the CGP payout transaction: {error}" >> setField "error" e |> Log.error
        None

// The payout block's template state, kept per tip and per mempool, so that repeated template requests do not validate the
// whole mempool again each time.
let mutable private templateCache : (Hash.Hash * Set<Hash.Hash> * MemoryState) option = None

/// The state a payout block's template is built from: the mempool without any CGP transaction, plus the node's own canonical
/// payout. Outside a payout block with a winner, or if the payout cannot be made, the state as it is (1.0.13's behaviour).
let private templateState chain session timestamp (state:State) : State =
    match payoutOutputsDue chain session state with
    | None -> state
    | Some due ->
        match createCgpPayout chain session timestamp state due with
        | None -> state
        | Some payout ->
            let tipHash = state.tipState.tip.hash
            let pool = MemPool.getTxHashes state.memoryState.mempool |> Set.ofList
            let memoryState =
                match templateCache with
                | Some (h, p, m) when h = tipHash && p = pool -> m
                | _ ->
                    let _, withoutCgp =
                        if MemPool.getTransactions state.memoryState.mempool |> List.exists (CGP.Connection.isPayoutTransaction chain) then
                            Writer.unwrap (rebuildWithout chain session timestamp state (CGP.Connection.isPayoutTransaction chain))
                        else Writer.unwrap (ret state.memoryState)
                    let tip = state.tipState.tip.header.blockNumber
                    let _, m =
                        Writer.unwrap (TransactionHandler.validateInputs chain session session.context.contractPath tip timestamp payout withoutCgp false)
                    templateCache <- Some (tipHash, pool, m)
                    eventX "Miner created the CGP payout transaction {hash}" >> setField "hash" (Hash.toString payout.txHash) |> Log.warning
                    m
            { state with memoryState = memoryState }

// The tip the relay last created a payout for, and when it last tried.
let mutable private payoutRelayTip = Hash.zero
let mutable private payoutRelayTried = 0UL

/// Payout relay, on every tick while the next block is a payout block with a winner: drop any wrong CGP transaction that
/// reached the mempool (also by the orphan path or a reorg), and when no canonical payout is there, create one from the
/// CGP contract's confirmed coins and send it to the peers like any transaction (tried again every 30 s until it works).
/// A miner on another node, also one running 1.0.13, then finds it in its mempool. Not a consensus change.
let private relayCgpPayout chain session timestamp (state:State) : EffectsWriter<MemoryState> =
    let due = if InitialBlockDownload.isActive state.initialBlockDownload then None else payoutOutputsDue chain session state
    match due with
    | None -> ret state.memoryState
    | Some due ->
        effectsWriter {
            let! memoryState = withoutWrongPayouts chain session timestamp state
            let state = { state with memoryState = memoryState }
            let tipHash = state.tipState.tip.hash
            let hasPayout = MemPool.getTransactions memoryState.mempool |> List.exists (isRightPayout chain due)
            if hasPayout || (payoutRelayTip = tipHash && timestamp < payoutRelayTried + 30000UL) then
                return memoryState
            else
                payoutRelayTip <- tipHash
                payoutRelayTried <- timestamp
                match createCgpPayout chain session timestamp state due with
                | Some ex ->
                    eventX "Relaying the CGP payout transaction {hash} for block {block}"
                    >> setField "hash" (Hash.toString ex.txHash)
                    >> setField "block" (state.tipState.tip.header.blockNumber + 1ul)
                    |> Log.warning
                    return! TransactionHandler.validateTransaction chain session session.context.contractPath
                                state.tipState.tip.header.blockNumber timestamp ex state
                | None ->
                    return memoryState
        }

let handleRequest chain (requestId:RequestId) request session timestamp state =
    logStartAction "request" request

    match request with
    | ExecuteContract (contractId, command, sender, messageBody, txSkeleton) ->
        TransactionHandler.executeContract session txSkeleton timestamp contractId command sender messageBody state false
        |> requestId.reply<Result<Transaction, string>>
    | GetBlockTemplate pkHash ->
        let state =
            let nextBlockNumber = state.tipState.tip.header.blockNumber + 1ul
            if CGP.isPayoutBlock chain nextBlockNumber then
                let interval = CGP.getInterval chain nextBlockNumber
                let winner   = Tally.Handler.getWinner session interval
                let cgp = CGP.update winner state.cgp
                {state with cgp = cgp}
            else
                state
        // The payout block: no CGP transaction from the mempool, the node's own canonical payout instead.
        let state = templateState chain session timestamp state
        BlockTemplateBuilder.makeTransactionList chain session state timestamp
        <@> fun (memState, validatedTransactions) ->
            Block.createTemplate chain state.tipState.tip.header timestamp state.tipState.ema memState.activeContractSet state.cgp validatedTransactions pkHash
        |> Result.get
        |> requestId.reply<Block>
    | GetBlock (mainChain,blockHash) ->
        let isValid (header:ExtendedBlockHeader.T) = (not mainChain) || header.status = ExtendedBlockHeader.MainChain

        match BlockRepository.tryGetHeader session blockHash with
        | Some header when isValid header  ->
            BlockRepository.getFullBlock session header
            |> Some
            |> requestId.reply<Types.Block option>
        | _ -> requestId.reply<Types.Block option> None
    | GetBlockByNumber blockNumber ->
        if blockNumber > state.tipState.tip.header.blockNumber || blockNumber = 0ul then
            requestId.reply<Types.Block option> None
        else
            let rec findBlock (header:ExtendedBlockHeader.T) =
                if header.header.blockNumber = blockNumber then
                    BlockRepository.getFullBlock session header
                else
                    BlockRepository.getHeader session header.header.parent
                    |> findBlock

            findBlock state.tipState.tip
            |> Some
            |> requestId.reply<Types.Block option>

    | GetBlockHeader blockHash ->
        match BlockRepository.tryGetHeader session blockHash with
        | Some header ->
            Some header.header
            |> requestId.reply<Types.BlockHeader option>
        | None -> requestId.reply<Types.BlockHeader option> None
    | GetBlocks (blockNumber, take) ->
        /// TODO: return Block instead of byte array
        BlockRepository.getMainHeaderPaginate session blockNumber take
        |> List.map (fun header -> header.header.blockNumber, (Serialization.Block.serialize (BlockRepository.getFullBlock session header)))
        |> requestId.reply<List<uint32 * byte array>>
    | GetMainBlocks (from, take) ->
        // `from` counts headers to skip from genesis (block 1), as getMainHeaderFrom did: the first block is from + 1
        BlockRepository.getMainHeadersByNumber session state.tipState.tip (uint32 (max from 0) + 1u) take
        |> List.map (fun header -> Serialization.Block.serialize (BlockRepository.getFullBlock session header))
        |> requestId.reply<List<byte array>>
    | GetAllBlocks from ->
        /// TODO: return Block instead of byte array
        let tip = state.tipState.tip
        // blocks from + 1 .. the tip (genesis is block 1; `from` = 0 is the whole chain), as getMainHeaderFrom did
        let first = uint32 (max from 0) + 1u
        let take = if tip = ExtendedBlockHeader.empty || first > tip.header.blockNumber then 0 else int (tip.header.blockNumber - first) + 1
        BlockRepository.getMainHeadersByNumber session tip first take
        |> List.map (fun header -> header.hash, (Serialization.Block.serialize (BlockRepository.getFullBlock session header)))
        |> Map.ofList
        |> requestId.reply<Map<Hash.Hash, byte array>>
    | GetTip ->
        if state.tipState.tip <> ExtendedBlockHeader.empty then
            Some (state.tipState.tip.hash, state.tipState.tip.header)
            |> requestId.reply<(Hash.Hash*Types.BlockHeader) option>
        else
            requestId.reply<(Hash.Hash*Types.BlockHeader) option> None
    | GetActiveContracts ->
        ActiveContractSet.getContracts state.memoryState.activeContractSet
        |> Seq.map (fun contract ->
            {
                contractId = contract.contractId
                expiry = contract.expiry
                code = contract.code
            }:ActiveContract)
        |> List.ofSeq
        |> requestId.reply<ActiveContract list>
    | GetActiveContract contractId ->
        ActiveContractSet.tryFind contractId state.memoryState.activeContractSet
        |> Option.map (fun contract ->
            {
                contractId = contract.contractId
                expiry = contract.expiry
                code = contract.code
            }:ActiveContract)
        |> requestId.reply<ActiveContract option>
    | GetAllHeaders ->
        let rec getHeaders tip headers =
            let header = BlockRepository.getHeader session tip

            if header.header.blockNumber = 1ul then
                header.header :: headers
            else
                getHeaders header.header.parent (header.header :: headers)

        getHeaders state.tipState.tip.hash []
        |> requestId.reply<BlockHeader list>
    | GetHeaders (blockNumber, take) ->
        BlockRepository.getMainHeaderPaginate session blockNumber take
        |> List.map (fun header -> header.header)
        |> requestId.reply<BlockHeader list>
    | GetMempool ->
        MemPool.toList state.memoryState.mempool
        |> List.map (fun ex-> ex.txHash,ex.tx)
        |> requestId.reply<List<Hash.Hash * Transaction>>
    | GetBlockChainInfo ->
        let tip = state.tipState.tip.header

        let difficulty =
            if state.tipState.tip.header.blockNumber = 0ul then
                1.0
            else
                let mutable shift = (tip.difficulty >>> 24) &&& 0xfful;
                let mutable diff =
                    float 0x0000ffff / float (tip.difficulty &&& 0x00fffffful)

                while shift < 29ul do
                    diff <- diff * 256.0
                    shift <- shift + 1ul

                while shift > 29ul do
                    diff <- diff / 256.0
                    shift <- shift - 1ul

                diff

        let syncing = InitialBlockDownload.isActive state.initialBlockDownload

        {
            chain = chain.name
            blocks = state.tipState.tip.header.blockNumber
            headers =
                InitialBlockDownload.getPeerHeader state.initialBlockDownload
                |> Option.map (fun bh -> bh.blockNumber)
                |> Option.defaultValue state.headers
            medianTime = EMA.earliest state.tipState.ema
            difficulty = difficulty
            initialBlockDownload = syncing
            tipBlockHash = Block.hash state.tipState.tip.header
        }
        |> requestId.reply<BlockchainInfo>

    | GetTransaction txHash ->
        match MemPool.getTransaction txHash state.memoryState.mempool with
        | Some ex ->
            Some (ex.tx,0ul)
            |> requestId.reply<(Transaction*uint32) option>
        | None ->
            TransactionRepository.tryGetTransaction session txHash
            |> Option.bind (fun tx ->
                TransactionRepository.tryGetTransactionBlock session txHash
                |> Option.map (fun block -> tx,block))
            |> function
            | Some (ex,block) ->
                let confirmations = (state.tipState.tip.header.blockNumber - block.header.blockNumber) + 1ul

                Some (ex.tx,confirmations)
                |> requestId.reply<(Transaction*uint32) option>
            | None ->
                requestId.reply<(Transaction*uint32) option> None

    | CheckTransaction ex ->
        TransactionValidation.validateBasic ex.tx
        >>= fun _ -> TransactionValidation.validateInContext chain
                        (TransactionHandler.getUTXO session)
                        session.context.contractPath
                        (state.tipState.tip.header.blockNumber + 1ul)
                        timestamp
                        state.memoryState.activeContractSet
                        state.memoryState.contractCache
                        state.memoryState.utxoSet
                        (TransactionHandler.getContractState session)
                        state.memoryState.contractStates
                        ex
        <@> (fun _ -> ex.txHash)
        |> requestId.reply<Result<Hash.Hash,ValidationError.ValidationError>>
    | GetTotalZP ->
        Chain.getCurrentZPIssuance chain state.tipState.tip.header.blockNumber
        |> requestId.reply
    | GetCandidates interval ->
        Tally.Repository.Candidates.tryGet session session.session interval
        |> Option.defaultValue []
        |> requestId.reply
    | GetBlockReward blockNumber ->
        blockReward blockNumber state.cgp.allocation
        |> (+) (blockAllocation blockNumber state.cgp.allocation)
        |> requestId.reply
    | GetWinner ->
        CGP.getInterval chain state.tipState.tip.header.blockNumber
        |> Tally.Handler.getWinner session
        |> requestId.reply<Winner option>
    | GetCGP ->
        let blockNumber = state.tipState.tip.header.blockNumber + 1ul
        if CGP.isPayoutBlock chain blockNumber then
            let interval = CGP.getInterval chain blockNumber
            let winner   = Tally.Handler.getWinner session interval
            CGP.update winner state.cgp
        else
            state.cgp
        |> requestId.reply<CGP.T>
    | GetCgpHistory ->

        let getBlockState blockNumber header =
            let rec findBlock (header:ExtendedBlockHeader.T) =
                if header.header.blockNumber = blockNumber then
                    (BlockRepository.getBlockState session header.hash).cgp, header 
                else
                    BlockRepository.getHeader session header.header.parent
                    |> findBlock

            findBlock header

        let rec getCGP interval header cgpList =
            if interval = 0ul then
               cgpList
            else
                let (cgp, lastHeader) = getBlockState (interval * chain.intervalLength) header

                (cgp :: cgpList)
                |> getCGP (interval - 1ul) lastHeader
         
        let currentInterval = CGP.getInterval chain state.tipState.tip.header.blockNumber - 1ul
                
        []
        |> getCGP currentInterval state.tipState.tip
        |> List.mapi (fun i cgp -> (uint32 i + 1ul,cgp))
        |> requestId.reply<(uint32 * CGP.T) list>
    |> ignore

    logEndAction timestamp "request" request

    ret state

let handleEvent _ _ _ state =
    ret state

let tick chain session timestamp state = effectsWriter {
    let! ibd = InitialBlockDownload.tick timestamp state.initialBlockDownload
    let state = {state with initialBlockDownload = ibd}
    let! memoryState = relayCgpPayout chain session timestamp state

    return {state with memoryState = memoryState}
}
