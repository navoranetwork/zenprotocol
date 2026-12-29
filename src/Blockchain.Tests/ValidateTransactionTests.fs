module Blockchain.Tests.ValidateTransactionTests

// This tests only for ValidateTransaction command
// We don't need to cover the entire outcome of transaction validation
// we have transaction validation tests for that.
// We are checking that all events are raised, tx enter mempool, utxoset or orphan tx list

open NUnit.Framework
open FsUnit
open DataAccess
open Blockchain
open Consensus
open Consensus.Types
open Wallet
open Messaging.Services.Blockchain
open Messaging.Events
open Infrastructure
open Consensus.Tests.ContractTests
open Blockchain.State
open Consensus.Tests

open Consensus.Tests.SampleContract
open TestsInfrastructure.Constraints
open Helper

let chainParams = Chain.getChainParameters Chain.Local
// Helper functions for the tests
let getStringBytes (str : string) = System.Text.Encoding.UTF8.GetBytes str
let createTransaction address amount account =
    match TestWallet.createTransaction chainParams address { asset = Asset.Zen; amount = amount } account with
    | Result.Ok tx -> tx
    | Result.Error error -> failwith error
let getTxOutpoints txHash tx = [ for i in 0 .. List.length tx.outputs - 1 -> {txHash=txHash;index= uint32 i} ]
let areOutpointsInSet session outpoints set =
    Option.isSome
        <| UtxoSet.getUtxos (UtxoSetRepository.get session) outpoints set

// Some default transaction to work with during the tests
let tx =
    let account = createTestAccount()
    createTransaction (publicKeyHash (fst account)) 1UL account
let txHash = Transaction.hash tx
let txOutpoints = getTxOutpoints txHash tx

// Default initial state of mempool and utxoset
let utxoSet = UtxoSet.asDatabase |> UtxoSet.handleTransaction (fun _ -> UtxoSet.NoOutput) rootTxHash rootTx
let mempool = MemPool.empty |> MemPool.add rootTxExtended
let orphanPool = OrphanPool.create()
let acs = ActiveContractSet.empty

let state = {
    memoryState =
        {
            utxoSet = utxoSet
            mempool = mempool
            orphanPool = orphanPool
            activeContractSet = acs
            contractCache = ContractCache.empty
            contractStates = ContractStates.asDatabase
            invalidTxHashes = Set.empty
        }
    tipState =
        {
            tip = ExtendedBlockHeader.empty
            activeContractSet = acs
            ema = EMA.create chainParams
    }
    initialBlockDownload = InitialBlockDownload.Inactive
    headers=0ul
    cgp = CGP.empty
}

[<Test>]
let ``valid transaction raise events and update state``() =
    use databaseContext = DatabaseContext.createTemporary "test"
    use session = DatabaseContext.createSession databaseContext
    let result = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx) session 1UL state

    let events, state' = Writer.unwrap result

    // Checking that the event raised
    events |> should contain (EffectsWriter.EventEffect (TransactionAddedToMemPool (txHash, tx)))

    // Checking only 1 event raised
    events |> should haveLength 1

    // Checking the tx is in the mempool
    MemPool.containsTransaction txHash state'.memoryState.mempool |> should equal true

    // Checking the tx is in the utxoset
    UtxoSet.getUtxos (UtxoSetRepository.get session) txOutpoints state'.memoryState.utxoSet
    |> should equal (Some tx.outputs)

[<Test>]
let ``Invalid tx doesn't raise events or update state``() =
    use databaseContext = DatabaseContext.createTemporary "test"

    use session = DatabaseContext.createSession databaseContext
    let invalidTx = {version=Version0;inputs=[];outputs=[];witnesses=[];contract=None}

    let result = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended invalidTx) session 1UL state

    let events, state' = Writer.unwrap result

    // Checking no events raised
    events |> should haveLength 0

    // Checking the tx is not in the mempool
    MemPool.containsTransaction txHash state'.memoryState.mempool |> should equal false

    // Checking the tx is not in the utxoset
    UtxoSet.getUtxos (UtxoSetRepository.get session) txOutpoints state'.memoryState.utxoSet |> should equal None

    // Orphan should be empty
    OrphanPool.isEmpty state'.memoryState.orphanPool |> should equal true

