// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Config.UserSchemaApiHandler

open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Infra

// ─── IUserSchemaApi ToolUp.Remoting handler ────────────────────────────
//
// Builds a per-request `IUserSchemaApi` from the resolved `AccessContext`
// (scope / userId / role) and the DI-resolved `IUserSchemaStore`. Mirrors
// `FormApiHandler.formApi` / `WebhookApiHandler.webhookApi`.
//
// **Scope isolation + write gating:**
//   - Every call targets the caller's resolved `scopeId` — cross-scope
//     reads/writes are structurally impossible (the store keys on the
//     scope the handler resolves server-side; GP 4).
//   - Reads (List / Get / GetVersion / History) are open to any
//     authenticated caller in the scope.
//   - Writes (Save / Migrate / Delete) pass `WriteGate.require` on
//     `WriteGate.Surface.UserSchemas`: Owner / Admin in a team, a signed-in
//     user in its own scope, a service account that declares `Write` there;
//     any other claim bearer and a publication reader are refused.
//   - `Owner` on a submitted schema is server-set from the resolved scope
//     — client-supplied identity is never trusted.

let private resolveAccessContext (ctx: HttpContext) : AccessContext =
    match AccessContext.ofItems ctx.Items with
    | Some ac -> ac
    | _ -> AccessContext.unresolved "UserSchemaApiHandler"

let private resolveScopeId (ctx: HttpContext) (accessContext: AccessContext) : string =
    match AccessContext.scopeOf ctx.Items with
    | Some scope -> scope.ScopeId
    | _ -> accessContext.UserId

/// Build the `IUserSchemaApi` handler. Resolves `IUserSchemaStore` +
/// `AccessContext` lazily from DI per request.
let userSchemaApi (ctx: HttpContext) : IUserSchemaApi =
    let store =
        ctx.RequestServices.GetService(typeof<IUserSchemaStore>) :?> IUserSchemaStore

    let accessContext = resolveAccessContext ctx
    let scopeId = resolveScopeId ctx accessContext
    let actor = accessContext.UserId

    let withWrite (f: unit -> Async<Result<'a, UserSchemaError>>) : Async<Result<'a, UserSchemaError>> = async {
        let! verdict = WriteGate.require (WriteGate.teamsOf ctx) WriteGate.Surface.UserSchemas accessContext

        match verdict with
        | Ok() -> return! f ()
        | Error refusal -> return Error(UserSchemaUnauthorized(WriteGate.describe "author schemas" refusal))
    }

    {
        ListSchemas =
            fun () -> async {
                let! schemas = store.List scopeId
                return Ok schemas
            }
        GetSchema = fun schemaId -> store.Get(scopeId, schemaId)
        GetSchemaVersion = fun (schemaId, version) -> store.GetVersion(scopeId, schemaId, version)
        GetSchemaHistory =
            fun schemaId -> async {
                let! versions = store.History(scopeId, schemaId)
                return Ok versions
            }
        SaveSchema =
            fun schema -> withWrite (fun () -> store.Save(scopeId, { schema with Owner = scopeId }, UserId actor))
        MigrateSchema =
            fun (schemaId, migrations) ->
                withWrite (fun () -> store.ExecuteMigration(scopeId, schemaId, migrations, UserId actor))
        DeleteSchema = fun schemaId -> withWrite (fun () -> store.Delete(scopeId, schemaId, UserId actor))
    }