// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.GuardedApiRefusalStatusTests

// ─── A guarded module API answers its refusal with 403, not 500 ───
//
// `ServerModule.withGuardedApi` refuses a caller who may not open the module,
// and a caller whose grant is not live under the module's declared grant
// policy. The refusal must reach the wire as 403, with the access-denied
// message as the propagated error, so a client can tell "you may not" from
// "the server failed". Every call here goes through the real remoting
// pipeline on a test server; nothing reads the error handler in isolation.
//
// Pinned beside the refusals: a file missing from the session is the
// caller's (400); an ordinary fault still answers 500; a status a handler
// leaves on the response cannot turn a fault into a 2xx; and the client reads
// a module refusal as a plain `Forbidden`, never as "sign in" or "select a
// team".

open System
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Giraffe
open ToolUp.Platform
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose
open ToolUp.Platform.Files.FileManagement
open ToolUp.Remoting.Client

/// A typed module API with one method that answers, one that asks for a file
/// the session does not hold, one that faults, and one that leaves a 2xx
/// status on the response before it faults.
type RefusalProbeApi = {
    [<AllowAnonymous>]
    Answer: unit -> Async<string>
    [<AllowAnonymous>]
    MissingFile: unit -> Async<string>
    [<AllowAnonymous>]
    Fault: unit -> Async<string>
    [<AllowAnonymous>]
    FaultAfterOk: unit -> Async<string>
}

let private probeApi (ctx: HttpContext) : RefusalProbeApi = {
    Answer = fun () -> async { return "answered" }
    MissingFile = fun () -> async { return raise (FileNotFoundInSessionException "upload a file first") }
    Fault = fun () -> async { return raise (InvalidOperationException "the store is down") }
    FaultAfterOk =
        fun () -> async {
            ctx.Response.StatusCode <- 200
            return raise (InvalidOperationException "faulted after setting 200")
        }
}

let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

let private moduleName = "RefusalProbe"

let private teamMember (permissions: ModulePermissions) =
    AccessContext.ofSubject permissions (TeamMember("member", "team"))

/// POST one method of the guarded probe API on a fresh test server whose
/// container holds what `register` adds. Returns the status and the body.
let private call (register: IServiceCollection -> unit) (methodName: string) = async {
    let guarded = ServerModule.create moduleName |> ServerModule.withGuardedApi probeApi

    use host =
        Host
            .CreateDefaultBuilder()
            .ConfigureWebHostDefaults(fun webHost ->
                webHost
                    .UseTestServer()
                    .ConfigureServices(fun services ->
                        services.AddGiraffe() |> ignore
                        services.AddSingleton<ILogger>(silentLogger) |> ignore
                        register services)
                    .Configure(fun (app: IApplicationBuilder) ->
                        // As a composed host answers an exception that escapes
                        // the remoting pipeline.
                        app
                            .UseExceptionHandler(fun errApp ->
                                errApp.Run(fun ctx ->
                                    ctx.Response.StatusCode <- 500
                                    ctx.Response.WriteAsync("""{"error":"internal_server_error"}""")))
                            .UseGiraffe(choose guarded.Handlers))
                |> ignore)
            .Build()

    do! host.StartAsync() |> Async.AwaitTask
    use client = host.GetTestClient()
    use content = new StringContent("[]", Encoding.UTF8, "application/json")

    use! resp =
        client.PostAsync($"/api/RefusalProbeApi/{methodName}", content)
        |> Async.AwaitTask

    let! body = resp.Content.ReadAsStringAsync() |> Async.AwaitTask
    do! host.StopAsync() |> Async.AwaitTask
    return resp.StatusCode, body
}

let private withAccess (access: AccessContext) (services: IServiceCollection) =
    services.AddSingleton<AccessContext>(access) |> ignore

/// The propagated error the client reads: `{ error, ignored, handled }`.
let private propagatedError (body: string) =
    use doc = JsonDocument.Parse body
    let root = doc.RootElement
    Expect.isFalse (root.GetProperty("ignored").GetBoolean()) "a propagated error is not ignored"
    Expect.isTrue (root.GetProperty("handled").GetBoolean()) "a propagated error is handled"
    root.GetProperty("error").GetString()

