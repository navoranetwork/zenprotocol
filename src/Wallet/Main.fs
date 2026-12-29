module Wallet.Main

open DataAccess
open Infrastructure
open Messaging.Services
open Messaging.Events
open ServiceBus.Agent
open Consensus
open Types
open Account
open Crypto
open Messaging.Services.Wallet
open Result
open System
open Infrastructure.LogEvent
open Wallet

type AccountStatus =
    | Exist of View.T
    | NoAccount

// ---- Activating the CGP contract for the payout (docs/CGP-PAYOUT.md) ----
// The payout block needs the CGP contract to be active, and on mainnet it is usually not: it is activated only for the
// payouts that need it. If it is not active, no payout can be made and every block at that height is refused until someone
// activates it. Off by default. With ZEN_CGP_KEEP_ACTIVE=on, and this wallet's password in ZEN_CGP_WALLET_PASSWORD (set by the
// operator in the node's environment, never in a file), the wallet looks at every block from 95 blocks before the payout block
// (ZEN_CGP_LEAD_BLOCKS: a stand-by node takes a smaller number, and finds the contract active when the first one worked), and
// only when that payout has a winner:
//   - the contract not active: it activates it with its code, from ZEN_CGP_CODE_FILE (default contract-tool/cgp-contract.fst),
//     checked to hash to the CGP contract's id, until a few blocks after the payout block;
//   - active, but expiring before the payout block: it extends it until a few blocks after the payout block (an extension
//     works only while the contract is active);
//   - active through the payout block: nothing.
// Once per payout block when it worked, again at the next block when it did not; paid from this wallet's ZP. The node itself
// still creates and relays the payout (Blockchain/Handler.fs).
let private cgpKeepActive = Environment.GetEnvironmentVariable "ZEN_CGP_KEEP_ACTIVE" = "on"
let cgpLeadBlocks =
    match UInt32.TryParse (Environment.GetEnvironmentVariable "ZEN_CGP_LEAD_BLOCKS") with
    | true, n when n >= 5ul && n <= 95ul -> n
    | _ -> 95ul
// the F* resource limit the contract's proofs need: with the wallet's default (2,723,280) its verification fails ("record hints").
// The limit used for its activation on mainnet on 2026-12-23.
let cgpRlimit = 30_000_000ul
// how many blocks past the payout block the contract stays active
let cgpBlocksAfterPayout = 5ul
// only blocks made in the last two hours: blocks connected while the node catches up are old news, not a payout to prepare
let private cgpRecentMs = 2UL * 60UL * 60UL * 1000UL
let mutable private cgpDoneFor = 0ul
// the block at which a transaction was last sent, and how many blocks to wait for it before another is made: done only once the
// contract is seen active, not when a transaction was sent (it may be refused)
let mutable private cgpSentAt = 0ul
let private cgpWaitBlocks = 6ul

/// The payout block to prepare at block `now`: the interval's own, when it is at most `lead` blocks ahead and a transaction
/// sent now can still be mined before it.
let cgpPayoutToPrepare (chainParams: Chain.ChainParameters) (lead: uint32) (now: uint32) =
    if now = 0ul then None else
    let payoutBlock = (now / chainParams.intervalLength) * chainParams.intervalLength + chainParams.coinbaseMaturity
    if payoutBlock > now + 1ul && payoutBlock - now <= lead then Some payoutBlock else None

type CgpAction =
    | NoAction
    | Activate of blocks: uint32
    | Extend of blocks: uint32

/// What the CGP contract needs at block `now` so that it is active at the payout block and a few blocks
/// after. Activation at block n for b blocks: expiry n + b - 1; an extension by b moves the expiry by b - 1
/// (TransactionValidation). A contract is removed at its expiry block, so it must be active up to target = payout + after.
let cgpActionFor (now: uint32) (payoutBlock: uint32) (expiry: uint32 option) =
    let target = payoutBlock + cgpBlocksAfterPayout
    match expiry with
    | None -> Activate (target - now + 2ul)          // mined at now + 1 at the earliest; one block to spare
    | Some e when e > target -> NoAction
    | Some e -> Extend (target - e + 2ul)

