module Blockchain.Tests.CgpPayoutTests

// The CGP payout fix (docs/CGP-PAYOUT.md): which payout transactions the node refuses and drops while the next block is a
// payout block. Only the canonical right payout counts: a transaction whose only witness is one CGP execution with exactly the
// vote winner's outputs ("due"). Any other transaction that executes the CGP contract is "wrong".

open NUnit.Framework
open FsUnit
open Consensus
open Consensus.Types

let chain = Chain.getChainParameters Chain.Main

let winner = PK (Hash.compute "winner"B)
let other = PK (Hash.compute "someone else"B)
let zp amount = { asset = Asset.Zen; amount = amount }
let token = Asset.defaultOf (ContractId (1u, Hash.compute "token"B))

let due = [ { lock = winner; spend = zp 200_000_000UL }; { lock = winner; spend = { asset = token; amount = 5UL } } ]

let witness contractId outputs =
    ContractWitness {
        contractId = contractId
        command = "Payout"
        messageBody = CGP.Contract.createPayoutMsgBody outputs
        stateCommitment = NotCommitted
        beginInputs = 0u
        beginOutputs = 0u
        inputsLength = 0u
        outputsLength = 0u
        signature = None
        cost = 0UL
    }

let transaction witnesses =
    Transaction.toExtended { version = Version0; inputs = []; outputs = []; witnesses = witnesses; contract = None }

let payout outputs = transaction [ witness chain.cgpContractId outputs ]

let isWrong = Blockchain.Handler.isWrongPayout chain due

[<Test>]
let ``the winner's payout is not wrong`` () =
    payout due |> isWrong |> should equal false

[<Test>]
let ``the winner's outputs in another order are not wrong`` () =
    payout (List.rev due) |> isWrong |> should equal false

[<Test>]
let ``one kalapa less is wrong`` () =
    payout [ { lock = winner; spend = zp 199_999_999UL }; List.item 1 due ] |> isWrong |> should equal true

[<Test>]
let ``one kalapa more is wrong`` () =
    payout [ { lock = winner; spend = zp 200_000_001UL }; List.item 1 due ] |> isWrong |> should equal true

[<Test>]
let ``another recipient is wrong`` () =
    payout (due |> List.map (fun o -> { o with lock = other })) |> isWrong |> should equal true

[<Test>]
let ``a missing output is wrong`` () =
    payout [ List.head due ] |> isWrong |> should equal true

[<Test>]
let ``an extra output is wrong`` () =
    payout (due @ [ { lock = other; spend = zp 1UL } ]) |> isWrong |> should equal true

[<Test>]
let ``a CGP execution without outputs is wrong`` () =
    payout [] |> isWrong |> should equal true

[<Test>]
let ``a transaction that does not execute the CGP contract is never a wrong payout`` () =
    transaction [] |> isWrong |> should equal false
    transaction [ witness (ContractId (Version0, Hash.compute "another contract"B)) [] ] |> isWrong |> should equal false

[<Test>]
let ``the right payout with a second CGP execution in the same transaction is wrong`` () =
    // a block may hold only one CGP execution ("Multiple payout Txs"), so this transaction would make the payout block invalid
    transaction [ witness chain.cgpContractId due; witness chain.cgpContractId [] ] |> isWrong |> should equal true
    transaction [ witness chain.cgpContractId due; witness chain.cgpContractId due ] |> isWrong |> should equal true

[<Test>]
let ``the right payout with another contract's execution in the same transaction is wrong`` () =
    // the other contract could fail later (in the template, at another time) and take the payout with it
    transaction [ witness chain.cgpContractId due; witness (ContractId (Version0, Hash.compute "another contract"B)) [] ]
    |> isWrong |> should equal true

[<Test>]
let ``the right payout with a signature in the same transaction is wrong`` () =
    // a signed input belongs to someone who can spend it elsewhere first
    let secretKey, publicKey = Crypto.KeyPair.create ()
    let pk = PKWitness (TxHash, publicKey, Crypto.sign secretKey (Hash.compute "anything"B))
    transaction [ witness chain.cgpContractId due; pk ] |> isWrong |> should equal true

[<Test>]
let ``only the canonical payout is right`` () =
    Blockchain.Handler.isRightPayout chain due (payout due) |> should equal true
    Blockchain.Handler.isRightPayout chain due (payout []) |> should equal false
    Blockchain.Handler.isRightPayout chain due (transaction []) |> should equal false
