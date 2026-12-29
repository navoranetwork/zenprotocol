module Consensus.Tests.SerializationTests

open Consensus
open Hash
open Types
open NUnit.Framework
open FsCheck
open FsCheck.NUnit
open Serialization
open FsUnit
open Infrastructure
open Consensus.Tests

let txInMode mode tx : Transaction =
    match mode with
    | Full -> tx
    | WithoutWitness -> {tx with witnesses=[]}

[<OneTimeSetUp>]
let setup = fun () ->
    Arb.register<ConsensusGenerator>() |> ignore

[<Property>]
let ``Raw Transaction serialization round trip produces same result`` (tx:RawTransaction) =
    tx
    |> RawTransaction.serialize
    |> RawTransaction.deserialize = Some tx

[<Property(EndSize=2000)>]
let ``Transaction serialization round trip produces same result`` (tx:Transaction) =
    tx
    |> Transaction.serialize Full
    |> Transaction.deserialize Full = Some tx

[<Property(EndSize=2000)>]
let ``Different transactions don't produce same serialization result``(mode:TransactionSerializationMode) (tx1:Transaction) (tx2:Transaction) =
    (txInMode mode tx1 <> txInMode mode tx2) ==> lazy (Transaction.serialize mode tx1 <> Transaction.serialize mode tx2)

// If serialization is hard to collide, and hashes are hard to collide, then
// hashes of serializations are hard to collide.
// Therefore, it's not necessary to test tx1 <> tx2 ==> hash tx1 <> hash tx2.
// The same applies to hashes of blocks.

[<Property(EndSize=2000)>]
let ``Block-header serialization round trip produces same result`` (h:BlockHeader) =
    h
    |> Header.serialize
    |> Header.deserialize = Some h

[<Property(EndSize=2000)>]
let ``Different block headers don't produce same serialization result`` (h1:BlockHeader) (h2:BlockHeader) =
    (h1 <> h2) ==> lazy (Header.serialize h1 <> Header.serialize h2)

[<Property(EndSize=2000)>]
let ``Block serialization round trip produces same result`` (bk:Block) =
    bk
    |> Block.serialize
    |> Block.deserialize = Some bk

[<Property(EndSize=2000)>]
let ``Different blocks don't produce same serialization result`` (bk1:Block) (bk2:Block) =
    (bk1 <> bk2) ==> lazy (Block.serialize bk1 <> Block.serialize bk2)

open Consensus.Tests
open Zen.Types.Data

[<Property(EndSize=2000)>]
let ``Data serialization round trip produces same result``(data:data) =
    data
    |> Data.serialize
    |> Data.deserialize = Some data

[<Property(EndSize=2000)>]
let ``Different data don't produce same serialization result``(data1:data) (data2:data) =
    (data1 <> data2) ==> lazy (Data.serialize data1 <> Data.serialize data2)

let serializeAmount x = serialize Serialization.Amount.size Serialization.Amount.write x
let serializeAsset x = serialize Serialization.Asset.size Serialization.Asset.write x
let serializeVarInt x = serialize Serialization.VarInt.size Serialization.VarInt.write x
let deserializeAmount x = deserialize Serialization.Amount.read x
let deserializeAsset x = deserialize Serialization.Asset.read x
let deserializeVarInt x = deserialize Serialization.VarInt.read x

[<Property(EndSize=2000)>]
let ``serialize and deserialize varint yield the same number``(num:uint32)  =
    let bytes = serializeVarInt num

    let num' = deserializeVarInt bytes |> Option.get

    num = num'

[<Property(MaxTest=1000)>]
let ``Amount serialization round trip produces same result``() =
    Arb.generate<DoNotSize<uint64>>
    |> Gen.map (fun (DoNotSize x) -> x)
    |> Arb.fromGen
    |> Prop.forAll <| fun amt ->
        amt |> serializeAmount |> deserializeAmount |> Option.get = amt

[<Test>]
let ``Amount values less than 1E4 round trip``() =
    seq {0UL .. 10000UL}
    |> Seq.forall (fun amt ->
        amt |> serializeAmount |> deserializeAmount |> Option.get = amt)
    |> should be True