[<Test>]
let ``tx already in mempool nothing happen`` () =
    use databaseContext = DatabaseContext.createTemporary "test"

    use session = DatabaseContext.createSession databaseContext
    let result = Handler.handleCommand chainParams (ValidateTransaction rootTxExtended) session 1UL state

    let events, state' = Writer.unwrap result

    // Checking no events raised
    events |> should haveLength 0

    // Checking that state didn't change
    state'.memoryState.utxoSet |> should equal utxoSet
    state'.memoryState.mempool |> should equal mempool

[<Test>]
let ``orphan tx added to orphan list``() =
    use databaseContext = DatabaseContext.createTemporary "test"

    use session = DatabaseContext.createSession databaseContext
    let utxoSet = UtxoSet.asDatabase
    let state = {state with memoryState={state.memoryState with utxoSet=utxoSet}}

    let result = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx) session 1UL state

    let events, state' = Writer.unwrap result

    // Checking no events raised
    events |> should haveLength 0

    // Checking the tx is not in the mempool
    MemPool.containsTransaction txHash state'.memoryState.mempool |> should equal false

    // Checking the tx is not in the utxoset
    UtxoSet.getUtxos (UtxoSetRepository.get session) txOutpoints state'.memoryState.utxoSet |> should equal None

    OrphanPool.containsTransaction txHash state'.memoryState.orphanPool |> should equal true

[<Test>]
let ``origin tx hit mempool, orphan tx should be added to mempool``() =
    use databaseContext = DatabaseContext.createTemporary "test"

    use session = DatabaseContext.createSession databaseContext
    let rootAccount = createTestAccount()
    let account1, account1Key = create()
    let account2, _ = create()

    let tx1 = createTransaction (publicKeyHash account1) 1UL rootAccount
    let tx1Hash = Transaction.hash tx1

    let tx2 =
        (TestWallet.addTransaction tx1Hash tx1 account1, account1Key)
        |> createTransaction (publicKeyHash account2) 1UL
    let tx2Hash = Transaction.hash tx2

    // Sending orphan transaction first, which should be added to orphan list
    let result = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx2) session 1UL state
    let events, state' = Writer.unwrap result

    // Checking that the transaction is only in the mempool and no event were raised
    events |> should haveLength 0
    MemPool.containsTransaction tx2Hash state'.memoryState.mempool |> should equal false
    UtxoSet.getUtxos (UtxoSetRepository.get session) (getTxOutpoints tx2Hash tx2) state'.memoryState.utxoSet |> should equal None
    OrphanPool.containsTransaction tx2Hash state'.memoryState.orphanPool |> should equal true

    // Sending origin, which should cause both transaction to be added to the mempool
    let result' = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx1) session 1UL state'
    let events', state'' = Writer.unwrap result'

    // Checking that both transaction added to mempool and published
    events' |> should haveLength 2
    events' |> should contain (EffectsWriter.EventEffect (TransactionAddedToMemPool (tx1Hash,tx1)))
    events' |> should contain (EffectsWriter.EventEffect (TransactionAddedToMemPool (tx2Hash,tx2)))
    MemPool.containsTransaction tx1Hash state''.memoryState.mempool |> should equal true
    MemPool.containsTransaction tx2Hash state''.memoryState.mempool |> should equal true
    UtxoSet.getUtxos (UtxoSetRepository.get session) (getTxOutpoints tx1Hash tx1) state''.memoryState.utxoSet |> should equal None // Was already spent by tx2
    UtxoSet.getUtxos (UtxoSetRepository.get session) (getTxOutpoints tx2Hash tx2) state''.memoryState.utxoSet |> should equal (Some tx2.outputs)
    OrphanPool.containsTransaction tx2Hash state''.memoryState.orphanPool |> should equal false
    OrphanPool.containsTransaction tx1Hash state''.memoryState.orphanPool |> should equal false

