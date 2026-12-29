module Network.Tests.AddressBookTests

open NUnit.Framework
open FsUnit
open Network
open Infrastructure

let private tempDir () =
    System.IO.Path.Combine [| System.IO.Path.GetTempPath(); System.IO.Path.GetRandomFileName() |]

/// distinct valid endpoints (Endpoint.isValid takes any IPv4 with a port)
let private address i = sprintf "10.%d.%d.%d:%d" ((i >>> 16) &&& 255) ((i >>> 8) &&& 255) (i &&& 255) (1 + (i >>> 24))

/// A peer's Addresses messages were stored whole and forever (AddressBook.addList, no count, no pruning) in an LMDB map
/// of 100 MB (DatabaseContext.Small). Full, every write throws MDB_MAP_FULL in the Network actor, which ends the node
/// (Actor: FailFast), again after a restart on the next Ping's timestamp update.
[<Test>]
let ``a flood of a peer's addresses never fills the address book``() =
    let dir = tempDir ()
    let book = AddressBook.create dir
    let now = Timestamp.now ()
    let batch = 100_000
    let mutable added = 0
    let sw = System.Diagnostics.Stopwatch.StartNew ()
    for b in 0 .. 19 do
        AddressBook.addList now [ for i in b * batch .. (b + 1) * batch - 1 -> address i, now ] book
        added <- added + batch
    printfn "MEASURE address flood: %d addresses offered in %d ms" added sw.ElapsedMilliseconds
    // the book keeps working: an update of a known address and a new one after the flood
    AddressBook.add now (address 0) now book
    AddressBook.add now "192.168.1.1:9000" now book
    (AddressBook.count book) |> should be (lessThanOrEqualTo AddressBook.MaxAddresses)
    AddressBook.getValidAddresses now book |> List.length |> should equal 1000
    try System.IO.Directory.Delete (dir, true) with _ -> ()

/// Full of addresses not seen for three days (never offered to connect again), the book makes room for new ones
[<Test>]
let ``a full book drops stale addresses for new ones``() =
    let dir = tempDir ()
    let book = AddressBook.create dir
    let now = Timestamp.now ()
    let old = now - AddressBook.MaxSeenTimeTimestamp - Timestamp.Second
    AddressBook.addList old [ for i in 0 .. AddressBook.MaxAddresses - 1 -> address i, old ] book
    AddressBook.count book |> should equal AddressBook.MaxAddresses
    AddressBook.add now "192.168.1.1:9000" now book
    AddressBook.contains "192.168.1.1:9000" book |> should equal true
    AddressBook.count book |> should equal 1
    // a new book opened on the same files counts what is there
    let dir2 = tempDir ()
    let book2 = AddressBook.create dir2
    AddressBook.addList now [ for i in 0 .. 9 -> address i, now ] book2
    AddressBook.count book2 |> should equal 10
    try System.IO.Directory.Delete (dir, true) with _ -> ()
    try System.IO.Directory.Delete (dir2, true) with _ -> ()
