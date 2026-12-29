module Wallet.Tests.CgpCodeTests

// The mainnet CGP contract's code shipped in contract-tool/ (src/ContractTool/cgp-contract.fst) is the contract's: it hashes
// to the mainnet CGP contract's id, so the wallet can activate it before a payout (Wallet/Main.fs).

open System.IO
open NUnit.Framework
open FsUnit
open Consensus
open Consensus.Types

[<Test>]
let ``the shipped CGP code hashes to the mainnet CGP contract's id`` () =
    let rec up (d: DirectoryInfo) = if isNull d then None elif File.Exists(Path.Combine(d.FullName, "src", "ContractTool", "cgp-contract.fst")) then Some d.FullName else up d.Parent
    match up (DirectoryInfo TestContext.CurrentContext.TestDirectory) with
    | None -> Assert.Inconclusive "src/ContractTool/cgp-contract.fst not found above the test directory"
    | Some root ->
        let code = File.ReadAllText(Path.Combine(root, "src", "ContractTool", "cgp-contract.fst"))
        Contract.makeContractId Version0 code
        |> should equal (Chain.getChainParameters Chain.Main).cgpContractId
