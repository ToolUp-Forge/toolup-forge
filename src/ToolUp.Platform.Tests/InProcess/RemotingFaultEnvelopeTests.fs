// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.RemotingFaultEnvelopeTests

// ─── An ordinary fault is answered with the error envelope, and no detail ───
//
// A method of an API mounted through `makeApi`, or through
// `ServerModule.withGuardedApi`, that throws an exception nobody classified is
// a server fault. The caller gets a 500 carrying the remoting error envelope,
// and the envelope carries nothing of the exception: no message, no type
// name, no stack. The server's log keeps the whole exception.
//
// Driven through the real remoting pipeline on a test server with no
// exception handler of the host's in front of it, so the remoting pipeline's
// own answer is what reaches the caller. The client half reads that answer as
// the proxy does: an internal-server-error, not a scope denial and not a
// decode refusal.

open System
open System.Collections.Concurrent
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
open ToolUp.Platform.Compose
open ToolUp.Remoting.Client

/// The text of the fault every probe raises: it must never reach the caller.
[<Literal>]
let private Secret = "connection string Server=db;Password=hunter2 refused"

type FaultProbeApi = {
    [<AllowAnonymous>]
    Fault: unit -> Async<string>
}

let private faultProbe (_: HttpContext) : FaultProbeApi = {
    Fault = fun () -> async { return raise (InvalidOperationException Secret) }
}

/// A logger that keeps every error it is handed, with its exception.
let private recordingLogger () =
    let errors = ConcurrentQueue<string * exn option>()

    let logger =
        { new ILogger with
            member _.Debug _ = ()
            member _.Info _ = ()
            member _.Warn _ = ()
            member _.Error(message, ex) = errors.Enqueue((message, ex))
        }

    logger, errors

/// The two ways a module or the platform mounts a typed API.
type private Mounting =
    | Plain
    | Guarded

let private handlersFor (mounting: Mounting) : HttpHandler list =
    match mounting with
    | Plain -> [ RemotingHelpers.makeApi faultProbe ]
    | Guarded -> (ServerModule.create "FaultProbe" |> ServerModule.withGuardedApi faultProbe).Handlers

/// POST the faulting method. Returns the status and body, or the exception
/// the test client raised when the server could not answer at all, and the
/// errors the server logged.
let private callFault (mounting: Mounting) = async {
    let logger, errors = recordingLogger ()

    use host =
        Host
            .CreateDefaultBuilder()
            .ConfigureWebHostDefaults(fun webHost ->
                webHost
                    .UseTestServer()
                    .ConfigureServices(fun services ->
                        services.AddGiraffe() |> ignore
                        services.AddSingleton<ILogger>(logger) |> ignore

                        services.AddSingleton<AccessContext>(
                            AccessContext.ofSubject ModulePermissions.Unrestricted (TeamMember("member", "team"))
                        )
                        |> ignore)
                    .Configure(fun (app: IApplicationBuilder) -> app.UseGiraffe(choose (handlersFor mounting)))
                |> ignore)
            .Build()

    do! host.StartAsync() |> Async.AwaitTask
    use client = host.GetTestClient()
    use content = new StringContent("[]", Encoding.UTF8, "application/json")

    let! answer =
        async {
            use! resp = client.PostAsync("/api/FaultProbeApi/Fault", content) |> Async.AwaitTask
            let! body = resp.Content.ReadAsStringAsync() |> Async.AwaitTask
            return Ok(resp.StatusCode, body)
        }
        |> Async.Catch

    do! host.StopAsync() |> Async.AwaitTask

    let answer =
        match answer with
        | Choice1Of2 r -> r
        | Choice2Of2 ex -> Error ex

    return answer, List.ofSeq errors
}

let private answered mounting =
    function
    | Ok(status, body) -> status, body
    | Error(ex: exn) -> failtestf "%A: the server did not answer; the test client raised %s" mounting (ex.ToString())

let private faultCases mounting =
    let label =
        match mounting with
        | Plain -> "makeApi"
        | Guarded -> "a guarded module API"

    testList label [

        testAsync "the caller gets 500 with a well-formed error envelope" {
            let! answer, _ = callFault mounting
            let status, body = answered mounting answer
            Expect.equal status HttpStatusCode.InternalServerError "a fault is 500"

            use doc = JsonDocument.Parse body
            let root = doc.RootElement
            Expect.equal (root.GetProperty("error").ValueKind) JsonValueKind.String "the error is a plain string"
            Expect.isTrue (root.GetProperty("ignored").GetBoolean()) "a fault's detail is withheld"
            Expect.isTrue (root.GetProperty("handled").GetBoolean()) "the API's error handler handled it"
        }

        testAsync "the envelope carries no exception message, type or stack" {
            let! answer, _ = callFault mounting
            let _, body = answered mounting answer
            Expect.isFalse (body.Contains "hunter2") "no exception message"
            Expect.isFalse (body.Contains "InvalidOperationException") "no exception type"
            Expect.isFalse (body.Contains "StackTrace" || body.Contains " at ") "no stack"
            Expect.isFalse (body.Contains "TargetSite") "no reflection detail"
        }

        testAsync "the server's log keeps the whole exception" {
            let! _, errors = callFault mounting

            let logged =
                errors
                |> List.choose snd
                |> List.exists (fun ex -> ex :? InvalidOperationException && ex.Message = Secret)

            Expect.isTrue logged "the fault is logged at Error with its exception"
        }

        testAsync "the client reads it as a server fault: not a scope denial, not a decode refusal" {
            let! answer, _ = callFault mounting
            let status, body = answered mounting answer

            let response: HttpResponse = {
                StatusCode = int status
                ResponseBody = body
            }

            let fault =
                ProxyRequestException(response, "Internal server error (500)", body) :> exn

            Expect.isNone (ScopeDenial.ofException fault) "a fault never asks the user to sign in or pick a team"
            Expect.isNone (Proxy.tryReadDecodeError body) "nor reads as a refused request"
        }
    ]

[<Tests>]
let tests =
    testList "an ordinary fault answers the error envelope with no detail" [ faultCases Plain; faultCases Guarded ]