[<Tests>]
let tests =
    testList "a guarded module API's refusal answers 403" [

        testAsync "a caller the module is not permitted to is refused with 403" {
            let! status, body = call (withAccess (teamMember ModulePermissions.none)) "Answer"
            Expect.equal status HttpStatusCode.Forbidden "a module refusal is 403"

            Expect.equal
                (propagatedError body)
                $"Access denied to module '{moduleName}'"
                "the body carries the access-denied message as the propagated error"
        }

        testAsync "a grant that is not live under the declared policy is refused with 403" {
            let registry =
                GrantPolicyGuard.ModuleGrantPolicyRegistry.ofDeclarations [
                    moduleName, GrantPolicy.RequiresSubjectConsent
                ]

            let register (services: IServiceCollection) =
                withAccess (teamMember ModulePermissions.Unrestricted) services

                services.AddSingleton<GrantPolicyGuard.ModuleGrantPolicyRegistry>(registry)
                |> ignore

            let! status, body = call register "Answer"
            Expect.equal status HttpStatusCode.Forbidden "an inert grant is 403"

            Expect.stringStarts
                (propagatedError body)
                $"Access denied to module '{moduleName}': the grant is not live"
                "the body carries the grant-policy refusal"
        }

        testAsync "a permitted caller is answered" {
            let! status, body = call (withAccess (teamMember ModulePermissions.Unrestricted)) "Answer"
            Expect.equal status HttpStatusCode.OK "a permitted call answers 200"
            Expect.stringContains body "answered" "the method's answer"
        }

        testAsync "a file missing from the session is the caller's: 400" {
            let! status, body = call (withAccess (teamMember ModulePermissions.Unrestricted)) "MissingFile"
            Expect.equal status HttpStatusCode.BadRequest "a missing session file is 400"
            Expect.equal (propagatedError body) "upload a file first" "the body carries the message"
        }

        testAsync "an ordinary fault in a permitted call still answers 500" {
            let! status, body = call (withAccess (teamMember ModulePermissions.Unrestricted)) "Fault"
            Expect.equal status HttpStatusCode.InternalServerError "a fault is 500"
            Expect.isFalse (body.Contains "Access denied") "a fault is not read as a refusal"
        }

        testAsync "a 2xx status left on the response cannot turn a fault into a success" {
            let! status, _ = call (withAccess (teamMember ModulePermissions.Unrestricted)) "FaultAfterOk"
            Expect.equal status HttpStatusCode.InternalServerError "a fault is 500 whatever the handler set"
        }

        test "a refusal answers only a client-error status" {
            let statusOf (status: int) =
                fst (
                    ToolUp.Remoting.Server.Errors.propagatedWithStatus (
                        ToolUp.Remoting.Server.Errors.refusal status "no"
                    )
                )

            Expect.equal (statusOf 403) 403 "a 403 refusal"
            Expect.equal (statusOf 400) 400 "a 400 refusal"
            Expect.equal (statusOf 200) 500 "a refusal cannot answer a success"
            Expect.equal (statusOf 302) 500 "nor a redirect"
            Expect.equal (statusOf 503) 500 "nor a server status of its own choosing"

            Expect.equal
                (fst (ToolUp.Remoting.Server.Errors.propagatedWithStatus (box "plain")))
                500
                "an ordinary propagated error is 500"
        }

        testAsync "the client reads a module refusal as Forbidden, not as sign-in or select-a-team" {
            let! status, body = call (withAccess (teamMember ModulePermissions.none)) "Answer"

            let response: HttpResponse = {
                StatusCode = int status
                ResponseBody = body
            }

            let refusal = ProxyRequestException(response, "refused", body) :> exn

            Expect.equal
                (ScopeDenial.ofException refusal)
                (Some(ScopeDenial.Forbidden $"Access denied to module '{moduleName}'"))
                "a module refusal is a plain Forbidden carrying the message"
        }
    ]