let private cgpCode (chainParams: Chain.ChainParameters) =
    let file =
        match Environment.GetEnvironmentVariable "ZEN_CGP_CODE_FILE" with
        | null | "" -> IO.Path.Combine(Platform.workingDirectory, "contract-tool", "cgp-contract.fst")
        | f -> f
    if not (IO.File.Exists file) then Error (sprintf "no CGP contract code at %s (ZEN_CGP_CODE_FILE)" file) else
    let code = IO.File.ReadAllText file
    if Consensus.Contract.makeContractId Version0 code = chainParams.cgpContractId then Ok code
    else Error (sprintf "%s is not the CGP contract's code (it does not hash to its id)" file)

let private keepCgpActive (chainParams:Chain.ChainParameters) client dataAccess session view (block:Block) =
    let now = block.header.blockNumber
    let recent = block.header.timestamp + cgpRecentMs >= Timestamp.now ()
    match (if cgpKeepActive && recent then cgpPayoutToPrepare chainParams cgpLeadBlocks now else None) with
    | None -> ()
    | Some payoutBlock when payoutBlock = cgpDoneFor -> ()
    | Some _ when cgpSentAt > 0ul && now >= cgpSentAt && now < cgpSentAt + cgpWaitBlocks -> ()
    | Some payoutBlock ->
        // the winner of the vote this payout block pays. Not GetCGP: until the payout block itself it answers with the previous
        // interval's result
        match Blockchain.getWinner client |> Option.bind (fun winner -> winner.payout) with
        | None -> ()     // no winner: nothing to pay, nothing to activate
        | Some _ ->
            let active = Blockchain.getActiveContract client chainParams.cgpContractId
            let log (tx: Result<Transaction, string>) (what: string) =
                match tx with
                | Ok tx ->
                    // as publishTx below (defined after this): sent to the node, which validates and relays it
                    let ex = Transaction.toExtended tx |> Serialization.TransactionExtended.serialize |> Serialization.TransactionExtended.deserialize |> Option.get
                    View.addMempoolTransaction dataAccess session ex.txHash tx view |> ignore
                    Blockchain.validateTransaction client ex
                    cgpSentAt <- now
                    eventX "CGP contract: {what} for the payout block {payoutBlock}"
                    >> setField "what" what >> setField "payoutBlock" payoutBlock
                    |> Log.warning
                | Error error ->
                    eventX "CGP contract: could not {what} for the payout block {payoutBlock}: {error}"
                    >> setField "what" what >> setField "payoutBlock" payoutBlock >> setField "error" error
                    |> Log.error
            match cgpActionFor now payoutBlock (active |> Option.map (fun c -> c.expiry)) with
            | NoAction ->
                eventX "CGP contract: active past the payout block {payoutBlock}, nothing to do"
                >> setField "payoutBlock" payoutBlock |> Log.info
                cgpDoneFor <- payoutBlock
            | action ->
                match Environment.GetEnvironmentVariable "ZEN_CGP_WALLET_PASSWORD" with
                | null | "" ->
                    eventX "ZEN_CGP_KEEP_ACTIVE is on but ZEN_CGP_WALLET_PASSWORD is not set: the CGP contract is not activated"
                    |> Log.error
                | password ->
                    match action with
                    | Activate blocks ->
                        let tx = cgpCode chainParams |> Result.bind (fun code -> TransactionCreator.createActivateContractTransaction chainParams dataAccess session view password code blocks (Some cgpRlimit))
                        log tx (sprintf "activate it for %d blocks" blocks)
                    | Extend blocks ->
                        let tx = TransactionCreator.createExtendContractTransaction dataAccess session view (Blockchain.getActiveContract client) chainParams password chainParams.cgpContractId blocks
                        log tx (sprintf "extend it by %d blocks" blocks)
                    | NoAction -> ()

