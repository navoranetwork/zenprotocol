module Blockchain.ActiveContractSetRepository

open DataAccess
open DatabaseContext
open Consensus
open Consensus.Types
open ActiveContractSet
open Infrastructure
open Infrastructure.LogEvent

/// A contract whose DLL is missing is built again from the code stored with it, so a node never has to run a DLL it did
/// not build itself: Docker/load-snapshot.sh deletes the DLLs that come in a snapshot, and the node rebuilds them here
/// at start. The code must hash to the contract id (the id is the hash of the version and the code), else the node stops.
/// The contract was verified by every node when it was activated, so it is only extracted and compiled here (the tool's
/// build-active, F* with --lax): verifying it again would need its original hints and can fail on Z3 limits.
/// Also used when a reorg brings back a contract that had expired (BlockHandler.loadContract).
let buildIfMissing (contractPath:string) (contractId:ContractId) (code:string) =
    let (ContractId (version, contractHash)) = contractId
    let moduleName = Contract.getModuleName contractHash
    if System.IO.File.Exists (System.IO.Path.Combine (contractPath, moduleName + ".dll")) then () else
    if Contract.makeContractId version code <> contractId then
        failwithf "contract %s: the stored code does not hash to its id" contractId.AsString
    eventX "Building contract {id} from its code (no DLL)" >> setField "id" contractId.AsString |> Log.info
    match Infrastructure.ZFStar.buildActive contractPath code moduleName with
    | Ok () -> ()
    | Error e -> failwithf "contract %s: could not build it from its code: %s" contractId.AsString e

let get session =
    let contracts =
        Collection.getAll session.context.activeContractSet session.session
        |> List.map (fun contractKey ->
            buildIfMissing session.context.contractPath contractKey.contractId contractKey.code
            match Contract.load session.context.contractPath contractKey.expiry contractKey.code contractKey.contractId with
            | Ok contract -> contract
            | Error error -> failwithf "fail to load contract on startup %A" error)

    ActiveContractSet.load contracts

let save session ((_,changes):ActiveContractSet.T) =
    Map.iter (fun contractId change ->
        let cHash = ContractId.contractHash contractId

        match change with
        | Updated contract -> Collection.put session.context.activeContractSet session.session cHash contract
        | Expired -> Collection.delete session.context.activeContractSet session.session cHash) changes