[<Test>]
let ``Amount values close to powers of two round trip``() =
    let s = [0..63] |> List.map (fun x -> pown 2UL x)
    let l = s |> List.map (fun x -> x - 1UL)
    let u = s |> List.map (fun x -> x + 1UL)
    List.concat [s;l;u]
    |> Seq.forall (fun amt ->
        amt |> serializeAmount |> deserializeAmount |> Option.get = amt)
    |> should be True

[<Test>]
let ``Amounts with at most 3 significant figures round trip``() =
    let s = seq {
         for sf in 0UL .. 999UL do
             for e in 0 .. 16 do
                yield sf * pown 10UL e
                }
    let bigs = seq {
            for sf in 0UL .. 184UL do
                yield sf * pown 10UL 17
            }

    let s' = Seq.concat [s; bigs]
    s'
    |> Seq.forall (fun amt ->
        amt |> serializeAmount |> deserializeAmount |> Option.get = amt)
    |> should be True

[<Test>]
let ``Amounts with at most 3 significant figures have size 2 bytes``() =
    let s = seq {
         for sf in 0UL .. 999UL do
             for e in 0 .. 16 do
                yield sf * pown 10UL e
                }
    let bigs = seq {
            for sf in 0UL .. 184UL do
                yield sf * pown 10UL 17
            }

    let s' = Seq.concat [s; bigs]
    s'
    |> Seq.forall (fun amt ->
        amt |> serializeAmount |> Array.length = 2)
    |> should be True

[<Test>]
let ``Amounts with between 4 and 8 significant figures round trip``() =
    let s = seq {
        for r in 3 .. 8 do
            for e in 0 .. (19 - r) do
                if r < 8 then yield (pown 10UL r + 1UL) * (pown 10UL e)
                if r > 3 then yield (pown 10UL r - 1UL) * (pown 10UL e)
    }
    s
    |> Seq.forall (fun amt ->
        amt |> serializeAmount |> deserializeAmount |> Option.get = amt)
    |> should be True

[<Test>]
let ``Amounts with between 4 and 8 significant figures have size 4 bytes``() =
    let s = seq {
        for r in 3 .. 8 do
            for e in 0 .. (19 - r) do
                if r < 8 then yield (pown 10UL r + 1UL) * (pown 10UL e)
                if r > 3 then yield (pown 10UL r - 1UL) * (pown 10UL e)
    }
    s
    |> Seq.forall (fun amt ->
        amt |> serializeAmount |> Array.length = 4)
    |> should be True

[<Test>]
let ``Amounts with more than 8 significant figures have size 8 or 9 bytes``() =
    let s = seq {
        for r in 8 .. 19 do
            for e in 0 .. (19 - r) do
                yield (pown 10UL r + 1UL) * (pown 10UL e)
    }
    s
    |> Seq.forall (fun amt ->
        amt |> serializeAmount |> Array.length = (if amt < pown 2UL 56 then 8 else 9))
    |> should be True

[<Test>]
let ``Asset round trips when Zen native token``() =
    Asset.Zen |> serializeAsset |> deserializeAsset |> Option.get
    |> should equal Asset.Zen

[<Property>]
let ``Asset round trips when default contract issued``(cHash:Hash) =
    let defaultAsset = Asset.defaultOf (ContractId (0u, cHash))
    defaultAsset
    |> serializeAsset |> deserializeAsset |> Option.get = defaultAsset

[<Property>]
let ``Asset round trips for any contract subtype``(cHash:Hash,subtype:Hash) =
    let asset = Asset (ContractId(0u, cHash), subtype)
    asset
    |> serializeAsset |> deserializeAsset |> Option.get = asset

[<Property>]
let ``Asset round trips for small versions, any subtype``((SmallVersion version), cHash:Hash, subtype:Hash) =
    let asset = Asset (ContractId(version, cHash), subtype)
    asset
    |> serializeAsset |> deserializeAsset |> Option.get = asset