[<Test>]
let ``orphan transaction is eventually invalid``() =
    use databaseContext = DatabaseContext.createTemporary "test"

    use session = DatabaseContext.createSession databaseContext
    let rootAccount = createTestAccount()
    let account1, account1key = create()
    let account2, _ = create()

    let tx1 = createTransaction (publicKeyHash account1) 2UL rootAccount
    let tx1Hash = Transaction.hash tx1

    let tx2 =
        let tx =
            (TestWallet.addTransaction tx1Hash tx1 account1, account1key)
            |> createTransaction (publicKeyHash account2) 2UL
        // let's change one of the outputs value and reassign to make invalid tx
        let output = tx.outputs.[0]
        let output' = {output with spend = {amount = output.spend.amount - 1UL; asset = output.spend.asset}}
        let outputs = output' :: List.tail tx.outputs
        let tx' = { tx with outputs = outputs}
        Transaction.sign [getSecretKey account1key,account1.publicKey] TxHash tx'
    let tx2Hash = Transaction.hash tx2

    // Sending orphan transaction first, which should be added to orphan list
    let result = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx2) session 1UL state
    let events, state' = Writer.unwrap result

    // Checking that the transaction is only in the mempool and no event were raised
    events |> should haveLength 0
    MemPool.containsTransaction tx2Hash state'.memoryState.mempool |> should equal false
    UtxoSet.getUtxos (UtxoSetRepository.get session) (getTxOutpoints tx2Hash tx2) state'.memoryState.utxoSet |> should equal None
    OrphanPool.containsTransaction tx2Hash state'.memoryState.orphanPool |> should equal true

     // Sending origin, which should cause orphan transaction to be rejected and removed from orphan list
    let result' = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx1) session 1UL state'
    let events', state'' = Writer.unwrap result'

    // Checking that the origin tx is published and orphan removed as invalid
    events' |> should haveLength 1
    events' |> should contain (EffectsWriter.EventEffect (TransactionAddedToMemPool (tx1Hash,tx1)))
    MemPool.containsTransaction tx1Hash state''.memoryState.mempool |> should equal true
    MemPool.containsTransaction tx2Hash state''.memoryState.mempool |> should equal false
    UtxoSet.getUtxos (UtxoSetRepository.get session) (getTxOutpoints tx1Hash tx1) state''.memoryState.utxoSet |> should equal (Some tx1.outputs)
    UtxoSet.getUtxos (UtxoSetRepository.get session) (getTxOutpoints tx2Hash tx2) state''.memoryState.utxoSet |> should equal None
    OrphanPool.containsTransaction tx2Hash state''.memoryState.orphanPool |> should equal false
    OrphanPool.containsTransaction tx1Hash state''.memoryState.orphanPool |> should equal false

