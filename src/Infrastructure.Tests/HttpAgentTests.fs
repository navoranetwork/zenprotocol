module Infrastructure.Tests.HttpAgentTests

open NUnit.Framework
open FsUnit
open FsNetMQ
open Infrastructure
open Infrastructure.Http
open FSharp.Control.Reactive
open FSharp.Data
open System.Net

module Actor = FsNetMQ.Actor 

let runServer _ =     
    Actor.create (fun shim ->
        let threadId = System.Threading.Thread.CurrentThread.ManagedThreadId
        use poller = Poller.create ()
        use observer = Poller.registerEndMessage poller shim
        
        use httpAgent = Server.create poller No "127.0.0.1:45123"
        
        use observer = 
            Server.observable httpAgent |>
            Observable.subscribeWithError (fun (request,reply) -> 
                System.Threading.Thread.CurrentThread.ManagedThreadId |> should equal threadId
            
                match request with             
                | Get ("/hello", _) ->                                                            
                    reply StatusCode.OK (TextContent "get")
                    
                | Get ("/json", _) ->                                    
                    reply StatusCode.OK (JsonContent (JsonValue.Parse """{"balance":100}"""))                                                                                                  
                                                           
                | Post (path, body) ->                
                    path |> should equal "/hello"
                    body |> should equal (Some "[0,1,2]")
                                                            
                    reply StatusCode.OK (TextContent "post")
                | _ -> 
                    reply StatusCode.NotFound NoContent                                                                     
            ) (fun error -> 
                printfn "error %A" error
                raise error    
            )
        
        Actor.signal shim
        Poller.run poller        
    )

[<Test;IgnoreAttribute("Currently flapping")>]
let ``sending get request``() =
    use agent = runServer ()
    
    let result = Http.RequestString "http://127.0.0.1:45123/hello/"
    
    result |> should equal "get"
    
[<Test;IgnoreAttribute("Currently flapping")>]
let ``post json body`` () = 
    use agent = runServer ()

    use client = new System.Net.WebClient()
    
    client.Headers.Set(HttpRequestHeader.ContentType, "application/json")
  
    let result = client.UploadString ("http://127.0.0.1:45123/hello/", "[0,1,2]")
    
    result |> should equal "post"

[<Test;IgnoreAttribute("Currently flapping")>]
let ``using unsupported content type``() =
    use agent = runServer ()
        
    use client = new System.Net.WebClient()
        
    client.Headers.Set(HttpRequestHeader.ContentType, "application/xml")      
  
    try 
        client.UploadString ("http://127.0.0.1:45123/hello/", "[0,1,2]") |> ignore
    //failwith "expecting an exception"
    with 
    | :? WebException as ex -> 
        (ex.Response :?> HttpWebResponse).StatusCode |> should equal StatusCode.UnsupportedMediaType

   
[<Test;IgnoreAttribute("Currently flapping")>]
let ``json response``() = 
    use agent = runServer ()
       
    let result = Http.RequestString "http://127.0.0.1:45123/json"
       
    result |> should equal """{"balance":100}"""
   
[<Test;IgnoreAttribute("Currently flapping")>]
let ``mutliple requests``() =              
    use agent = runServer ()
    Http.RequestString "http://127.0.0.1:45123/hello/"  |> ignore        
    
    use client = new System.Net.WebClient()        
    client.Headers.Set(HttpRequestHeader.ContentType, "application/json")
  
    client.UploadString ("http://127.0.0.1:45123/hello/", "[0,1,2]") |> ignore

        
    Http.RequestString "http://127.0.0.1:45123/hello/"  |> ignore
    Http.RequestString "http://127.0.0.1:45123/hello/"  |> ignore
    Http.RequestString "http://127.0.0.1:45123/hello/"  |> ignore

/// Requests that ended the node: a body cut off in the middle, a charset that is not there. And one that sends its body slowly does
/// not hold the others.
[<Test>]
let ``a broken or a slow request does not stop the server or hold another``() =
    let port = 45137
    use agent =
        Actor.create (fun shim ->
            use poller = Poller.create ()
            use observer = Poller.registerEndMessage poller shim
            use httpAgent = Server.create poller Any (sprintf "127.0.0.1:%d" port)
            use observer =
                Server.observable httpAgent
                |> Observable.subscribe (fun (request, reply) ->
                    match request with
                    | Post (_, Some body) -> reply StatusCode.OK (TextContent body)
                    | _ -> reply StatusCode.OK (TextContent "get"))
            Actor.signal shim
            Poller.run poller)
    let connect () = new System.Net.Sockets.TcpClient("127.0.0.1", port)
    let write (client: System.Net.Sockets.TcpClient) (text: string) =
        let bytes = System.Text.Encoding.ASCII.GetBytes text
        client.GetStream().Write (bytes, 0, bytes.Length)
    let post contentType length body =
        sprintf "POST /x HTTP/1.1\r\nHost: 127.0.0.1:%d\r\nContent-Type: %s\r\nContent-Length: %d\r\nConnection: close\r\n\r\n%s" port contentType length body
    let answer (client: System.Net.Sockets.TcpClient) =
        client.ReceiveTimeout <- 10000
        use reader = new System.IO.StreamReader(client.GetStream())
        reader.ReadToEnd()
    // cut off
    (use client = connect () in write client (post "application/json" 100 "[1,"); client.Client.Shutdown System.Net.Sockets.SocketShutdown.Send; System.Threading.Thread.Sleep 200)
    // slow: stays open, its body not complete
    use slow = connect ()
    write slow (post "application/json" 100 "[1,")
    // a charset the runtime refuses: read as UTF-8
    (use client = connect () in write client (post "application/json; charset=utf-7" 7 "[1,2,3]"); (answer client).Contains "[1,2,3]" |> should equal true)
    // too large by its own word
    (use client = connect () in write client (post "application/json" 999999999 ""); (answer client).Contains "413" |> should equal true)
    (use client = connect () in write client (post "application/json" 3 "[1]"); (answer client).Contains "[1]" |> should equal true)