[<Property>]
let ``Asset round trips for higher versions, any subtype``((DoNotSize version):DoNotSize<uint32>,cHash:Hash,subtype:Hash) =
    let asset = Asset (ContractId(version, cHash), subtype)
    asset
    |> serializeAsset |> deserializeAsset |> Option.get = asset

[<Property>]
let ``Asset round trips for compressible subtypes``(version:uint32,cHash:Hash,(CompressibleSubtype subtype)) =
    let asset = Asset (ContractId(version, cHash), subtype)
    asset
    |> serializeAsset |> deserializeAsset |> Option.get = asset

[<Property>]
let ``Asset is compressed for compressible subtypes``((SmallVersion version), cHash:Hash, (CompressibleSubtype subtype)) =
    let asset = Asset (ContractId(version, cHash), subtype)
    Array.length (serializeAsset asset) <= 64

[<Property>]
let ``Asset has correct size for non-compressible subtypes``((SmallVersion version), cHash:Hash, (Hash.Hash sbs as subtype)) =
    let asset = Asset (ContractId(version, cHash), subtype)
    (cHash <> Hash.zero && sbs.[Length-1] <> 0uy)
    ==> (Array.length (serializeAsset asset) = 65)

[<Test>]
let ``Asset has size 1 for Zen native token``() =
    Asset.Zen |> serializeAsset |> Array.length
    |> should equal 1

[<Property>]
let ``Asset has size 33 for default contract issued and small version``((SmallVersion version), cHash:Hash) =
    let asset = Asset.defaultOf (ContractId (version, cHash))
    (cHash <> Hash.zero)
    ==> (Array.length (serializeAsset asset) = 33)

[<Property>]
let ``Asset has size 34 for default contract issued and one byte version``((OneByteVersion version), cHash:Hash) =
    let asset = Asset.defaultOf (ContractId (version, cHash))
    (cHash <> Hash.zero)
    ==> (Array.length (serializeAsset asset) = 34)

[<Property>]
let ``Asset has size 35 for default contract issued and two byte version``((TwoByteVersion version), cHash:Hash) =
    let asset = Asset.defaultOf (ContractId (version, cHash))
    (cHash <> Hash.zero)
    ==> (Array.length (serializeAsset asset) = 35)

[<Property>]
let ``Asset has size 36 for default contract issued and three byte version``((ThreeByteVersion version), cHash:Hash) =
    let asset = Asset.defaultOf (ContractId (version, cHash))
    (cHash <> Hash.zero)
    ==> (Array.length (serializeAsset asset) = 36)

[<Property>]
let ``Asset has size 37 for default contract issued and four byte version``((FourByteVersion version), cHash:Hash) =
    let asset = Asset.defaultOf (ContractId (version, cHash))
    (cHash <> Hash.zero)
    ==> (Array.length (serializeAsset asset) = 37)

[<Property>]
let ``Asset round-trips when zero hash and subtype but non-zero version``(DoNotSize version : DoNotSize<uint32>) =
    let asset = Asset.defaultOf (ContractId (version, Hash.zero))
    version <> 0u
    ==> (asset |> serializeAsset |> deserializeAsset |> Option.get = asset)

[<Property>]
let ``Asset has size 65 with zero type, incompressible subtype, small version``((SmallVersion version), (Hash.Hash sbs as subtype)) =
    let asset = Asset (ContractId(version, Hash.zero), subtype)
    (sbs.[Length-1] <> 0uy || (sbs.[Length-1] = 0uy && sbs.[Length-2] <> 0uy))
    ==> (Array.length (serializeAsset asset) = 65)

[<Property>]
let ``Raw transactions equal extended transactions``(NonEmptyTransactions txs) =
    let raw =
        List.map (fun tx -> tx.raw) txs
        |> TransactionsRaw.serialize

    let result = TransactionsExtended.deserialize (List.length txs |> uint32) raw = Some txs

    if not result then
        printfn "%A" <| TransactionsExtended.deserialize (List.length txs |> uint32) raw

    result

let checkSize sizeFn writeFn value =
    let size = sizeFn value
    let stream = Stream(Array.zeroCreate size)
    writeFn stream value

    stream.Offset = size

