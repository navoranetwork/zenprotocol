module Network.AddressBook

open DataAccess
open MBrace.FsPickler
open Infrastructure
open Infrastructure.Timestamp

let binarySerializer = FsPickler.CreateBinarySerializer()

[<Literal>]
let DbVersion = 1ul

type T = {
    databaseContext: DatabaseContext
    dbVersion: SingleValue<uint32>
    addresses:Collection<string, string*Timestamp>
    /// the number of addresses stored (counted once when opened)
    count: int ref
    /// when stale addresses were last pruned (at most once in PruneInterval: a full book offered new addresses again and
    /// again would otherwise read the whole book for each)
    lastPrune: Timestamp ref
}

/// At most this many addresses are kept. A peer's Addresses messages were stored whole and forever in an LMDB map of
/// 100 MB (DatabaseContext.Small): about 500,000-600,000 addresses (~16 MB of messages from one peer) filled it, and then
/// every write threw MDB_MAP_FULL in the Network actor, which ends the node (Actor: FailFast), again after a restart
/// (AddressBookTests, 2026-11-08). 20,000 take about 3 MB.
[<Literal>]
let MaxAddresses = 20_000

/// At most this many addresses are taken from one Addresses message (an honest node sends at most 1,000:
/// getValidAddresses)
[<Literal>]
let MaxAddressesPerMessage = 1000

let create dataPath =
    let databaseContext =
        Platform.combine dataPath "addressbook"
        |> DatabaseContext.create DatabaseContext.Small

    use session = DatabaseContext.createSession databaseContext

    let addresses = Collection.create session "addresses"
                        (fun (address:string) ->System.Text.Encoding.ASCII.GetBytes address)
                        binarySerializer.Pickle<string*Timestamp>
                        (fun bytes -> try binarySerializer.UnPickle<string*Timestamp> bytes |> Some with _ -> None)

    let dbVersion =
        SingleValue.create databaseContext "dbVersion"
            BigEndianBitConverter.uint32ToBytes
            (BigEndianBitConverter.toUint32 >> Some)

    match SingleValue.tryGet dbVersion session with
    | Some version when version <> DbVersion ->
        failwithf "Wallet: wrong db version, expected %d but got %d" DbVersion version
    | None ->
        SingleValue.put dbVersion session DbVersion
    | _ -> () // TODO: in the future we should have here db upgrade script

    let count = Collection.getAll addresses session |> List.length

    Session.commit session

    {
        databaseContext=databaseContext
        dbVersion=dbVersion
        addresses=addresses
        count=ref count
        lastPrune=ref 0UL
    }

let ValidAddressTimespan = Second * 60UL * 60UL * 3UL // 3 hours
let MaxSeenTimeTimestamp = Second * 60UL * 60UL * 24UL * 3UL // Three days

// TODO: only return addresses from the last 3 hours?
let getValidAddresses (now:Timestamp) (book:T) =
    use session = DatabaseContext.createSession book.databaseContext

    Collection.getAll book.addresses session
    |> List.filter (fun (_,timestamp) -> timestamp > now || now - timestamp <= ValidAddressTimespan)
    |> List.shuffle
    |> List.truncate 1000

/// when the book is full: the addresses not seen for MaxSeenTimeTimestamp (never offered to connect again: take) go
let PruneInterval = Second * 60UL * 10UL

let private pruneStale now session (book:T) =
    if now >= book.lastPrune.Value && now - book.lastPrune.Value < PruneInterval then () else
    book.lastPrune.Value <- now
    Collection.getAll book.addresses session
    |> List.filter (fun (_,timestamp) -> now > timestamp && now - timestamp > MaxSeenTimeTimestamp)
    |> List.iter (fun (address,_) ->
        Collection.delete book.addresses session address
        book.count.Value <- book.count.Value - 1)

let private addInternal now address timestamp session (book:T) =
    let timestamp = if timestamp > now then now else timestamp

    match Collection.tryGet book.addresses session address with
    | None ->
        if book.count.Value >= MaxAddresses then pruneStale now session book
        // full of addresses seen lately: a new one is not kept (the known ones are still updated)
        if book.count.Value < MaxAddresses then
            Collection.put book.addresses session address (address,timestamp)
            book.count.Value <- book.count.Value + 1
    | Some (_,timestamp') when timestamp > timestamp' ->
        Collection.put book.addresses session address (address,timestamp)
    | _ -> ()

let add now address timestamp book =
    use session = DatabaseContext.createSession book.databaseContext

    addInternal now address timestamp session book

    Session.commit session

let addList now list book =
    use session = DatabaseContext.createSession book.databaseContext

    List.iter (fun (address,timestamp) -> addInternal now address timestamp session book) list

    Session.commit session

let contains address book =
    use session = DatabaseContext.createSession book.databaseContext

    Collection.containsKey book.addresses session address

let haveEnoughAddresses (_:T) =
    // TODO: check if we need more addresses
    false

let take now exclude length seeds book =
    use session = DatabaseContext.createSession book.databaseContext

    Collection.getAll book.addresses session
    |> List.filter (fun (_,timestamp) -> now - timestamp <= MaxSeenTimeTimestamp) 
    |> List.map fst
    |> List.append seeds
    |> List.distinct
    |> List.shuffle
    |> List.filter (fun address -> not <| Set.contains address exclude)
    |> List.truncate length



/// the number of addresses stored
let count (book:T) = book.count.Value
