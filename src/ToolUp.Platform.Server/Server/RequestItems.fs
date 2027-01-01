// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform

open System
open System.Collections.Generic
open Microsoft.AspNetCore.Http

/// Typed key for a per-request value carried in `HttpContext.Items`.
///
/// The phantom type parameter `'T` binds writers and readers to one value type
/// while preserving the underlying `HttpContext.Items` dictionary key (typically
/// a string literal, so external callers inspecting `HttpContext.Items` observe
/// identical runtime behaviour).
[<Struct>]
type RequestItemKey<'T> =
    private
    | RequestItemKey of key: obj

    /// The underlying dictionary key stored in `HttpContext.Items`.
    member this.RawKey: obj =
        let (RequestItemKey k) = this
        k

/// Typed read, write, and removal helpers for `HttpContext.Items`.
///
/// All server-side reads and writes of `HttpContext.Items` go through this module
/// rather than ad-hoc string-keyed boxing and casts. `tryGet` / `tryGetFrom`
/// always perform a runtime type test and return `None` — never throwing
/// `InvalidCastException` — if a foreign caller stamped a different runtime type
/// under the same underlying key.
[<RequireQualifiedAccess>]
module RequestItems =

    /// Create a typed request-item key backed by the exact string `key`.
    let create<'T> (key: string) : RequestItemKey<'T> =
        if String.IsNullOrWhiteSpace key then
            invalidArg (nameof key) "Request item key must not be null or whitespace."

        RequestItemKey(box key)

    /// Create a typed request-item key backed by a fresh private object identity,
    /// for request-scoped state that is never looked up by string name.
    let createUnique<'T> () : RequestItemKey<'T> = RequestItemKey(obj ())

    /// Store `value` under `key` in a request-items dictionary.
    let setIn (items: IDictionary<obj, obj>) (key: RequestItemKey<'T>) (value: 'T) : unit =
        items[key.RawKey] <- box value

    /// Read the value stored under `key` in a request-items dictionary, returning
    /// `None` when absent or when the stored runtime value is not of type `'T`.
    let tryGetFrom (items: IDictionary<obj, obj>) (key: RequestItemKey<'T>) : 'T option =
        match items.TryGetValue key.RawKey with
        | true, (:? 'T as value) -> Some value
        | _ -> None

    /// Remove any entry stored under `key` in a request-items dictionary.
    let removeFrom (items: IDictionary<obj, obj>) (key: RequestItemKey<'T>) : unit = items.Remove key.RawKey |> ignore

    /// Store `value` under `key` on `ctx.Items`.
    let set (ctx: HttpContext) (key: RequestItemKey<'T>) (value: 'T) : unit = setIn ctx.Items key value

    /// Read the value stored under `key` on `ctx.Items`, returning `None` when
    /// absent or when the stored runtime value is not of type `'T`.
    let tryGet (ctx: HttpContext) (key: RequestItemKey<'T>) : 'T option = tryGetFrom ctx.Items key

    /// Remove any entry stored under `key` on `ctx.Items`.
    let remove (ctx: HttpContext) (key: RequestItemKey<'T>) : unit = removeFrom ctx.Items key