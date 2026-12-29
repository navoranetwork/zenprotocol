module Infrastructure.Http

open FSharp.Control.Reactive
open FSharp.Data
open Infrastructure.LogEvent

type StatusCode = System.Net.HttpStatusCode

type Body = string option

type Origin =
    | Any
    | Custom of string
    | No

type Content =
    | TextContent of string
    | JsonContent of JsonValue
    | NoContent

type ReplyFunction = StatusCode -> Content -> unit
type Query = Map<string,string>

type Request =
    | Get of path : string * query : Query
    | Post of path : string * Body

type Context = Request * ReplyFunction

module Server =

    type T =
        { listener : System.Net.HttpListener
          observable : System.IObservable<Context>
          observer : System.IDisposable }
        interface System.IDisposable with
            member x.Dispose() =
                x.observer.Dispose()
                (x.listener :> System.IDisposable).Dispose()

    /// The deepest nesting of [ and { outside JSON strings, counted without recursion.
    let jsonNesting (s: string) =
        let mutable depth = 0
        let mutable deepest = 0
        let mutable inString = false
        let mutable escaped = false
        for c in s do
            if inString then
                if escaped then escaped <- false
                elif c = '\\' then escaped <- true
                elif c = '"' then inString <- false
            else
                match c with
                | '"' -> inString <- true
                | '[' | '{' ->
                    depth <- depth + 1
                    if depth > deepest then deepest <- depth
                | ']' | '}' -> depth <- depth - 1
                | _ -> ()
        deepest

    /// FSharp.Data's JsonValue.Parse recurses once per level: a body of about 35,000 '[' (35 KB) overflowed an API
    /// worker's stack and ended the process (uncatchable; fix3, 2026-11-07). No API body nests more than a few levels.
    [<Literal>]
    let MaxJsonNesting = 256

    /// The largest request body read (a block of the largest weight in hex is far below it), and the time it may take
    [<Literal>]
    let MaxBodyBytes = 33_554_432
    let private bodyTimeout = System.TimeSpan.FromSeconds 30.0

    // JSON is UTF-8 (the charset a client names is not used: naming utf-7 threw)
    let private getBody (request : System.Net.HttpListenerRequest) : Async<Result<string option, StatusCode * string>> = async {
        if not request.HasEntityBody then
            return Ok None
        elif isNull request.ContentType || not (request.ContentType.StartsWith HttpContentTypes.Json) then
            return Error (StatusCode.UnsupportedMediaType, sprintf "only %s ContentType is supported" HttpContentTypes.Json)
        elif request.ContentLength64 > int64 MaxBodyBytes then
            return Error (StatusCode.RequestEntityTooLarge, "the body is too large")
        else
            let deadline = System.DateTime.UtcNow + bodyTimeout
            let chunk : byte[] = Array.zeroCreate 65536
            use buffer = new System.IO.MemoryStream()
            let rec fill () = async {
                let read = request.InputStream.ReadAsync(chunk, 0, chunk.Length)
                let left = max 1 (int (deadline - System.DateTime.UtcNow).TotalMilliseconds)
                let! _ = System.Threading.Tasks.Task.WhenAny([| read :> System.Threading.Tasks.Task; System.Threading.Tasks.Task.Delay left |]) |> Async.AwaitTask
                if not read.IsCompleted then
                    return Some (StatusCode.RequestTimeout, "the body did not arrive in time")
                else
                    let! count = Async.AwaitTask read
                    if count = 0 then
                        return None
                    else
                        buffer.Write(chunk, 0, count)
                        if buffer.Length > int64 MaxBodyBytes then
                            return Some (StatusCode.RequestEntityTooLarge, "the body is too large")
                        else
                            return! fill ()
            }
            let! error = fill ()
            match error with
            | Some error -> return Error error
            | None ->
                buffer.Position <- 0L
                use reader = new System.IO.StreamReader(buffer, System.Text.Encoding.UTF8)
                return Ok (Some (reader.ReadToEnd()))
    }

    let private writeEmptyResponse (response : System.Net.HttpListenerResponse) (code : StatusCode) =
        response.StatusCode <- int code
        response.OutputStream.Close()

    let private handleResponse
        (contentType : string )
        (response : System.Net.HttpListenerResponse)
        (code : StatusCode)
        (text : string)
        : unit =
            try
                response.StatusCode <- int code
                response.ContentType <- contentType
                response.ContentLength64 <- int64 (System.Text.Encoding.UTF8.GetByteCount(text))
                let bytes = System.Text.Encoding.UTF8.GetBytes(text)
                response.OutputStream.Write(bytes, 0, Array.length bytes)
                response.OutputStream.Close()
            with _ ->
                if response <> null then 
                   writeEmptyResponse response StatusCode.InternalServerError
    
    let private writeTextResponse
        (response : System.Net.HttpListenerResponse)
        (code : StatusCode)
        (text : string)
        : unit =
            handleResponse HttpContentTypes.Text response code text

    let private writeJsonResponse
        (response : System.Net.HttpListenerResponse)
        (code : StatusCode)
        (json : JsonValue)
        : unit =
            let stringWriter = new System.IO.StringWriter(System.Globalization.CultureInfo.InvariantCulture)
            json.WriteTo(stringWriter, JsonSaveOptions.DisableFormatting)
            stringWriter.ToString()
            |> handleResponse HttpContentTypes.Json response code

       
    let private writeResponse (response : System.Net.HttpListenerResponse) statusCode =
        function
        | TextContent text -> writeTextResponse response statusCode text 
        | JsonContent json ->  writeJsonResponse response statusCode json
        | NoContent ->  writeEmptyResponse response statusCode

    let private invokeOnNext (FsNetMQ.Poller.Poller poller) (observer : System.IObserver<_>) context =
        poller.Run(fun () -> observer.OnNext(context))

    let private removePostfixSlash (path : string) =
        if path.EndsWith("/") then path.Substring(0, path.Length - 1)
        else path
    let private addCORS (context:System.Net.HttpListenerContext) =
        context.Response.AddHeader("Access-Control-Allow-Headers", "Origin, X-Requested-With, Content-Type, Accept")
        context.Response.AddHeader("Access-Control-Allow-Methods", "GET, POST")
        context.Response.AddHeader("Access-Control-Max-Age", "1728000")

    /// Another site's page in the user's browser asked (the browser says so in Sec-Fetch-Site). Refused when no page may use the API.
    let private fromAnotherSite (request : System.Net.HttpListenerRequest) =
        match request.Headers.["Sec-Fetch-Site"] with
        | "cross-site" | "same-site" -> true
        | _ -> false

    let private handleContext poller (origin:Origin) observer (context : System.Net.HttpListenerContext) = async {
        try
            let path = removePostfixSlash context.Request.Url.AbsolutePath
            match origin with
            | Any ->
                context.Response.AppendHeader("Access-Control-Allow-Origin", "*" )
            | Custom s ->
                context.Response.AppendHeader("Access-Control-Allow-Origin", s)
            | No ->
                ()

            let reply = writeResponse context.Response

            match context.Request.HttpMethod with
            | _ when origin = No && fromAnotherSite context.Request ->
                writeEmptyResponse context.Response StatusCode.Forbidden
            | "GET" ->
                let nameValueCollection = System.Web.HttpUtility.ParseQueryString context.Request.Url.Query
                let queryParameters =
                    nameValueCollection.AllKeys
                    |> Seq.filter (isNull >> not)
                    |> Seq.map (fun key -> key, nameValueCollection.Get(key))
                    |> Map.ofSeq

                invokeOnNext poller observer
                    (Get (path, queryParameters), reply)
            | "POST" ->
                let! body = getBody context.Request
                match body with
                | Ok (Some text) when jsonNesting text > MaxJsonNesting ->
                    writeTextResponse context.Response StatusCode.BadRequest
                        (sprintf "the body nests more than %d levels" MaxJsonNesting)
                | Ok body ->
                    invokeOnNext poller observer
                        (Post(path, body), reply)
                | Error (code, error) ->
                    writeTextResponse context.Response code error
            | "OPTIONS" ->
                match origin with
                | No ->
                    ()
                | _ ->
                    addCORS context
                writeEmptyResponse context.Response StatusCode.Accepted
            | _ ->
                writeEmptyResponse context.Response StatusCode.MethodNotAllowed
        with error ->
            // before, any of these ended the node: a body cut off, a charset that is not there, a client that went away
            eventX "Http: a request failed: {error}"
            >> setField "error" error.Message
            |> Log.debug
            try
                context.Response.StatusCode <- int StatusCode.BadRequest
                context.Response.Close ()
            with _ -> ()
    }

    /// Accepts requests one after another and handles each by itself, so a slow one does not hold the others.
    let private subscribe poller (origin:Origin) (listener:System.Net.HttpListener) observer =
        let source = new System.Threading.CancellationTokenSource()
        Async.Start(
            async {
                while not source.IsCancellationRequested && listener.IsListening do
                    try
                        let! context = Async.FromBeginEnd(listener.BeginGetContext, listener.EndGetContext)
                        Async.Start (handleContext poller origin observer context, source.Token)
                    with error ->
                        if not source.IsCancellationRequested && listener.IsListening then
                            eventX "Http: a connection could not be accepted: {error}"
                            >> setField "error" error.Message
                            |> Log.warning
                            do! Async.Sleep 100
            }, source.Token)
             
        { new System.IDisposable with
           member this.Dispose() = source.Cancel() }

    let create poller origin address =
        let listener = new System.Net.HttpListener()
        listener.Prefixes.Add(sprintf "http://%s/" address)
        let observable =
            Observable.publish
                {
                    new System.IObservable<_> with
                        member this.Subscribe(observer : System.IObserver<_>) = subscribe poller origin listener observer
                }

        listener.Start()
        let observer = Observable.connect observable
        { listener = listener
          observable = observable
          observer = observer }

    let observable (agent : T) = agent.observable