let checkRoundtrip sizeFn writeFn readFn value =
    let size = sizeFn value
    let stream = Stream(Array.zeroCreate size)
    writeFn stream value

    readFn (Stream(stream.Buffer)) = value

open Serialization

[<Property>]
let ``CGP wrote equal to Data.size``(data:CGP.T) =
    checkSize CGP.size CGP.write data


[<Property>]
let ``CGP serialization round trip produces same result``(data:CGP.T) =
    checkRoundtrip CGP.size CGP.write CGP.read data

[<Property>]
let ``Data amount wrote equal to Data.size``(data:data) =
    checkSize Serialization.Data.size Serialization.Data.write data

[<Property>]
let ``Output amount wrote equal to Output.size``(output:Output) =
    checkSize Serialization.Output.size Serialization.Output.write output

[<Property>]
let ``Input amount wrote equal to Input.size``(input:Input) =
    checkSize Serialization.Input.size Serialization.Input.write input

[<Property>]
let ``Wintess amount wrote equal to Wintess.size``(witness:Witness) =
    checkSize Serialization.Witness.size Serialization.Witness.write witness

[<Property>]
let ``Transaction amount wrote equal to Transaction.size``(tx:Transaction) =
    checkSize (Serialization.Transaction.size Full) (Serialization.Transaction.write Full) tx

[<Property>]
let ``Block amount wrote equal to Block.size``(tx:Block) =
    checkSize Serialization.Block.size Serialization.Block.write tx

/// A list's or an array's count is no longer allocated before its items are read: a
/// count of 0x7FFFFFF0 in 5 bytes, with one byte behind it, allocated gigabytes and ended in OutOfMemoryException. It is
/// now an ordinary refusal, with almost nothing allocated.
[<Test>]
let ``A list or array count larger than the bytes behind it is refused without allocating it``() =
    let count (n:uint32) =
        let s = Stream (Array.zeroCreate 5)
        Serialization.VarInt.write s n
        s.Buffer.[0 .. Serialization.VarInt.size n - 1]
    let bytes = Array.append (count 0x7FFFFFF0u) [| 7uy |]
    let before = System.GC.GetAllocatedBytesForCurrentThread ()
    deserialize (Serialization.List.read (fun st -> st.readNumber1 ())) bytes |> should equal None
    deserialize (Serialization.Array.read (fun st -> st.readNumber1 ())) bytes |> should equal None
    System.GC.GetAllocatedBytesForCurrentThread () - before |> should be (lessThan (1024L * 1024L))
    // a count past Int32: the list reads no items, as [1..negative] did; the array is refused (ArgumentException before, uncaught)
    deserialize (Serialization.List.read (fun st -> st.readNumber1 ())) (count 0xF0000000u) |> should equal (Some ([]:byte list))
    deserialize (Serialization.Array.read (fun st -> st.readNumber1 ())) (count 0xF0000000u) |> should equal None

[<Property>]
let ``Lists and arrays read back as written`` (items:byte list) =
    let bytes = serialize (Serialization.List.size (fun _ -> 1)) (Serialization.List.write (fun st b -> st.writeNumber1 b)) items
    deserialize (Serialization.List.read (fun st -> st.readNumber1 ())) bytes = Some items
    && deserialize (Serialization.Array.read (fun st -> st.readNumber1 ())) bytes = Some (Array.ofList items)

/// A length past Int32 in the bytes (Bytes.read, FixedSizeBytes.read, a lock's or an address's length) reached
/// Array.zeroCreate with a negative size and threw ArgumentException, which deserialize did not catch (review, 2026-11-07).
[<Test>]
let ``A length past Int32 is refused, not thrown``() =
    let s = Stream (Array.zeroCreate 5)
    Serialization.VarInt.write s 0xF0000000u
    let bytes = Array.append s.Buffer.[0 .. Serialization.VarInt.size 0xF0000000u - 1] [| 1uy; 2uy |]
    deserialize Serialization.Bytes.read bytes |> should equal None
    deserialize (fun st -> st.readBytes -1) [| 1uy |] |> should equal None