[<Test>]
let ``two orphan transaction spending same input``() =
    use databaseContext = DatabaseContext.createTemporary "test"

    use session = DatabaseContext.createSession databaseContext
    let rootAccount = createTestAccount()
    let account1, account1Key = create()
    let account2, _ = create()
    let account3, _ = create()

    let tx1 = createTransaction (publicKeyHash account1) 1UL rootAccount
    let tx1Hash = Transaction.hash tx1

    let tx2 =
        (TestWallet.addTransaction tx1Hash tx1 account1, account1Key)
        |> createTransaction (publicKeyHash account2) 1UL
    let tx2Hash = Transaction.hash tx2

    let tx3 =
        (TestWallet.addTransaction tx1Hash tx1 account1, account1Key)
        |> createTransaction (publicKeyHash account3) 1UL
    let tx3Hash = Transaction.hash tx3

    let (>>=) = Writer.bind

    // Sending both tx2 and tx3, both should be added to orphan pool
    let result =
        Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx2) session 1UL state
        >>=
        Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx3) session 1UL

    let events, state' = Writer.unwrap result

    // Checking that the transaction is only in the mempool and no event were raised
    events |> should haveLength 0
    MemPool.containsTransaction tx2Hash state'.memoryState.mempool |> should equal false
    MemPool.containsTransaction tx3Hash state'.memoryState.mempool |> should equal false
    UtxoSet.getUtxos (UtxoSetRepository.get session) (getTxOutpoints tx2Hash tx2) state'.memoryState.utxoSet |> should equal None
    UtxoSet.getUtxos (UtxoSetRepository.get session) (getTxOutpoints tx3Hash tx3) utxoSet |> should equal None
    OrphanPool.containsTransaction tx2Hash state'.memoryState.orphanPool |> should equal true
    OrphanPool.containsTransaction tx3Hash state'.memoryState.orphanPool |> should equal true

    // Sending origin, which should pick one of the transactions (we cannot know which one, for now at least)
    let result' = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx1) session 1UL state'
    let events', state'' = Writer.unwrap result'

    // Checking that both transaction added to mempool and published
    events' |> should haveLength 2
    events' |> should contain (EffectsWriter.EventEffect (TransactionAddedToMemPool (tx1Hash,tx1)))
    MemPool.containsTransaction tx1Hash state''.memoryState.mempool |> should equal true
    MemPool.containsTransaction tx2Hash state''.memoryState.mempool <> MemPool.containsTransaction tx3Hash state''.memoryState.mempool
    |> should equal true

    UtxoSet.getUtxos (UtxoSetRepository.get session) (getTxOutpoints tx1Hash tx1) state''.memoryState.utxoSet |> should equal None // Was already spent by tx2
    areOutpointsInSet session (getTxOutpoints tx2Hash tx2) state''.memoryState.utxoSet <> areOutpointsInSet session (getTxOutpoints tx3Hash tx3) state''.memoryState.utxoSet
    |> should equal true

    OrphanPool.containsTransaction tx3Hash state''.memoryState.orphanPool |> should equal false
    OrphanPool.containsTransaction tx2Hash state''.memoryState.orphanPool |> should equal false

[<Test>]
[<Parallelizable>]
let ``Valid contract should be added to ActiveContractSet``() =
    use databaseContext = DatabaseContext.createTemporary "test"

    use session = DatabaseContext.createSession databaseContext
    let rootAccount = createTestAccount()
    let contractId = sampleContractId

    let tx =
        let txResult = Result.bind (fun cWithId ->
            TestWallet.createActivationTransactionFromContract chainParams cWithId 1ul rootAccount) contractWithId
        match txResult with
            | Result.Ok tx ->
                tx
            | _ ->
                failwith "couldn't get tx"

    let txHash = Transaction.hash tx

    let result =
        Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx) session 1UL state

    let events, state' = Writer.unwrap result

    // Checking that the contract is in the ACS
    ActiveContractSet.containsContract contractId state'.memoryState.activeContractSet |> should equal true

    // Checking that TransactionAddedToMemPool was published
    events |> should haveLength 1
    events |> should contain (EffectsWriter.EventEffect (TransactionAddedToMemPool (txHash, tx)))

    // Checking that the transaction was added to mempool
    MemPool.containsTransaction txHash state'.memoryState.mempool |> should equal true

    // Checking that the transaction was not added to orphans
    OrphanPool.containsTransaction txHash state'.memoryState.orphanPool |> should equal false

