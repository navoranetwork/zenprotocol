module Api.Main

open Api
open FsNetMQ
open Infrastructure
open Messaging.Services.Network
open Messaging.Events
open FSharp.Control

type State = Server.T

let eventHandler event (state:State) =
    match event with
    | TipChanged _ ->
        state.templateCache.newTip()
        state
    | _ -> state

let main chain busName bind origin isRemote =
    // only TipChanged (eventHandler ignores the rest): the API's single thread no longer unpickles every block
    Actor.createFor<unit,unit,Event,State> busName "Api" (Some [ Topic.tipChanged ]) (fun poller _ ebObservable ->            
        let server = Server.create chain poller busName bind origin isRemote
                
        let ebObservable = 
            ebObservable
            |> Observable.map eventHandler

        let httpObservable = 
            Server.observable server
            
        let observable =              
            ebObservable
            |> Observable.merge httpObservable             
            |> Observable.scan (fun state handler -> handler state) server        
    
        Disposables.toDisposable server, observable
    )