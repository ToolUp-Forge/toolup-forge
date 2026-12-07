namespace ToolUp.Webhooks.Server

open System.Collections.Concurrent
open ToolUp.Webhooks

/// Dev / single-instance `IWebhookDedupStore`. Holds claimed
/// `(kind, key)` pairs in process memory — correct for a single node,
/// NOT durable across restarts or shared across replicas. A claim held
/// when the process dies is forgotten with it, so the provider's retry
/// is processed. A multi-instance deployment supplies a durable
/// implementation with no change to the route or handler code.
type InMemoryWebhookDedupStore() =
    let seen = ConcurrentDictionary<string, byte>()

    interface IWebhookDedupStore with
        member _.TryClaim(kind, eventId) = async { return seen.TryAdd(kind + ":" + eventId, 0uy) }

        member _.Release(kind, eventId) = async { seen.TryRemove(kind + ":" + eventId) |> ignore }