[<Test>]
[<Parallelizable>]
let ``Invalid contract should not be added to ActiveContractSet or mempool``() =
    use databaseContext = DatabaseContext.createTemporary "test"

    use session = DatabaseContext.createSession databaseContext
    let rootAccount = createTestAccount() |> fst
    let contractCode = "x"
    let contractId = Contract.makeContractId Version0 contractCode

    let tx =
        let input, output = TestWallet.getUnspentOutputs rootAccount |> fst |> Map.toSeq |> Seq.head
        let output' = {output with lock=PK (publicKeyHash rootAccount)}
        { version=Version0; inputs=[ Outpoint input ]; outputs=[ output' ]; witnesses=[]; contract = Some (V0 { code = contractCode; hints = ""; rlimit = 0u; queries = 0u }) }
        |> (Transaction.sign [ rootKeyPair ] TxHash)

    let txHash = Transaction.hash tx

    let result =
        Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx) session 1UL state

    let events, state' = Writer.unwrap result

    // Checking that the contract is not in the ACS
    ActiveContractSet.containsContract contractId state'.memoryState.activeContractSet |> should equal false

    events |> should haveLength 0

    // Checking that the transaction was not added to mempool
    MemPool.containsTransaction txHash state'.memoryState.mempool |> should equal false

    // Checking that the transaction was not added to orphans
    OrphanPool.containsTransaction txHash state'.memoryState.orphanPool |> should equal false

[<Test>]
[<Parallelizable>]
let ``contract activation arrived, running orphan transaction``() =
    let getResult = function
        | Ok r -> r
        | Error error -> failwithf "%A" error

    let contractWithId = getResult contractWithId

    use databaseContext = DatabaseContext.createTemporary "test"

    use session = DatabaseContext.createSession databaseContext
    let account = createTestAccount()

    let activationTransaction =
        TestWallet.createActivationTransactionFromContract chainParams contractWithId 1ul account
        |> getResult
    let activationTxHash = Transaction.hash activationTransaction

    let state = { state with memoryState = { state.memoryState with utxoSet = getSampleUtxoset utxoSet } }

    let _, stateWithContract =
        Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended activationTransaction) session 1UL state
        |> Writer.unwrap

    let txHash,tx =
        let tx =
            TransactionHandler.executeContract session sampleInputTx 1_000_000UL sampleContractId "" None None stateWithContract false
            |> getResult
        let txHash = Transaction.hash tx
        let pkWitness =
            let signature = Crypto.sign samplePrivateKey txHash
            PKWitness (TxHash, samplePublicKey, signature)
        txHash, { tx with witnesses = pkWitness :: tx.witnesses }

    let events, state =
        Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx) session 1UL state
        |> Writer.unwrap

    events |> should haveLength 0
    OrphanPool.containsTransaction txHash state.memoryState.orphanPool |> should equal true

    let events, state =
        Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended activationTransaction) session 1UL state
        |> Writer.unwrap

    events |> should haveLength 2
    OrphanPool.containsTransaction txHash state.memoryState.orphanPool |> should equal false
    MemPool.containsTransaction activationTxHash state.memoryState.mempool |> should equal true
    MemPool.containsTransaction txHash state.memoryState.mempool |> should equal true
    events |> should contain (EffectsWriter.EventEffect (TransactionAddedToMemPool (activationTxHash,activationTransaction)))
    events |> should contain (EffectsWriter.EventEffect (TransactionAddedToMemPool (txHash,tx)))

[<Test>]
let ``Transaction already in db but not part of the main chain``() =
    use databaseContext = DatabaseContext.createTemporary "test"
    use session = DatabaseContext.createSession databaseContext

    // we need to fake some information
    let header =
        {
            version = 0ul
            parent = Hash.zero
            blockNumber = 2ul
            commitments = Hash.zero
            timestamp = 0UL
            difficulty = 0ul
            nonce = 0UL,0UL
        }
    let extendedHeader : ExtendedBlockHeader.T =
        {
            hash = Block.hash header
            header = header
            status = ExtendedBlockHeader.Connected
            chainWork = None
            txMerkleRoot = Hash.zero
            activeContractSetMerkleRoot = Hash.zero
            witnessMerkleRoot = Hash.zero
            commitments = []
        }

    Collection.put session.context.blocks session.session extendedHeader.hash extendedHeader
    MultiCollection.put session.context.transactionBlocks session.session txHash extendedHeader.hash

    let result = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx) session 1UL state

    let events, state' = Writer.unwrap result

    // Checking that the event raised
    events |> should contain (EffectsWriter.EventEffect (TransactionAddedToMemPool (txHash, tx)))

    // Checking only 1 event raised
    events |> should haveLength 1

    // Checking the tx is in the mempool
    MemPool.containsTransaction txHash state'.memoryState.mempool |> should equal true

    // Checking the tx is in the utxoset
    UtxoSet.getUtxos (UtxoSetRepository.get session) txOutpoints state'.memoryState.utxoSet
    |> should equal (Some tx.outputs)

