module Infrastructure.EventBus.Tests

open NUnit.Framework
open FsUnit
open FsNetMQ
open Infrastructure

module Actor = FsNetMQ.Actor

type Messages =
    | Hello
    | World of string

[<Test>]
let ``send and recv message`` () =
    use brokerActor = Actor.create (fun shim ->
        use poller = Poller.create ()
        use observer = Poller.registerEndMessage poller shim

        use broker = EventBus.Broker.create poller "test" None

        Actor.signal shim
        Poller.run poller
    )

    use pubActor = Actor.create (fun shim ->
        Actor.signal shim

        System.Threading.Thread.Sleep 10
        use publisher = Publisher.create<Messages> "test"
        Publisher.publish publisher (World "Hello")

        // Wait for signal to exit
        Frame.recv shim |> ignore
    )

    use poller = Poller.create ()
    use agent = EventBus.Agent.create<Messages> poller "test"
    use observer =
        EventBus.Agent.observable agent
        |> Observable.subscribe (fun msg ->
            Poller.stop poller
            msg |> should equal (World "Hello"))

    Poller.run poller


[<Test>]
let ``an event's topic is its union case tag + 1`` () =
    EventBus.topicOf Hello |> should equal 1uy
    EventBus.topicOf (World "x") |> should equal 2uy
    EventBus.topicOf "not a union" |> should equal 0uy

[<Test>]
let ``an agent subscribed to some topics receives only those events`` () =
    use brokerActor = Actor.create (fun shim ->
        use poller = Poller.create ()
        use observer = Poller.registerEndMessage poller shim

        use broker = EventBus.Broker.create poller "topics" None

        Actor.signal shim
        Poller.run poller
    )

    use pubActor = Actor.create (fun shim ->
        Actor.signal shim

        System.Threading.Thread.Sleep 50
        use publisher = Publisher.create<Messages> "topics"
        // a Hello first: an agent that receives it fails the test
        Publisher.publish publisher Hello
        Publisher.publish publisher (World "only this one")

        // Wait for signal to exit
        Frame.recv shim |> ignore
    )

    use poller = Poller.create ()
    use agent = EventBus.Agent.createFor<Messages> poller "topics" (Some [ EventBus.topicOf (World "") ])
    let received = System.Collections.Generic.List<Messages>()
    use observer =
        EventBus.Agent.observable agent
        |> Observable.subscribe (fun msg ->
            received.Add msg
            Poller.stop poller)

    Poller.run poller
    List.ofSeq received |> should equal [ World "only this one" ]
