/// Contract toolchain access for the .NET 10 node.
/// F* extraction, elaboration, compilation and hints run in zen-contract-tool.exe on Mono
/// (src/ContractTool, the unchanged code of release 1.0.13). Compiled contracts are loaded in-process.
module Infrastructure.ZFStar

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Text
open Infrastructure.LogEvent

let changeExtention extention path = Path.ChangeExtension (path, extention)

let private (/) a b = Path.Combine (a,b)

let compatibilityPath =
    (Platform.workingDirectory, "compatibility", "v0_contract_hints")
    |> Path.Combine

let z3Name =
    match Platform.platform with
    | PlatformID.MacOSX -> "z3-osx"
    | PlatformID.Unix -> "z3-linux"
    | _ -> "z3.exe"

#if DEBUG
let mutable unitTesting = false
#endif

let toolDirectory = Platform.workingDirectory / "contract-tool"
let private toolExe = toolDirectory / "zen-contract-tool.exe"

// How long one call of the tool may run (ZEN_CONTRACT_TOOL_TIMEOUT, seconds; default 600). A compile of a large contract
// takes a few minutes at most; a tool that runs past this is stuck, and is treated as a failure of the tool, not of the contract.
// (this module's (/) joins paths, so the seconds are kept apart rather than divided back)
let private timeoutSeconds =
    match Int32.TryParse (Environment.GetEnvironmentVariable "ZEN_CONTRACT_TOOL_TIMEOUT") with
    | true, s when s > 0 -> s
    | _ -> 600
let private timeoutMs = timeoutSeconds * 1000

// What one call of the tool ended in (review, 2026-11): the tool exits 0 on success and 10 when the contract itself
// is refused (the compiler's or F*'s error, as release 1.0.13 refused it in-process). Anything else (a crash, a timeout, the
// tool or Mono missing, out of memory) is a failure of the tool, which says nothing about the contract.
type private Outcome =
    | Done of string
    | Refused of string
    | Failed of string

let private runOnce (args: string list) : Outcome =
    let args =
#if DEBUG
        if unitTesting then "--unit-testing" :: (Platform.workingDirectory / "../../test-contracts") :: args else args
#else
        args
#endif
    let quote (a: string) = "\"" + a.Replace("\"", "\\\"") + "\""
    let exe, argLine =
        if Platform.isUnix then Platform.monoPath, String.concat " " (List.map quote (toolExe :: args))
        else toolExe, String.concat " " (List.map quote args)
    try
        let psi = ProcessStartInfo(exe, argLine,
                                   WorkingDirectory = toolDirectory,
                                   RedirectStandardOutput = true,
                                   RedirectStandardError = true,
                                   UseShellExecute = false)
        use p = new Process(StartInfo = psi)
        let out, err = StringBuilder(), StringBuilder()
        p.OutputDataReceived.Add(fun e -> if not (isNull e.Data) then out.AppendLine e.Data |> ignore)
        p.ErrorDataReceived.Add(fun e -> if not (isNull e.Data) then err.AppendLine e.Data |> ignore)
        if not (p.Start()) then Failed "the contract tool did not start" else
        p.BeginOutputReadLine()
        p.BeginErrorReadLine()
        if not (p.WaitForExit timeoutMs) then
            (try p.Kill true with _ -> ())
            Failed (sprintf "the contract tool ran past %d s and was stopped" timeoutSeconds)
        else
        p.WaitForExit()     // the output handlers have finished
        // the tool prints the error result on stdout and its log on stderr
        let result = out.ToString().Trim()
        match p.ExitCode with
        | 0 -> Done (out.ToString())
        | 10 ->
            eventX "contract tool {args}: the contract is refused: {error}\n{log}"
            >> setField "args" (String.concat " " (List.truncate 2 args))
            >> setField "error" result
            >> setField "log" (err.ToString().Trim())
            |> Log.info
            Refused (if result = "" then err.ToString().Trim() else result)
        | code -> Failed (sprintf "exit code %d: %s %s" code result (err.ToString().Trim()))
    with ex ->
        Failed ex.Message

