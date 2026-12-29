module Messaging.Events

open Infrastructure.EventBus
open Consensus
open Consensus.Types

type Event = 
    | TransactionAddedToMemPool of txHash:Hash.Hash * Transaction
    | BlockAdded of (Hash.Hash * Block)
    | BlockRemoved of (Hash.Hash * Block)
    | TipChanged of BlockHeader

/// The EventBus topic of each event (its union case tag + 1, EventBus.topicOf), for actors that receive only some events
/// (Actor.createFor); a test checks them against topicOf.
module Topic =
    let transactionAddedToMemPool = 1uy
    let blockAdded = 2uy
    let blockRemoved = 3uy
    let tipChanged = 4uy
