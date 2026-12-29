module Wallet.Tests.CgpActivationTests

// Keeping the CGP contract active for the payout (Wallet/Main.fs): when the wallet looks, and what it does. Activation at block n for b blocks gives expiry n + b - 1; an extension by b moves the expiry by b - 1;
// a contract is removed at its expiry block, so it must reach payout + cgpBlocksAfterPayout.

open NUnit.Framework
open FsUnit
open Wallet.Main

let payout = 1_060_100ul
let now = payout - cgpLeadBlocks
let target = payout + cgpBlocksAfterPayout

[<Test>]
let ``not active: activated with the code, until a few blocks after the payout`` () =
    match cgpActionFor now payout None with
    | Activate b ->
        // mined at now + 1 at the earliest: still active at the target
        (now + 1ul) + b - 1ul |> should be (greaterThan target)
        // and only a few blocks more
        (now + 1ul) + b - 1ul |> should be (lessThanOrEqualTo (target + 2ul))
    | other -> failwithf "expected Activate, got %A" other

[<Test>]
let ``active past the payout and the few blocks after: nothing to do`` () =
    cgpActionFor now payout (Some (target + 1ul)) |> should equal NoAction

[<Test>]
let ``active but expiring before the payout: extended past it`` () =
    match cgpActionFor now payout (Some (payout - 10ul)) with
    | Extend b -> (payout - 10ul) + b - 1ul |> should be (greaterThan target)
    | other -> failwithf "expected Extend, got %A" other

[<Test>]
let ``expiring exactly at the target: extended (removed at its expiry block)`` () =
    match cgpActionFor now payout (Some target) with
    | Extend b -> target + b - 1ul |> should be (greaterThan target)
    | other -> failwithf "expected Extend, got %A" other

[<Test>]
let ``the payout block to prepare: from the lead until one block can still be mined before it`` () =
    let chain = Consensus.Chain.mainParameters
    let at now = cgpPayoutToPrepare chain 95ul now
    chain.intervalLength |> should equal 10000ul
    chain.coinbaseMaturity |> should equal 100ul
    at 1_080_000ul |> should equal (None: uint32 option)
    at 1_080_004ul |> should equal (None: uint32 option)
    at 1_080_005ul |> should equal (Some 1_080_100ul)
    at 1_080_050ul |> should equal (Some 1_080_100ul)
    at 1_080_098ul |> should equal (Some 1_080_100ul)
    at 1_080_099ul |> should equal (None: uint32 option)
    at 1_080_100ul |> should equal (None: uint32 option)
    at 1_085_000ul |> should equal (None: uint32 option)
    at 1_089_999ul |> should equal (None: uint32 option)
    // every block a stand-by looks at is one the first node looked at before
    cgpPayoutToPrepare chain 60ul 1_080_039ul |> should equal (None: uint32 option)
    cgpPayoutToPrepare chain 60ul 1_080_040ul |> should equal (Some 1_080_100ul)
