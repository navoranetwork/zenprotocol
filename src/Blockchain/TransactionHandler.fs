module Blockchain.TransactionHandler

open Blockchain
open Blockchain.EffectsWriter
open Messaging.Events
open Infrastructure
open Consensus
open Consensus.ValidationError
open Consensus.Types
open State
open Infrastructure.LogEvent
open Zen.Types.Main
open Result

let getUTXO = UtxoSetRepository.get
let getContractState = ContractStateRepository.get

let private logEventWithHash template hash =
    eventX template
    >> setField "hash" (Hash.toString hash)
    |> Log.info
    
let private logEventWithHashAndError template hash error =
    eventX template
    >> setField "hash" (Hash.toString hash)
    >> setField "error" (error.ToString())
    |> Log.info

/// A transaction that is not in a block: an exception in its validation refuses it. Before, it reached the actor's error handler,
/// which ends the node, so one transaction from a peer could stop it. Not for blocks (BlockConnection calls the validation
/// itself), and not when the node is out of memory: that says nothing about the transaction.
let private refuseOnException (validate: unit -> Result<'a, ValidationError>) : Result<'a, ValidationError> =
    try validate ()
    with
    | :? System.OutOfMemoryException -> reraise ()
    | ex ->
        eventX "A transaction's validation failed with an exception, it is refused: {error}"
        >> setField "error" (ex.ToString())
        |> Log.warning
        GeneralError "validation failed"

/// How many times an orphan was run again (validateOrphanTransaction), for tests and measurements.
let mutable orphansRun = 0L

let private validateOrphanTransaction chainParams session contractPath blockNumber timestamp shouldPublish state ex =
    orphansRun <- orphansRun + 1L
    effectsWriter
        {
            match refuseOnException (fun () ->
                    TransactionValidation.validateInContext chainParams (getUTXO session) contractPath (blockNumber + 1ul) timestamp
                        state.activeContractSet state.contractCache state.utxoSet (getContractState session) state.contractStates ex) with
            | Ok (_, acs, contractCache, contractStates) ->
                let utxoSet = UtxoSet.handleTransaction (getUTXO session) ex.txHash ex.tx state.utxoSet
                let mempool = MemPool.add ex state.mempool
                if shouldPublish then
                    do! publish (TransactionAddedToMemPool (ex.txHash, ex.tx))

                logEventWithHash "Orphan transaction {hash} added to mempool" ex.txHash 

                let orphanPool = OrphanPool.remove ex.txHash state.orphanPool
                return {
                    state with
                        activeContractSet = acs
                        mempool = mempool
                        utxoSet = utxoSet
                        orphanPool = orphanPool
                        contractCache = contractCache
                        contractStates = contractStates
                    }
            | Error Orphan
            | Error ContractNotActive ->
                // transaction is still orphan, nothing to do
                return state
            | Error BadContract ->

                logEventWithHash "Previously orphaned transaction {hash} failed to activate its contract" ex.txHash

                let orphanPool = OrphanPool.remove ex.txHash state.orphanPool
                return {state with orphanPool = orphanPool}
            | Error error ->
                logEventWithHashAndError "Orphan transaction {hash} failed validation: {error}" ex.txHash error

                let orphanPool = OrphanPool.remove ex.txHash state.orphanPool
                return {state with orphanPool = orphanPool}
        }

/// Every orphan run again, until the pool does not change. A loop, not a recursion: a chain of orphans took one level of the
/// stack for each round.
let validateOrphanTransactions chainParams session contractPath blockNumber timestamp shouldPublish (state: MemoryState) : EffectsWriter<MemoryState> =
    let mutable state = state
    let mutable effects = []        // the rounds' effects, the last first
    let mutable again = true
    while again do
        let round, state' =
            OrphanPool.foldWriter (validateOrphanTransaction chainParams session contractPath blockNumber timestamp shouldPublish) state state.orphanPool
            |> Writer.unwrap
        effects <- round :: effects
        again <- state'.orphanPool <> state.orphanPool
        state <- state'
    Writer.Writer (List.concat (List.rev effects), state)

/// After a transaction entered the mempool: the orphans it can make valid, and theirs in turn. Before, every accepted
/// transaction ran every orphan again until none changed (validateOrphanTransactions), so a pool of junk orphans cost a
/// validation each per transaction accepted. An orphan waits for an unknown input (only its parent's arrival gives it) or
/// an inactive contract (only an activation, a transaction with a contract, gives it: then all of them run, as before);
/// after a block every orphan runs again, as before (BlockHandler). Not consensus: which transactions the mempool holds.
/// A loop over the transactions still to follow, not a recursion: a chain of orphans, each spending the one before, took a few
/// frames of the stack for each link, and a stack overflow ends the node.
let validateOrphansAfter chainParams session contractPath blockNumber timestamp shouldPublish (ex: TransactionExtended) (state: MemoryState) : EffectsWriter<MemoryState> =
    let mutable state = state
    let mutable effects = []        // the last first
    let mutable accepted = [ ex ]
    while not (List.isEmpty accepted) do
        let ex : TransactionExtended = List.head accepted
        accepted <- List.tail accepted
        if Option.isSome ex.tx.contract then
            let written, state' = validateOrphanTransactions chainParams session contractPath blockNumber timestamp shouldPublish state |> Writer.unwrap
            effects <- written :: effects
            state <- state'
        else
            let children = OrphanPool.childrenOf ex.txHash state.orphanPool
            for child in children do
                let written, state' = validateOrphanTransaction chainParams session contractPath blockNumber timestamp shouldPublish state child |> Writer.unwrap
                effects <- written :: effects
                state <- state'
            let mempool = state.mempool
            accepted <- List.filter (fun (child: TransactionExtended) -> MemPool.containsTransaction child.txHash mempool) children @ accepted
    Writer.Writer (List.concat (List.rev effects), state)

let validateInputs chainParams session contractPath blockNumber timestamp ex state shouldPublishEvents =
    effectsWriter
        {
            match refuseOnException (fun () ->
                    TransactionValidation.validateInContext chainParams (getUTXO session) contractPath (blockNumber + 1ul) timestamp
                        state.activeContractSet state.contractCache state.utxoSet (getContractState session) state.contractStates ex) with
            | Error Orphan ->
                let orphanPool = OrphanPool.add ex state.orphanPool

                logEventWithHash "Transaction {hash} is an orphan. Adding to orphan pool." ex.txHash

                return {state with orphanPool = orphanPool}
            | Error ContractNotActive ->
                let orphanPool = OrphanPool.add ex state.orphanPool

                logEventWithHash "Transaction {hash} tried to run an inactive contract. Adding to orphan pool." ex.txHash

                return {state with orphanPool = orphanPool}
            | Error BadContract ->
                logEventWithHash "Transaction {hash} failed to activate its contract" ex.txHash
                
                let state = {
                    state with
                        invalidTxHashes = Set.add ex.txHash state.invalidTxHashes
                    }

                return state
            | Error error ->
                logEventWithHashAndError "Transaction {hash} failed inputs validation: {error}" ex.txHash error

                return state
            | Ok (_, acs, contractCache, contractStates) ->
                let utxoSet = UtxoSet.handleTransaction (getUTXO session) ex.txHash ex.tx state.utxoSet
                let mempool = MemPool.add ex state.mempool

                if shouldPublishEvents then
                    do! publish (TransactionAddedToMemPool (ex.txHash,ex.tx))

                logEventWithHash "Transaction {hash} added to mempool" ex.txHash

                let state = {
                    state with
                        activeContractSet = acs
                        mempool = mempool
                        utxoSet = utxoSet
                        contractCache = contractCache
                        contractStates = contractStates
                    }

                return! validateOrphansAfter chainParams session contractPath blockNumber timestamp shouldPublishEvents ex state
        }

let validateTransaction chainParams session contractPath blockNumber timestamp ex (state:State) =
    effectsWriter {        
        if MemPool.containsTransaction ex.txHash state.memoryState.mempool ||
           OrphanPool.containsTransaction ex.txHash state.memoryState.orphanPool ||
           TransactionRepository.isPartOfMainChain session ex.txHash then
            return state.memoryState
        else
            match refuseOnException (fun () -> TransactionValidation.validateBasic ex.tx) with
            | Error error ->
                
                logEventWithHashAndError "Transaction {hash} failed basic validation: {error}" ex.txHash error

                return state.memoryState
            | Ok _ ->
                /// we publish if the local height is equal to the IBD peer's height
                let shouldPublish =
                    InitialBlockDownload.getPeerHeader state.initialBlockDownload
                    |> Option.map (fun bh -> bh.blockNumber = state.headers)
                    |> Option.defaultValue true
                return! validateInputs chainParams session contractPath blockNumber timestamp ex state.memoryState shouldPublish
    }

let executeContract session txSkeleton timestamp contractId command sender messageBody state commitToState =
    let isInTxSkeleton (txSkeleton:TxSkeleton.T) (outpoint,_)  =
        List.exists (fun input ->
            match input with
            | TxSkeleton.Mint _ -> false
            | TxSkeleton.PointedOutput (outpoint',_) -> outpoint' = outpoint) txSkeleton.pInputs

    let rec run (txSkeleton:TxSkeleton.T) (contractId:ContractId) command sender messageBody witnesses totalCost (contractStates:ContractStates.T) =
        match ActiveContractSet.tryFind contractId state.memoryState.activeContractSet with
        | Some contract ->
            let contractWallet =
                ContractUtxoRepository.getContractUtxo session contractId state.memoryState.utxoSet
                |> List.reject (isInTxSkeleton txSkeleton)

            let contractContext : ContractContext =
                {
                    blockNumber = state.tipState.tip.header.blockNumber + 1ul
                    timestamp = timestamp
                }

            let contractState =
                ContractStates.tryGetState (getContractState session) contract.contractId contractStates

            let stateCommitment =
                if commitToState then
                    match contractState with
                    | Some data ->
                        Serialization.Data.serialize data
                        |> Hash.compute
                        |> State
                    | None -> NoState
                else
                    NotCommitted

            contractState
            |> Contract.run contract txSkeleton contractContext command sender messageBody contractWallet
            >>= (fun (tx, message, updatedState) ->

                TxSkeleton.checkPrefix txSkeleton tx
                >>= (fun finalTxSkeleton ->
                    let contractStates, contractState =
                        match updatedState with
                        | stateUpdate.Delete ->
                            ContractStates.delete contract.contractId contractStates, None
                        | stateUpdate.NoChange ->
                            contractStates, contractState
                        | stateUpdate.Update data ->
                            ContractStates.update contract.contractId data contractStates, Some data

                    let witness = TxSkeleton.getContractWitness contract.contractId command messageBody stateCommitment txSkeleton finalTxSkeleton 0L

                    // To commit to the cost we need the real contract wallet
                    let contractWallet = Contract.getContractWallet tx witness

                    Contract.getCost contract txSkeleton contractContext command sender messageBody contractWallet contractState
                    >>= (fun cost ->
                        let totalCost = cost + totalCost
    
                        // We can now commit to the cost, so lets alter it with the real cost
                        let witness = {witness with cost = uint64 cost}
    
                        let witnesses = List.add (ContractWitness witness) witnesses
    
                        match message with
                        | Some {recipient=recipient; command=command; body=messageBody} ->
                            run finalTxSkeleton recipient command (ContractSender contract.contractId) messageBody witnesses totalCost contractStates
                        | None ->
                            Ok (finalTxSkeleton, witnesses, totalCost))
                )
            )
        | _ -> Error "Contract not active"

    let sender =
        match sender with
        | Some publicKey -> PKSender publicKey
        | None -> Anonymous

    run txSkeleton contractId command sender messageBody [] 0L state.memoryState.contractStates
    <@> (fun (finalTxSkeleton, witnesses, totalCost) ->
        eventX "Running contract chain with cost: {totalCost}"
        >> setField "totalCost" totalCost
        |> Log.info

        Transaction.fromTxSkeleton finalTxSkeleton
        |> Transaction.pushWitnesses witnesses
    )