/// B6 (fix3, 2026-11-07): a peer's Transactions message is read on the Network actor (TransactionsExtended.deserialize)
/// with no catch, so any exception other than SerializationException stopped the node (Actor.createFor: FailFast). A
/// mutation search over one transaction of every part found four: an asset subtype length past 32 (ArgumentException in
/// Array.blit), an amount exponent of 20 or more (OverflowException in pown), a length near 2^31 (offset + size
/// overflowed, OutOfMemoryException) and bytes shorter than the transaction written again (ArgumentException in the
/// hasher). Each input threw before, so none was ever accepted; they are refused now.
[<Test>]
let ``No change to a transaction's bytes throws anything but a refusal``() =
    let varint (n:uint32) =
        let s = Stream (Array.zeroCreate 5)
        Serialization.VarInt.write s n
        s.Buffer.[0 .. Serialization.VarInt.size n - 1]
    let str (s:string) = Array.append (varint (uint32 s.Length)) (System.Text.Encoding.ASCII.GetBytes s)
    // a message body of every kind of data, by hand
    let body =
        [| yield 12uy; yield! varint 6u
           yield! str "a"; yield 1uy; yield! Array.zeroCreate 8
           yield! str "b"; yield 3uy; yield! varint 3u; yield! [| 1uy; 2uy; 3uy |]
           yield! str "c"; yield 6uy; yield! str "hello"
           yield! str "d"; yield 11uy; yield! varint 2u; yield 4uy; yield! [| 0uy; 0uy; 0uy; 1uy |]; yield 2uy; yield 9uy
           yield! str "e"; yield 13uy; yield! varint 2u; yield 5uy; yield! Array.zeroCreate 8; yield 7uy; yield! Array.zeroCreate 32
           yield! str "f"; yield 8uy; yield! varint 2u; yield! varint 32u; yield! Array.create 32 7uy |]
    let data = (Data.deserialize body).Value
    let secretKey, publicKey = Crypto.KeyPair.create ()
    let tx =
        { version = Version0
          inputs = [ Outpoint { txHash = Hash.zero; index = 1ul }; Mint { asset = Asset.Zen; amount = 5UL } ]
          outputs = [ { lock = PK Hash.zero; spend = { asset = Asset.Zen; amount = 1UL } }
                      { lock = Coinbase (3ul, Hash.zero); spend = { asset = Asset.Zen; amount = 1000UL } }
                      { lock = HighVLock (9ul, [| 1uy; 2uy |]); spend = { asset = Asset.Zen; amount = 123456789UL } } ]
          witnesses = [ PKWitness (TxHash, publicKey, Crypto.sign secretKey Hash.zero)
                        ContractWitness { contractId = ContractId (0ul, Hash.zero); command = "cmd"; messageBody = Some data
                                          stateCommitment = NotCommitted; beginInputs = 0ul; beginOutputs = 0ul
                                          inputsLength = 1ul; outputsLength = 1ul
                                          signature = Some (publicKey, Crypto.sign secretKey Hash.zero); cost = 9UL }
                        HighVWitness (9ul, [| 1uy |]) ]
          contract = Some (V0 { code = "abc"; hints = "h"; rlimit = 1ul; queries = 2ul }) }
    let bytes = Transaction.serialize Full tx
    Transaction.deserialize Full bytes |> should equal (Some tx)
    let thrown = System.Collections.Generic.List<string> ()
    let attempt label (b: byte[]) =
        let readers : (byte[] -> unit) list =
            [ Transaction.deserialize Full >> ignore
              TransactionExtended.deserialize >> ignore
              TransactionsExtended.deserialize 1ul >> ignore
              Data.deserialize >> ignore ]
        for read in readers do
            try read b
            with e -> thrown.Add (sprintf "%s: %s" label (e.GetType().Name))
    let random = System.Random 1
    for seed in [ bytes; body ] do
        for i in 0 .. seed.Length - 1 do
            for v in [ 0uy; 1uy; 2uy; 0x7fuy; 0x80uy; 0xfeuy; 0xffuy; byte (random.Next 256) ] do
                let b = Array.copy seed
                b.[i] <- v
                attempt (sprintf "byte %d = %d" i v) b
            for patch in [ varint 0xF0000000u; varint 0x7FFFFFF0u; Array.create 5 0xffuy ] do
                if i + patch.Length <= seed.Length then
                    let b = Array.copy seed
                    Array.blit patch 0 b i patch.Length
                    attempt (sprintf "length at %d" i) b
            attempt (sprintf "first %d bytes" (i + 1)) seed.[0 .. i]
    thrown |> Seq.distinct |> Seq.truncate 10 |> String.concat "; " |> should equal ""
