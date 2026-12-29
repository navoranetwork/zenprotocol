module AddressDB.Main

open Blockchain
open DataAccess
open Infrastructure
open Messaging.Services
open Messaging.Events
open ServiceBus.Agent
open Consensus
open Types
open Crypto
open Messaging.Services.AddressDB
open Result
open Infrastructure.LogEvent

type ActorStatus =
    | Running of View.T
    | Stop

/// Removes the index's blocks that are not on the node's main chain: the node stopped after the blockchain saved a reorganization
/// and before its events were handled here. The sync then looked for a block it was not given and threw, at every start.
let private rewind dataAccess session client =
    let rec loop () =
        let tip = DataAccess.Tip.tryGet dataAccess session |> Option.defaultValue Repository.empty
        if tip.blockNumber > 0ul && Option.isNone (Blockchain.getBlock client true tip.blockHash) then
            match Blockchain.getBlock client false tip.blockHash with
            | Some block ->
                Repository.undoBlock dataAccess session block
                loop ()
            | None ->
                eventX "AddressDB: its block #{blockNumber} is not in the blockchain's database: built again from genesis"
                >> setField "blockNumber" tip.blockNumber
                |> Log.warning
                Repository.reset dataAccess session
    loop ()

type private Pull =
    | Added     // a full batch: there is more
    | AtTip
    | Rewound   // the index was on another chain: blocks were undone, or the node's chain is shorter for a moment

/// How the index catches up: it takes one batch of the main chain's blocks from the node and saves it in one commit. The first build,
/// a long absence and the node's own sync all go this way. The whole chain at once (GetAllBlocks) does not fit in memory, nor do
/// 5,000 of mainnet's early blocks in a 2 GB node that syncs. One batch per call, so its blocks are garbage once it is committed.
///
/// While the node syncs, the index used to take each block from its event instead. It added 3 blocks a second where the node connected
/// 30, because it asked for the mempool after each one and waited behind the node's other work; the events, whole blocks, queued
/// without a limit (2026-12-27, a full sync in 2 GB: 31,640 blocks behind at block 40,000, then out of memory).
let private pull databaseContext dataAccess client =
    let batch = 500
    match Blockchain.getTip client with
    | None -> AtTip
    | Some (tipHash, tipHeader) ->
        let account =
            use session = DatabaseContext.createSession databaseContext
            DataAccess.Tip.tryGet dataAccess session
            |> Option.defaultValue Repository.empty
        if account.blockHash = tipHash then AtTip
        else
            let blocks =
                Blockchain.getMainBlocks client (int account.blockNumber) batch
                |> List.map (fun b -> Serialization.Block.deserialize b |> Option.get)
            match blocks with
            | first :: _ when first.header.parent = account.blockHash ->
                use session = DatabaseContext.createSession databaseContext
                blocks |> List.iter (Repository.addBlock dataAccess session)
                Session.commit session
                eventX "AddressDB catch-up at block #{blockNumber} of #{tip}"
                >> setField "blockNumber" (account.blockNumber + uint32 (List.length blocks))
                >> setField "tip" tipHeader.blockNumber
                |> Log.info
                if List.length blocks = batch then Added else AtTip
            | _ ->
                use session = DatabaseContext.createSession databaseContext
                rewind dataAccess session client
                Session.commit session
                Rewound

/// At the node's tip: the mempool's transactions join the view
let private atTip databaseContext dataAccess client =
    use session = DatabaseContext.createSession databaseContext
    let tip = DataAccess.Tip.tryGet dataAccess session |> Option.defaultValue Repository.empty
    eventX "AddressDB synced to block #{blockNumber} {blockHash}"
    >> setField "blockNumber" tip.blockNumber
    >> setField "blockHash" (Hash.toString tip.blockHash)
    |> Log.info
    let view = Blockchain.getMempool client |> View.fromMempool dataAccess session
    Session.commit session
    view

/// Set when a block event was left for `pull`; only the AddressDB's own thread reads and writes it
type private Behind = { mutable behind: bool }

/// Called by a timer: one batch at a time while the index is behind, so requests and events are handled in between. The API is told
/// that the index is not ready when more than a batch is missing: a balance of an old block would look like today's.
let private tick databaseContext dataAccess client (state: Behind) status =
    match status with
    | Running _ when state.behind ->
        match pull databaseContext dataAccess client with
        | Added ->
            Messaging.Services.AddressDB.preparing <- true
            Running View.empty
        | Rewound ->
            Running View.empty
        | AtTip ->
            state.behind <- false
            let view = atTip databaseContext dataAccess client
            Messaging.Services.AddressDB.preparing <- false
            Running view
    | status -> status

