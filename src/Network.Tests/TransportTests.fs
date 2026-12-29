module Network.Tests.TransportTests

open NUnit.Framework
open FsUnit
open FsNetMQ
open Network
open Network.Transport
open Network.Tests

open TransportHelper

[<Test>]
let ``Two peers connect to each other``() =
    use host = startHost ()
    use peer = startPeer ()

    waitForAcceptedMessage host 100<milliseconds>
    waitForConnectedMessage peer 100<milliseconds>

[<Test>]
let ``multiple peers connecting to host`` () =
    use host = startHost ()
    use peer = startPeer ()

    waitForAcceptedMessage host 100<milliseconds>
    waitForConnectedMessage peer 100<milliseconds>

    let peer2 = startPeer ()

    waitForAcceptedMessage host 100<milliseconds>
    waitForConnectedMessage peer2 100<milliseconds>

[<Test;IgnoreAttribute("Too long for CI")>]
let ``peer reconnect when other peer is down``()=
    let host = startHost ()
    use peer = startPeer ()
    let connector = Connector.create (seq {yield address}) 1

    System.Threading.Thread.Sleep (100)

    waitForConnectedMessage peer 100<milliseconds>
    let connector = Connector.connected connector address

    // Killing host
    stopPeer host

    waitForDisconnectedMessage peer 25000<milliseconds>

    // Starting a new host
    use host2 = startHost ()

    Connector.disconnected connector address
    |> Connector.connect peer addressBook 1UL
    |> ignore

    waitForConnectedMessage peer 25000<milliseconds>

[<Test>]
let ``relay address relay only to two peers``() =
    use host = startHost ()
    use peer1 = startPeer ()
    use peer2 = startPeer ()
    use peer3 = startPeer ()

    waitForAcceptedMessage host 100<milliseconds>
    waitForAcceptedMessage host 100<milliseconds>
    waitForAcceptedMessage host 100<milliseconds>

    waitForConnectedMessage peer1 100<milliseconds>
    waitForConnectedMessage peer2 100<milliseconds>
    waitForConnectedMessage peer3 100<milliseconds>

    Transport.publishAddresses host 1ul (Serialization.Address.serialize ("127.0.0.1:5555",0UL))

    let a1 = tryRecvAddress peer1 100<milliseconds>
    let a2 = tryRecvAddress peer2 100<milliseconds>
    let a3 = tryRecvAddress peer3 100<milliseconds>

    let addresses =
        [a1;a2;a3]
        |> Seq.choose id
        |> List.ofSeq


    addresses |> should equal ["127.0.0.1:5555",0UL;"127.0.0.1:5555",0UL]

[<Test>]
let ``sending and receiving address book``() =
    let addresses = [ "127.0.0.1:6666",0UL; "127.0.0.1:6667",0UL]

    use host = startHost ()
    use peer = startPeer ()

    waitForAcceptedMessage host 100<milliseconds>

    let hostId = recvConnectedMessage peer 100<milliseconds>
    Transport.getAddresses peer hostId

    let peerId = recvGetAddresses host 100<milliseconds>
    Transport.sendAddresses host peerId 2ul (Serialization.Addresses.serialize addresses)

    let addresses' = recvAddresses peer 100<milliseconds>

    addresses' |> should equal addresses

/// A peer that asks for blocks and does not read them: every reply was queued, so small requests filled the memory. It gets at most
/// Peer.MaxUnreadReplies before it answers a ping.
[<Test>]
let ``replies to a peer that does not read them are limited``() =
    use host = startHost ()
    use socket = Socket.peer ()
    // connects and says Hello; nothing answers the host's pings after that
    Peer.connect socket 0ul address 7ul |> ignore
    let peerId =
        match Transport.tryRecv host 1000<milliseconds> with
        | Some (InProcMessage.Accepted peerId) -> peerId
        | msg -> failwithf "not accepted: %A" msg
    let size = 4_000_000
    let block : byte[] = Array.zeroCreate size
    for _ in 1 .. 40 do Transport.sendBlock host peerId block
    let blocks = ref 0
    use poller = Poller.create ()
    use observer =
        Poller.addSocket poller socket
        |> Observable.subscribe (fun _ ->
            RoutingId.get socket |> ignore
            match Message.recv socket with
            | Some (Message.Block _) -> blocks.Value <- blocks.Value + 1
            | _ -> ())
    use stop = Poller.addTimer poller (Timer.create 5000<milliseconds>) |> Observable.subscribe (fun _ -> Poller.stop poller)
    Poller.run poller
    blocks.Value |> should equal (int (Peer.MaxUnreadReplies / int64 size))

/// A peer that reads gets every block, however many bytes they are together (its Pongs free the limit)
[<Test>]
let ``a peer that reads gets every reply``() =
    use host = startHost ()
    use peer = startPeer ()
    let peerId =
        match Transport.tryRecv host 1000<milliseconds> with
        | Some (InProcMessage.Accepted peerId) -> peerId
        | msg -> failwithf "not accepted: %A" msg
    waitForConnectedMessage peer 1000<milliseconds>
    let block : byte[] = Array.zeroCreate 4_000_000
    let mutable blocks = 0
    // 20 at a time, as a syncing node asks
    for _ in 1 .. 3 do
        let batch = 15
        for _ in 1 .. batch do Transport.sendBlock host peerId block
        // the host pings after each 4 MB and the peer tells its own side (UpdateAddressTimestamp) on every ping: those are skipped
        let mutable got = 0
        while got < batch do
            match Transport.tryRecv peer 5000<milliseconds> with
            | Some (InProcMessage.Block _) -> got <- got + 1
            | Some (InProcMessage.UpdateAddressTimestamp _) -> ()
            | msg -> failwithf "no block: %A" (Option.map (fun m -> m.GetType().Name) msg)
        blocks <- blocks + got
        System.Threading.Thread.Sleep 300
    blocks |> should equal 45