/// `levels` values deep: lists of one item around an empty list ([13; 1] repeated, then [13; 0]), built without recursion
let private nestedData (levels: int) : Zen.Types.Data.data =
    let mutable d = Zen.Types.Data.Collection (Zen.Types.Data.List (ZFStar.fsToFstList []))
    for _ in 2 .. levels do
        d <- Zen.Types.Data.Collection (Zen.Types.Data.List (ZFStar.fsToFstList [ d ]))
    d

/// a transaction whose contract witness carries `data`, as raw bytes: serialized on a thread with a 256 MB stack, as
/// serializing data deeper than the default stack allows overflowed it
let private rawWithMessageBody (data: Zen.Types.Data.data) =
    let mutable raw = [||]
    let t =
        System.Threading.Thread((fun () ->
            let witness =
                ContractWitness {
                    contractId = ContractId (Version0, Hash.zero); command = "c"; messageBody = Some data
                    stateCommitment = NotCommitted; beginInputs = 0u; beginOutputs = 0u; inputsLength = 0u
                    outputsLength = 0u; signature = None; cost = 1UL }
            raw <- Serialization.Transaction.serialize Full
                       { version = Version0; inputs = []; outputs = []; witnesses = [ witness ]; contract = None }),
            256 * 1024 * 1024)
    t.Start ()
    t.Join ()
    raw

/// Contract data nested 10,000 levels deep in 20 KB overflowed the stack while it was read (an uncatchable crash of the
/// node) from a peer's transactions message or an API body. Those are now read at most
/// RelayDataDepth deep and deeper is refused. A block's transactions read as before, without a limit: consensus unchanged.
[<Test>]
let ``Contract data deeper than RelayDataDepth is refused from peers' transactions and API bodies, not a stack overflow``() =
    let atLimit = nestedData RelayDataDepth
    let pastLimit = nestedData (RelayDataDepth + 1)

    // the data alone (an API body's messageBody)
    let bytesAt = Serialization.Data.serialize atLimit
    (Serialization.Data.deserializeRelay bytesAt).IsSome |> should equal true
    Serialization.Data.deserializeRelay (Serialization.Data.serialize pastLimit) |> should equal None
    (Serialization.Data.deserialize (Serialization.Data.serialize pastLimit)).IsSome |> should equal true

    // in a transaction: a peer's mempool message (TransactionsExtended) and an API body (TransactionExtended)
    let rawAt = rawWithMessageBody atLimit
    let rawPast = rawWithMessageBody pastLimit
    (Serialization.TransactionsExtended.deserializeRelay 1u rawAt).IsSome |> should equal true
    Serialization.TransactionsExtended.deserializeRelay 1u rawPast |> should equal None
    Serialization.TransactionExtended.deserializeRelay rawPast |> should equal None
    // a block's transactions, and stored ones: no limit, as before
    (Serialization.TransactionsExtended.deserialize 1u rawPast).IsSome |> should equal true
    (Serialization.TransactionExtended.deserialize rawPast).IsSome |> should equal true

    // 100,000 levels (200 KB): refused at level 1,001, on this thread's ordinary stack
    let rawDeep = rawWithMessageBody (nestedData 100_000)
    Serialization.TransactionsExtended.deserializeRelay 1u rawDeep |> should equal None
    Serialization.TransactionExtended.deserializeRelay rawDeep |> should equal None
    let dataDeep = Array.append (Array.concat (Array.replicate 99_999 [| 13uy; 1uy |])) [| 13uy; 0uy |]
    Serialization.Data.deserializeRelay dataDeep |> should equal None