type private Fit = Fits | Held | Mismatch

/// A block event that does not fit the AddressDB tip: already in it (the events of blocks that `pull` took arrive after it), or a gap or
/// another chain. Before, both threw, and the actor's error handler stopped the node (the lab rehearsal of 2026-11-08). A block already
/// held is skipped (as the wallet does, Account.addBlock); any other mismatch is left for `pull`.
let private fitsTip dataAccess session (block: Block) (adding: bool) =
    let tip = DataAccess.Tip.tryGet dataAccess session |> Option.defaultValue Repository.empty
    if adding then
        if tip.blockHash = block.header.parent then Fits
        elif tip.blockHash = Block.hash block.header || block.header.blockNumber <= tip.blockNumber then Held
        else Mismatch
    elif tip.blockHash = Block.hash block.header then Fits
    else Mismatch

let private eventHandler client (state: Behind) event dataAccess session status =
    match status with
    | Running view ->
        match event with
        | TransactionAddedToMemPool (txHash,tx) ->
            View.addMempoolTransaction dataAccess session txHash tx view |> Running
        | BlockAdded (_,block) ->
            match fitsTip dataAccess session block true with
            | Held -> Running view
            // block by block only when the index follows the node
            | Fits when Messaging.Services.AddressDB.isFollowing block.header.blockNumber ->
                Repository.addBlock dataAccess session block
                Blockchain.getMempool client
                |> View.fromMempool dataAccess session
                |> Running
            | Fits | Mismatch ->
                state.behind <- true
                Running view
        | BlockRemoved (_,block) ->
            match fitsTip dataAccess session block false with
            | Fits ->
                Repository.undoBlock dataAccess session block
                Running View.empty
            | Held | Mismatch ->
                state.behind <- true
                Running view
        | _ ->
            Running view
    | status -> status

/// Builds the index again from genesis (`tick` does the work)
let private rebuild databaseContext dataAccess (state: Behind) status =
    match status with
    | Stop ->
        eventX "Could not resync the AddressDB - not running"
        |> Log.info

        status
    | Running _ ->
        use session = DatabaseContext.createSession databaseContext
        Repository.reset dataAccess session
        Session.commit session
        Messaging.Services.AddressDB.preparing <- true
        state.behind <- true
        Running View.empty

let private reply<'a> (requestId:RequestId) (value : Result<'a,string>) =
    requestId.reply value

let requestHandler chain (requestId:RequestId) request dataAccess session (status: ActorStatus) =
    match status with
    | Stop ->
        let error = Error "AddressDB not running"
        match request with
        | GetBalance _ ->
            error
            |> reply<Wallet.BalanceResponse> requestId
        | GetOutputs _ ->
            error
            |> reply<List<PointedOutput>> requestId
        | GetTransactionCount _ ->
            error      
            |> reply<int> requestId
        | GetTransactions _ ->
            error
            |> reply<TransactionsResponse> requestId
        | GetContractHistory _ ->
            error
            |> reply<ContractHistoryResponse> requestId
        | GetContractAssets _ ->
            error
            |> reply<option<uint32 * string option * string * Zen.Types.Data.data option>> requestId
        | GetContractInfo _ -> 
            error
            |> reply<ContractId * ContractV0> requestId
        | GetContractHistoryByBlockNumber _ ->
            error
            |> reply<ContractHistoryResponse> requestId
        | GetTransactionsByBlockNumber _ ->
            error
            |> reply<TransactionsResponse> requestId
        | GetDiscovery _ ->
            error
            |> reply<TransactionsResponse> requestId
        status
    | Running view ->
        let decodeAddresses = Result.traverseResultM (Wallet.Address.decodeAny chain)
        match request with
        | GetBalance (addresses, blockNumber) ->
            decodeAddresses addresses
            <@> View.getBalance dataAccess session view UnspentOnly blockNumber
            |> reply<Wallet.BalanceResponse> requestId
        | GetOutputs (addresses, mode) ->
            decodeAddresses addresses
            <@> View.getOutputs dataAccess session view mode
            |> reply<List<PointedOutput>> requestId
        | GetTransactionCount (addresses, blockNumber) ->
            decodeAddresses addresses
            <@> View.getTransactionCount dataAccess session view blockNumber
            |> reply<int> requestId
        | GetTransactions (addresses, skip, take) ->
            decodeAddresses addresses
            <@> View.getHistory dataAccess session view skip take
            |> reply<TransactionsResponse> requestId
        | GetContractHistory (contractId, skip, take) ->
            View.getContractHistory dataAccess session view skip take contractId
            |> Ok
            |> reply<ContractHistoryResponse> requestId
        | GetContractAssets asset ->
            View.getContractAsset dataAccess session view asset
            |> Ok
            |> reply<option<uint32 * string option * string * Zen.Types.Data.data option>> requestId
        | GetContractInfo (code, rlimit) ->
            View.getContractInfo rlimit code
            |> reply<ContractId * ContractV0> requestId
        | GetContractHistoryByBlockNumber (contractId, startBlock, endBlock) ->
            View.getContractHistoryByBlockNumber dataAccess session view startBlock endBlock contractId
            |> Ok
            |> reply<ContractHistoryResponse> requestId
        | GetTransactionsByBlockNumber (addresses, startBlock, endBlock) ->
            decodeAddresses addresses
            <@> View.getHistoryByBlockNumber dataAccess session view startBlock endBlock
            |> reply<TransactionsResponse> requestId
        | GetDiscovery addresses ->
            decodeAddresses addresses
            <@> View.discovery dataAccess session view
            |> reply<DiscoveryResponse> requestId
        
        status