let private sync dataAccess session client =
    match Blockchain.getTip client with
    | Some (tipBlockHash,tipHeader) ->
        let blocksFrom (from: int) =
            Blockchain.getAllBlocks client from
            |> Map.map (fun _ b -> Serialization.Block.deserialize b |> Option.get) //this is sent over the messaging bus so we can be sure about the existences

        match Account.tryGet dataAccess session with
        | Some _ ->
            // also when the numbers are equal: the wallet may be on another block at the same height
            if Account.syncWithChain dataAccess session tipBlockHash tipHeader blocksFrom then
                eventX "Wallet tip was on no chain of this node (stopped during a reorganization?): synced again from genesis"
                |> Log.warning
        | None ->
            if tipHeader.blockNumber <> 0ul then
                blocksFrom 0 |> Account.sync dataAccess session tipBlockHash tipHeader

        eventX "Account synced to block #{blockNumber} {blockHash}"
        >> setField "blockNumber" tipHeader.blockNumber
        >> setField "blockHash" (Hash.toString tipBlockHash)
        |> Log.info

        Blockchain.getMempool client
        |> View.fromMempool dataAccess session
        |> Exist

    | None -> Exist View.empty

let eventHandler chain client event dataAccess session accountStatus =
    match accountStatus with
    | Exist view ->
        // a block event that does not fit the account's tip (a gap, another chain) syncs to the blockchain's tip instead of
        // throwing: an exception here stopped the node (the AddressDB did so in a fresh sync of 2026-11-08;
        // Account.addBlock already skips a block it holds)
        let resync (block: Block) =
            eventX "Wallet: block #{blockNumber} does not fit the account's tip; syncing to the blockchain's tip"
            >> setField "blockNumber" block.header.blockNumber
            |> Log.warning
            sync dataAccess session client
        let account () = DataAccess.Account.get dataAccess session
        match event with
        | TransactionAddedToMemPool (txHash,tx) ->
            let view = View.addMempoolTransaction dataAccess session txHash tx view

            Exist view
        | BlockAdded (blockHash,block) ->
            let account = account ()
            if account.blockHash <> blockHash && block.header.blockNumber >= account.blockNumber && account.blockHash <> block.header.parent then
                resync block
            else
            Account.addBlock dataAccess session blockHash block

            // not at each block while the node syncs: the request waits for the blockchain, and the next events wait here meanwhile
            let view =
                if Messaging.Services.AddressDB.isFollowing block.header.blockNumber then
                    Blockchain.getMempool client
                    |> View.fromMempool dataAccess session
                else View.empty

            keepCgpActive (Consensus.Chain.getChainParameters chain) client dataAccess session view block

            Exist view

        | BlockRemoved (blockHash,block) ->
            let account = account ()
            // Account.undoBlock skips a block already undone (its parent is the tip, or it is above the tip)
            if account.blockHash <> blockHash && account.blockHash <> block.header.parent && block.header.blockNumber <= account.blockNumber then
                resync block
            else
            Account.undoBlock dataAccess session blockHash block

            Exist View.empty

        | _ -> accountStatus
    | accountStatus -> accountStatus

let commandHandler client command dataAccess session accountStatus =
    match accountStatus with
    | NoAccount ->
        eventX "Could not handle {command} - no account"
        >> setField "command" (command.ToString())
        |> Log.info

        accountStatus
    | Exist _ ->
        match command with
        | Resync ->
            Account.reset dataAccess session
            sync dataAccess session client
        | RestoreNewAddresses maxIndex ->
            Account.restoreNewAddresses dataAccess session maxIndex
            Account.reset dataAccess session
            sync dataAccess session client

let private reply<'a> (requestId:RequestId) (value : Result<'a,string>) =
    requestId.reply value

let publishTx dataAccess session client view publish tx =
    match tx with
    | Ok tx ->
        if publish then
            //hack as the F# wallet will be deprecated
            let ex = Transaction.toExtended tx |> Serialization.TransactionExtended.serialize |> Serialization.TransactionExtended.deserialize |> Option.get
            
            let view = View.addMempoolTransaction dataAccess session ex.txHash tx view
            Blockchain.validateTransaction client ex

            Exist view
        else
            Exist view
    | _ -> Exist view

