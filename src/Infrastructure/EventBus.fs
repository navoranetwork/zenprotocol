module Infrastructure.EventBus

open FsNetMQ
open MBrace.FsPickler

let binarySerializer = FsPickler.CreateBinarySerializer()

// Topics: every event goes out as one frame, a topic byte and then the pickled event; the topic is the event's union case
// tag + 1 (0 for a type that is not a union). A subscriber may subscribe to some topics only (ZeroMQ filters on the
// frame's first bytes), so an actor no longer unpickles events it ignores. Before (2026-11-06): every actor unpickled
// every event, a full block on every BlockAdded: 5-6 copies of a 67,833-transaction block's objects per receiving node
// (about 175 MB each) and about 0.3 s per block on the API's single thread (independent analysis of the lab soak run).
let private tagReaders = System.Collections.Concurrent.ConcurrentDictionary<System.Type, obj -> int>()

let topicOf<'a> (msg: 'a) : byte =
    let t = typeof<'a>
    if Microsoft.FSharp.Reflection.FSharpType.IsUnion t then
        let read = tagReaders.GetOrAdd(t, System.Func<System.Type, obj -> int>(fun t -> Microsoft.FSharp.Reflection.FSharpValue.PreComputeUnionTagReader t))
        byte (read (box msg) + 1)
    else 0uy

let private framed<'a> (msg: 'a) : byte[] =
    Array.append [| topicOf msg |] (binarySerializer.Pickle<'a> msg)

let private unframed<'a> (bytes: byte[]) : 'a =
    binarySerializer.UnPickle<'a> (Array.sub bytes 1 (bytes.Length - 1))

/// None: every topic; Some topics: only those (Some []: none)
let private subscribeTo socket (topics: byte list option) =
    match topics with
    | None -> Socket.subscribe socket ""
    | Some topics -> for t in topics do Socket.subscribe socket (string (char t))

let private getPublisherAddress name =
    sprintf "inproc://%s-pub" name

let private getSubscriberAddress name =
    sprintf "inproc://%s-sub" name

module Broker =
    type Broker = {
        subscriber: Socket.T;
        publisher: Socket.T;
        poller: Poller.T;
        observer: System.IDisposable
    }

    type T =
        | Broker of Broker
        interface System.IDisposable with
            member x.Dispose () =
                match x with
                | Broker broker ->
                    broker.observer.Dispose ()
                    // the poller may be disposed already (it is disposed first when its loop ends: NetMQ's order)
                    try Poller.removeSocket broker.poller broker.subscriber with :? System.ObjectDisposedException -> ()
                    (broker.publisher :> System.IDisposable).Dispose ()
                    (broker.subscriber :> System.IDisposable).Dispose ()

    let create poller name publisherAddress =
        let publisher = Socket.pub ()
        Options.setSendHighWatermark publisher 0 |> ignore
        Socket.bind publisher (getPublisherAddress name)
        Option.iter (fun publisherAddress -> Socket.bind publisher publisherAddress) publisherAddress

        let subscriber = Socket.sub ()
        Options.setRecvHighwatermark subscriber 0 |> ignore
        Socket.bind subscriber (getSubscriberAddress name)

        Socket.subscribe subscriber ""

        let observer =
            Poller.addSocket poller subscriber
            |> Observable.subscribe (fun _ ->
                let msg = Multipart.recv subscriber
                Multipart.send publisher msg)

        Broker {
            publisher=publisher;
            subscriber=subscriber;
            observer=observer;
            poller=poller;
        }

module Subscriber =
    type Subscriber<'event> =
        | Subscriber of Socket.T
        interface System.IDisposable with
            member x.Dispose () =
                let (Subscriber subscriber) = x
                (subscriber :> System.IDisposable).Dispose ()

    let create<'event> name : Subscriber<'event> =
        let subscriber = Socket.sub ()
        Options.setRecvHighwatermark subscriber 0 |> ignore

        Socket.subscribe subscriber ""
        Socket.connect subscriber (getPublisherAddress name)

        Subscriber subscriber

    let createByAddress<'event> address : Subscriber<'event> =
        let subscriber = Socket.sub ()
        Options.setRecvHighwatermark subscriber 0 |> ignore

        Socket.subscribe subscriber ""
        Socket.connect subscriber address

        Subscriber subscriber

    let recv<'event> (Subscriber subscriber:Subscriber<'event>) : 'event =
        SingleFrame.recv subscriber
        |> unframed<'event>

    let tryRecv<'event> (Subscriber subscriber:Subscriber<'event>) timeout : 'event option =
        SingleFrame.tryRecv subscriber timeout
        |> Option.map (unframed<'event>)

module Agent =
    type Agent<'a> = {
        subscriber: Socket.T;
        poller: Poller.T;
        observable: System.IObservable<'a>;
        observer: System.IDisposable;
    }

    type T<'a> =
        | Agent of Agent<'a>
        interface System.IDisposable with
            member x.Dispose () =
                match x with
                | Agent agent ->
                    // the poller may be disposed already (it is disposed first when its loop ends: NetMQ's order)
                    try Poller.removeSocket agent.poller agent.subscriber with :? System.ObjectDisposedException -> ()
                    agent.observer.Dispose()
                    (agent.subscriber :> System.IDisposable).Dispose ()

    let createByAddressFor<'a> poller address (topics: byte list option) =
        let subscriber = Socket.sub ()
        Options.setRecvHighwatermark subscriber 0 |> ignore
        subscribeTo subscriber topics
        Socket.connect subscriber address

        let observable =
            Poller.addSocket poller subscriber
            |> Observable.map (fun _ ->
                SingleFrame.recv subscriber
                |> unframed<'a>
            )
            |> FSharp.Control.Reactive.Observable.publish

        let observer = FSharp.Control.Reactive.Observable.connect observable

        let agent = {
            subscriber=subscriber;
            poller = poller;
            observable = observable;
            observer = observer;
        }

        Agent agent

    let createByAddress<'a> poller address = createByAddressFor<'a> poller address None

    let createFor<'a> poller name topics = createByAddressFor<'a> poller (getPublisherAddress name) topics

    let create<'a> poller name = createFor<'a> poller name None

    let observable (Agent agent) = agent.observable

module Publisher =
    type T<'a> =
        | Publisher of Socket.T
        interface System.IDisposable with
            member x.Dispose () =
                match x with
                | Publisher socket ->
                    (socket :> System.IDisposable).Dispose ()

    let create<'a> name : T<'a> =
         let publisher = Socket.pub ()
         Options.setSendHighWatermark publisher 0 |> ignore
         Socket.connect publisher (getSubscriberAddress name)

         Publisher publisher

    let publish :(T<'a> -> 'a -> unit) = fun (Publisher socket) msg ->
        framed<'a> msg
        |> Frame.send socket