type Wipe =
    | Full
    | Reset
    | NoWipe

let main dataPath busName chain (isRunning:bool) (wipe:Wipe) =
    let dataPath = Platform.combine dataPath "addressdb"

    if wipe = Full then
        eventX "Wiping AddressDB database"
        |> Log.info

        if System.IO.Directory.Exists dataPath then
            System.IO.Directory.Delete (dataPath,true)

    Actor.create<Command,Request,Event, ActorStatus> busName serviceName (fun poller sbObservable ebObservable ->
        let databaseContext = DataAccess.createContext dataPath
        let dataAccess = DataAccess.init databaseContext

        let client = ServiceBus.Client.create busName
        if isRunning then
            if wipe = Reset then
                eventX "Resetting AddressDB" |> Log.info
                use session = DatabaseContext.createSession databaseContext
                Repository.reset dataAccess session
                Session.commit session
            else
                use session = DatabaseContext.createSession databaseContext
                if Option.isNone (DataAccess.Tip.tryGet dataAccess session) then
                    eventX "Creating AddressDB" |> Log.info
                    Repository.init dataAccess session
                    Session.commit session
        let state = { behind = false }
        let status =
            if isRunning then
                eventX "Syncing AddressDB"
                |> Log.info
                // batches until the node's tip; what is left (another chain, blocks made meanwhile) is for the timer
                let catchUp () =
                    match pull databaseContext dataAccess client with
                    | Added -> true
                    | AtTip -> false
                    | Rewound ->
                        state.behind <- true
                        false
                while catchUp () do ()
                if state.behind then Running View.empty
                else Running (atTip databaseContext dataAccess client)
            else
                Stop

        Messaging.Services.AddressDB.preparing <- state.behind

        let sbObservable =
            sbObservable
            |> Observable.map (fun message ->
                match message with
                | ServiceBus.Agent.Request (requestId, r) -> Choice1Of2 (requestHandler chain requestId r)
                | ServiceBus.Agent.Command Resync -> Choice2Of2 (rebuild databaseContext dataAccess state)
            )

        let ebObservable =
            ebObservable
            |> Observable.map (eventHandler client state >> Choice1Of2)

        let tickObservable =
            FsNetMQ.Poller.addTimer poller (FsNetMQ.Timer.create 250<FsNetMQ.milliseconds>)
            |> Observable.map (fun _ -> Choice2Of2 (tick databaseContext dataAccess client state))

        let observable =
            Observable.merge sbObservable ebObservable
            |> Observable.merge tickObservable
            |> Observable.scan (fun status handler ->
                match handler with
                // a request or an event, in one session; the others open their own
                | Choice1Of2 handler ->
                    use session = DatabaseContext.createSession databaseContext
                    let status = handler dataAccess session status

                    Session.commit session

                    status
                | Choice2Of2 handler -> handler status
            ) status

        Disposables.fromFunction (fun () ->
            DataAccess.dispose dataAccess
            Disposables.dispose databaseContext), observable
    )