/// Run the contract tool: Ok stdout, or Error when the contract is refused. A failure of the tool itself is tried once more;
/// if it fails again, a call the node's consensus depends on (critical: compile, build-active, total-queries) stops the node
/// with an error rather than judge a contract, and so a block, by a broken tool.
/// Other calls (hints for a new activation, metrics) return the error.
let private tool (critical: bool) (args: string list) : Result<string, string> =
    let verdict = function
        | Done out -> Some (Ok out)
        | Refused e -> Some (Error e)
        | Failed _ -> None
    let first = runOnce args
    match verdict first with
    | Some r -> r
    | None ->
        let why1 = match first with Failed f -> f | _ -> ""
        eventX "contract tool {args} failed (a failure of the tool, not of the contract): {why}; trying once more"
        >> setField "args" (String.concat " " (List.truncate 2 args)) >> setField "why" why1
        |> Log.warning
        let second = runOnce args
        match verdict second with
        | Some r -> r
        | None ->
            let why2 = match second with Failed f -> f | _ -> ""
            if critical then
                eventX "FATAL: the contract tool fails ({why}); the node stops rather than refuse a contract or a block for it. Check Mono and contract-tool/, then start the node again"
                >> setField "why" why2
                |> Log.error
                eprintfn "FATAL: the contract tool fails (%s); the node stops" why2
                exit 3
            else
                Error ("contract tool failed: " + why2)

let private withTempFiles (contents: string list) (f: string list -> Result<'a, string>) =
    let files = contents |> List.map (fun (c: string) -> let f = Path.GetTempFileName() in File.WriteAllText(f, c); f)
    try f files
    finally for f in files do try File.Delete f with _ -> ()

let compile (path: string) (code: string) (hints: string) rlimit (moduleName: string) : Result<unit, string> =
    let path = Path.GetFullPath path
    withTempFiles [ code; hints ] (fun files ->
        tool true ([ "compile"; path; moduleName; string (rlimit: uint32) ] @ files)
        |> Result.map ignore)

/// Build the DLL of a contract already active on the chain from its code, without verifying it again (the tool's build-active).
let buildActive (path: string) (code: string) (moduleName: string) : Result<unit, string> =
    let path = Path.GetFullPath path
    withTempFiles [ code ] (fun files ->
        tool true ([ "build-active"; path; moduleName ] @ files)
        |> Result.map ignore)

let recordHints rlimit (code: string) (moduleName: string) : Result<string, string> =
    withTempFiles [ code; "" ] (function
        | [ codeFile; outFile ] ->
            tool false [ "record-hints"; moduleName; string (rlimit: uint32); codeFile; outFile ]
            |> Result.map (fun _ -> File.ReadAllText outFile)
        | _ -> Error "record hints")

let totalQueries (hints: string) : Result<uint32, string> =
    withTempFiles [ hints ] (fun files ->
        tool true ("total-queries" :: files)
        |> Result.bind (fun out ->
            match UInt32.TryParse((out: string).Trim()) with
            | true, n -> Ok n
            | _ -> Error "total queries: invalid output"))

let calculateMetrics (hints: string) : Result<int * int, string> =
    withTempFiles [ hints ] (fun files ->
        tool false ("metrics" :: files)
        |> Result.bind (fun out ->
            match (out: string).Trim().Split(' ') with
            | [| fuel; ifuel |] -> Ok (int fuel, int ifuel)
            | _ -> Error "limits"))

let load path moduleName =
    let assemblyPath = Path.Combine(path, sprintf "%s.dll" moduleName)

    if File.Exists assemblyPath then
        try
            // .NET refuses a second assembly with the same name from another path (Mono allowed it).
            // A contract's assembly name is its hash, so an already loaded one is the same contract.
            let name = AssemblyName.GetAssemblyName assemblyPath
            AppDomain.CurrentDomain.GetAssemblies()
            |> Array.tryFind (fun a -> a.FullName = name.FullName)
            |> Option.defaultWith (fun () -> Assembly.LoadFrom assemblyPath)
            |> Ok
        with _ as ex ->
            Error ex.Message
    else
        Error "compiled contract DLL file not found"