let requestHandler chain client (requestId:RequestId) request dataAccess session accountStatus =
    match accountStatus with
    | NoAccount ->
        let error = Error "no account"

        match request with
        | AccountExists ->
            Ok false
            |> reply<bool> requestId

            accountStatus
        | ImportSeed (words, password) ->
            let tipHash, tipBlockNumber =
                match Blockchain.getTip client with
                | Some (blockHash,header) -> blockHash, header.blockNumber
                | None -> Hash.zero, 0ul

            match Account.import dataAccess session words password tipHash tipBlockNumber with
            | Ok () ->
                eventX "Account imported"
                |> Log.info

                reply<unit> requestId (Ok ())

                Blockchain.getMempool client
                |> View.fromMempool dataAccess session
                |> Exist

            | Error error ->
                reply<unit> requestId (Error error)
                NoAccount

        | ImportZenPublicKey b58 ->
            match ExtendedKey.fromString chain b58 with
            | Error error ->
                reply<unit> requestId (Error error)
                NoAccount
            | Ok publicKey ->
                let tipHash, tipBlockNumber =
                    match Blockchain.getTip client with
                    | Some (blockHash,header) -> blockHash, header.blockNumber
                    | None -> Hash.zero, 0ul

                match Account.fromZenPublicKey dataAccess session tipHash tipBlockNumber publicKey with
                | Error error ->
                    reply<unit> requestId (Error error)
                    NoAccount
                | Ok () ->
                    eventX "Account imported from zen public key"
                    |> Log.info

                    reply<unit> requestId (Ok ())

                    Blockchain.getMempool client
                    |> View.fromMempool dataAccess session
                    |> Exist
        | GetBalance ->
            error
            |> reply<BalanceResponse> requestId
            NoAccount
        | GetAddressPKHash ->
            error
            |> reply<Hash.Hash> requestId
            NoAccount
        | GetAddress ->
            error
            |> reply<string> requestId
            NoAccount
        | GetTransactionCount ->
            error
            |> reply<int> requestId
            NoAccount
        | GetTransactions _ ->
            error
            |> reply<TransactionsResponse> requestId
            NoAccount
        | Send _ ->
            error
            |> reply<Transaction> requestId
            NoAccount
        | ActivateContract _ ->
            error
            |> reply<ActivateContractResponse> requestId
            NoAccount
        | ExtendContract _ ->
            error
            |> reply<Transaction> requestId
            NoAccount
        | ExecuteContract _ ->
            error
            |> reply<Transaction> requestId
            NoAccount
        | ExecuteCGP _ ->
            error
            |> reply<Transaction> requestId
            NoAccount
        | GetPublicKey _ ->
            error
            |> reply<PublicKey> requestId
            NoAccount
        | Sign _ ->
            error
            |> reply<Crypto.Signature> requestId
            NoAccount
        | CheckPassword _ ->
            error
            |> reply<bool> requestId
            NoAccount
        | ChangePassword _ ->
            error
            |> reply<bool> requestId
            NoAccount
        | GetMnemonicPhrase _ ->
            error
            |> reply<string> requestId
            NoAccount
        | ImportWatchOnlyAddress _ ->
            error
            |> reply<unit> requestId
            NoAccount
        | GetReceivedByAddress _ ->
            error
            |> reply<Map<(string*Asset),uint64>> requestId
            NoAccount
        | GetNewAddress _ ->
            error
            |> reply<string * int> requestId
            NoAccount
        | GetAddressOutputs _ ->
            error
            |> reply<List<(Outpoint*Spend*uint32*bool)>> requestId
            NoAccount
        | GetAddressBalance _ ->
            error
            |> reply<Map<Asset, uint64>> requestId
            NoAccount
        | ExportZenPublicKey ->
            error
            |> reply<string> requestId
            NoAccount
        | RemoveAccount _ ->
            error
            |> reply<unit> requestId
            NoAccount
        | RawTransactionCreate _
        | RawTransactionSign _ ->
            error
            |> reply<RawTransaction> requestId
            NoAccount
        | GetKeys _ ->
            error
            |> reply<Map<PublicKey, string>> requestId
            NoAccount
        | GetUtxo ->
            error
            |> reply<List<PointedOutput>> requestId
            NoAccount
    | Exist view ->
        let chainParams = Consensus.Chain.getChainParameters chain
        match request with
        | GetBalance ->
            // TODO: add confirmations to request
            Account.getBalance dataAccess session view 0ul
            |> Ok
            |> reply<BalanceResponse> requestId
            accountStatus

        | GetAddressPKHash ->
            Account.getPKHash dataAccess session
            |> Ok
            |> reply<Hash.Hash> requestId

            accountStatus
        | GetAddress ->
            Account.getAddress dataAccess session chain
            |> Ok
            |> reply<string> requestId

            accountStatus
        | GetTransactionCount ->
            Account.getTransactionCount dataAccess session view
            |> Ok
            |> reply<int> requestId
            
            accountStatus
            
        | GetTransactions (skip, take) ->
            Account.getHistory dataAccess session view skip take
            |> Ok
            |> reply<TransactionsResponse> requestId

            accountStatus
        | ImportZenPublicKey _
        | ImportSeed (_, _) ->
            Error "account already exist"
            |> reply<unit> requestId

            accountStatus
        | Send (publish, outputs, password) ->
            let tx =
                outputs
                |> List.map (fun (lock, spend) -> { lock = lock ; spend = spend })
                |> TransactionCreator.createTransaction chainParams dataAccess session view password

            reply<Transaction> requestId tx
            publishTx dataAccess session client view publish tx
        | RawTransactionCreate outputs ->
            outputs
            |> List.map (fun (hash, spend) -> { lock = PK hash; spend = spend })
            |> TransactionCreator.createRawTransaction chainParams dataAccess session view None
            |> reply<RawTransaction> requestId
            accountStatus
        | RawTransactionSign (raw,password) ->
            let raw = TransactionCreator.signRawTransaction dataAccess session password raw

            reply<RawTransaction> requestId raw
            accountStatus
        | ActivateContract (publish, code, numberOfBlocks, rlimit, password) ->
                let tx =
                    TransactionCreator.createActivateContractTransaction chainParams dataAccess session view password code numberOfBlocks rlimit
                    <@> fun tx -> tx, Consensus.Contract.makeContractId Version0 code
                reply<ActivateContractResponse> requestId tx
                publishTx dataAccess session client view publish (Result.map fst tx)
        | ExtendContract (publish, contractId, numberOfBlocks, password) ->
            let tx = TransactionCreator.createExtendContractTransaction dataAccess session view (Blockchain.getActiveContract client) chainParams password contractId numberOfBlocks

            reply<Transaction> requestId tx
            publishTx dataAccess session client view publish tx
        | ExecuteCGP (publish, password) ->
            let cgp = Blockchain.getCgp client
            let tx = TransactionCreator.createExecuteCGP chainParams dataAccess session view (Blockchain.executeContract client) password cgp
            reply<Transaction> requestId tx
            publishTx dataAccess session client view publish tx
        | ExecuteContract (publish, contractId, command, data, provideReturnAddress, sign, spends, password) ->
            let tx = TransactionCreator.createExecuteContractTransaction chainParams dataAccess session view (Blockchain.executeContract client) password contractId command data provideReturnAddress sign spends
            reply<Transaction> requestId tx
            publishTx dataAccess session client view publish tx
        | AccountExists ->
            Ok true
            |> reply<bool> requestId

            accountStatus
        | GetPublicKey (path, password) ->
            Account.getPublicKey dataAccess session password path
            |> reply<PublicKey> requestId

            accountStatus
        | Sign (message, path, password) ->
            Account.sign dataAccess session password path message
            |> reply<Crypto.Signature> requestId

            accountStatus
        | CheckPassword password ->
            match Account.checkPassword dataAccess session password with
            | Ok _ -> Ok true
            | Error error when error = Security.BadPassword -> Ok false
            | Error error -> Error error
            |> reply<bool> requestId

            accountStatus
        | GetMnemonicPhrase password ->
           Account.getMnemonicPhrase dataAccess session password
           |> reply<string> requestId

           accountStatus
           
        | ChangePassword (oldPass, newPass) ->
            Account.changeSecure dataAccess session (oldPass, newPass)
            |> reply<unit> requestId
            
            accountStatus
            

        | ImportWatchOnlyAddress address ->
            Account.importWatchOnlyAddress dataAccess session chain address
            |> reply<unit> requestId

            accountStatus
        | GetNewAddress ->
            Account.getNewAddress dataAccess session chain
            |> reply<string * int> requestId

            accountStatus
        | GetReceivedByAddress confirmations ->
            Account.getReceived dataAccess session view chain confirmations
            |> Ok
            |> reply<Map<(string*Asset),uint64>> requestId

            accountStatus

        | GetAddressOutputs address ->
            Account.getAddressOutputs dataAccess session view chain address
            |> reply<List<(Outpoint*Spend*uint32*bool)>> requestId

            accountStatus
        | GetAddressBalance (address,confirmations) ->
            Account.getAddressBalance dataAccess session view chain address confirmations
            |> reply<Map<Asset, uint64>> requestId

            accountStatus
        | ExportZenPublicKey ->
            Account.getZenExtendedPublicKey dataAccess session
            |> ExtendedKey.toString chain
            |> Ok
            |> reply<string> requestId

            accountStatus
        | RemoveAccount password ->
            match Account.checkPassword dataAccess session password with
            | Ok _ ->
                Account.delete dataAccess session

                Ok ()
                |> reply<unit> requestId

                NoAccount
            | Error error ->
                Error error
                |> reply<unit> requestId

                accountStatus
        | GetKeys password ->
            Account.getKeys dataAccess session password
            |> reply<Map<PublicKey, string>> requestId

            accountStatus
        | GetUtxo ->
            Account.getUtxo dataAccess session view
            |> reply<List<PointedOutput>> requestId

            accountStatus