[<Test>]
let ``Transaction already in db and part of the main chain is ignored``() =
    use databaseContext = DatabaseContext.createTemporary "test"
    use session = DatabaseContext.createSession databaseContext

    // we need to fake some information
    let header =
        {
            version = 0ul
            parent = Hash.zero
            blockNumber = 2ul
            commitments = Hash.zero
            timestamp = 0UL
            difficulty = 0ul
            nonce = 0UL,0UL
        }
    let extendedHeader : ExtendedBlockHeader.T =
        {
            hash = Block.hash header
            header = header
            status = ExtendedBlockHeader.MainChain
            chainWork = None
            txMerkleRoot = Hash.zero
            activeContractSetMerkleRoot = Hash.zero
            witnessMerkleRoot = Hash.zero
            commitments = []
        }

    Collection.put session.context.blocks session.session extendedHeader.hash extendedHeader
    MultiCollection.put session.context.transactionBlocks session.session txHash extendedHeader.hash

    let result = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx) session 1UL state

    let events, state' = Writer.unwrap result

    // Checking only 1 event raised
    events |> should haveLength 0

    // Checking the tx is in the mempool
    MemPool.containsTransaction txHash state'.memoryState.mempool |> should equal false

/// An orphan with an input nobody knows: costs its sender nothing (no signature can be checked without the input).
let private junkOrphan (i: int) =
    let tx = { tx with inputs = [ Outpoint { txHash = Hash.compute (System.BitConverter.GetBytes i); index = 0u } ] }
    Transaction.toExtended tx

/// The orphan pool had no limit: a peer or an API caller could grow it without end (2026-11-08).
[<Test>]
let ``the orphan pool keeps at most its limit, the oldest dropped``() =
    use databaseContext = DatabaseContext.createTemporary "test"
    use session = DatabaseContext.createSession databaseContext
    let saved = OrphanPool.maxCount
    OrphanPool.maxCount <- 100
    try
        let state =
            [ 1 .. 250 ]
            |> List.fold (fun state i ->
                Handler.handleCommand chainParams (ValidateTransaction (junkOrphan i)) session 1UL state
                |> Writer.unwrap |> snd) state
        OrphanPool.count state.memoryState.orphanPool |> should equal 100
        OrphanPool.containsTransaction (junkOrphan 250).txHash state.memoryState.orphanPool |> should equal true
    finally
        OrphanPool.maxCount <- saved

[<Test>]
let ``the orphan pool keeps at most its bytes, an orphan larger than them not at all``() =
    let saved = OrphanPool.maxBytes
    let orphans = [ for i in 1 .. 20 -> junkOrphan i ]
    let size = (List.head orphans).raw.Length |> int64
    OrphanPool.maxBytes <- size * 5L
    try
        let pool = orphans |> List.fold (fun pool ex -> OrphanPool.add ex pool) (OrphanPool.create ())
        OrphanPool.count pool |> should equal 5
        OrphanPool.containsTransaction (List.last orphans).txHash pool |> should equal true
        OrphanPool.maxBytes <- size - 1L
        OrphanPool.add (junkOrphan 99) (OrphanPool.create ()) |> OrphanPool.isEmpty |> should equal true
    finally
        OrphanPool.maxBytes <- saved

/// Every accepted transaction ran every orphan again (until none changed): with junk orphans in the pool, each
/// transaction cost a validation per orphan. Now only the orphans spending its outputs run (the parent's arrival is the
/// only thing that can make them valid; an activation still runs them all, and a block too).
[<Test>]
let ``a transaction accepted runs only the orphans that spend its outputs``() =
    use databaseContext = DatabaseContext.createTemporary "test"
    use session = DatabaseContext.createSession databaseContext
    let state =
        [ 1 .. 1000 ]
        |> List.fold (fun state i ->
            Handler.handleCommand chainParams (ValidateTransaction (junkOrphan i)) session 1UL state
            |> Writer.unwrap |> snd) state
    OrphanPool.count state.memoryState.orphanPool |> should equal 1000
    let before = TransactionHandler.orphansRun
    let started = System.Diagnostics.Stopwatch.StartNew()
    let _, state' = Handler.handleCommand chainParams (ValidateTransaction <| Transaction.toExtended tx) session 1UL state |> Writer.unwrap
    let ran = TransactionHandler.orphansRun - before
    if System.Environment.GetEnvironmentVariable "ZP_MEASURE" = "1" then
        printfn "one transaction accepted with 1,000 junk orphans: %d orphans run, %d ms" ran started.ElapsedMilliseconds
    MemPool.containsTransaction txHash state'.memoryState.mempool |> should equal true
    ran |> should equal 0L
    OrphanPool.count state'.memoryState.orphanPool |> should equal 1000

/// The orphans a transaction makes valid were followed by recursion, a few frames of the stack for each link of a chain of
/// them, and a stack overflow ends the node. On a small stack: it must not depend on the chain's length.
[<Test>]
let ``a long chain of orphans enters the mempool without using the stack for each link``() =
    let links = 3000
    let lock = PK rootPKHash
    let spendOf parentHash =
        { version = Version0
          inputs = [ Outpoint { txHash = parentHash; index = 0ul } ]
          outputs = [ { lock = lock; spend = { asset = Asset.Zen; amount = rootAmount } } ]
          witnesses = []; contract = None }
        |> Transaction.sign [ rootKeyPair ] TxHash
        |> Transaction.toExtended
    let first = spendOf rootTxHash
    let chain = List.scan (fun (parent: TransactionExtended) _ -> spendOf parent.txHash) first [ 1 .. links ] |> List.tail
    let result = ref (Error "the thread did not finish")
    let run () =
        try
            use databaseContext = DatabaseContext.createTemporary "test"
            use session = DatabaseContext.createSession databaseContext
            let pool = chain |> List.fold (fun pool ex -> OrphanPool.add ex pool) (OrphanPool.create ())
            let start = { state with memoryState = { state.memoryState with orphanPool = pool } }
            result.Value <- Handler.handleCommand chainParams (ValidateTransaction first) session 1UL start |> Writer.unwrap |> Ok
        with ex -> result.Value <- Error (ex.ToString())
    let thread = System.Threading.Thread(run, 512 * 1024)
    thread.Start ()
    thread.Join ()
    match result.Value with
    | Error error -> failwith error
    | Ok (events, state') ->
        OrphanPool.count state'.memoryState.orphanPool |> should equal 0
        chain |> List.forall (fun ex -> MemPool.containsTransaction ex.txHash state'.memoryState.mempool) |> should equal true
        // one event for each, parents before children
        events
        |> List.choose (function EffectsWriter.EventEffect (TransactionAddedToMemPool (hash, _)) -> Some hash | _ -> None)
        |> should equal ((first :: chain) |> List.map (fun ex -> ex.txHash))

/// The orphan pool keeps an index of each parent's orphans; after any adds and removes (and
/// evictions over the limit) it gives exactly the orphans a scan of the pool finds.
[<Test>]
let ``The orphan pool's index of children equals a scan of the pool``() =
    let rnd = System.Random 7
    let parents = [| for i in 0 .. 19 -> Hash.compute (System.BitConverter.GetBytes i) |]
    let orphan (i: int) =
        let inputs = [ for _ in 0 .. rnd.Next 3 -> Outpoint { txHash = parents.[rnd.Next parents.Length]; index = uint32 i } ]
        Transaction.toExtended { version = Version0; inputs = inputs; outputs = []; witnesses = []; contract = None }
    let saved = OrphanPool.maxCount
    try
        OrphanPool.maxCount <- 50
        let mutable pool = OrphanPool.create ()
        let mutable all = []
        for i in 0 .. 400 do
            let ex = orphan i
            all <- ex :: all
            pool <- OrphanPool.add ex pool
            if rnd.Next 4 = 0 then pool <- OrphanPool.remove (all.[rnd.Next all.Length]).txHash pool
            for p in parents do
                let scan =
                    OrphanPool.toList pool
                    |> List.filter (fun ex -> ex.tx.inputs |> List.exists (function Outpoint o -> o.txHash = p | Mint _ -> false))
                    |> List.map (fun ex -> ex.txHash) |> Set.ofList
                OrphanPool.childrenOf p pool |> List.map (fun ex -> ex.txHash) |> Set.ofList |> should equal scan
    finally OrphanPool.maxCount <- saved