type Wipe =
    | Full
    | Reset
    | NoWipe

let main dataPath busName chain (isRunning: bool) (wipe:Wipe) =
    let dataPath = Platform.combine dataPath "walletdb"

    if wipe = Full then
        eventX "Wiping wallet database"
        |> Log.info
        if System.IO.Directory.Exists dataPath then
                System.IO.Directory.Delete (dataPath,true)

    Actor.create<Command,Request,Event, AccountStatus> busName serviceName (fun _ sbObservable ebObservable ->
        let databaseContext = DataAccess.createContext dataPath
        let dataAccess = DataAccess.init databaseContext

        let client = ServiceBus.Client.create busName
        let accountStatus =
            use session = DatabaseContext.createSession databaseContext

            let account = DataAccess.Account.tryGet dataAccess session

            let accountStatus =
                if isRunning then
                    match wipe, account with
                    | Reset, Some _  ->
                        eventX "Resetting account"
                        |> Log.info

                        Account.reset dataAccess session
                        sync dataAccess session client
                    | NoWipe, Some _ ->
                        eventX "Syncing account..."
                        |> Log.info

                        sync dataAccess session client
                    | _, _ ->
                        NoAccount
                else
                    NoAccount

            Session.commit session

            accountStatus

        let sbObservable =
            sbObservable
            |> Observable.map (fun message ->
                match message with
                | ServiceBus.Agent.Command c -> commandHandler client c
                | ServiceBus.Agent.Request (requestId, r) -> requestHandler chain client requestId r)

        let ebObservable =
            ebObservable
            |> Observable.map (eventHandler chain client)

        let observable =
            Observable.merge sbObservable ebObservable
            |> Observable.scan (fun account handler ->
                use session = DatabaseContext.createSession databaseContext
                let accountStatus = handler dataAccess session account

                Session.commit session
                accountStatus) accountStatus

        Disposables.fromFunction (fun () ->
            DataAccess.dispose dataAccess
            Disposables.dispose databaseContext), observable
    )


