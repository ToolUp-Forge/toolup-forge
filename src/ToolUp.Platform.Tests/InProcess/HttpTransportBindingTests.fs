module ToolUp.Platform.Tests.InProcess.HttpTransportBindingTests

open System
open System.Net
open System.Net.Http
open System.Threading.Tasks
open ToolUp.Platform
open ToolUp.Platform.Transport
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.IHttpTransportContract
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Transport

// ─── Phase 128 — IHttpTransport contract bindings ────────────────────
//
// `HttpClientTransport`, wired to the pack's stub server with no network: an
// `HttpClient` whose handler answers from the stub, so the BCL request and
// response mapping is what runs. The connector kit's rate-budget decorator
// binds the same contract in the data-sources pack.

/// An `HttpMessageHandler` that answers from the stub server; a `None`
/// reply raises as a refused socket would.
type private StubHandler(server: StubServer) =
    inherit HttpMessageHandler()

    override _.SendAsync(request, _) = task {
        let! body =
            if isNull request.Content then
                Task.FromResult(None)
            else
                task {
                    let! text = request.Content.ReadAsStringAsync()
                    return Some text
                }

        let wire: WireRequest = {
            Method = request.Method.Method
            Url = string request.RequestUri
            Headers =
                request.Headers
                |> Seq.collect (fun kv -> kv.Value |> Seq.map (fun v -> kv.Key, v))
                |> List.ofSeq
            Body = body
        }

        match server wire with
        | None -> return raise (HttpRequestException "connection refused (stub)")
        | Some reply ->
            let response = new HttpResponseMessage(enum<HttpStatusCode> reply.StatusCode)
            response.Content <- new StringContent(reply.Body)

            for name, value in reply.Headers do
                if not (response.Headers.TryAddWithoutValidation(name, value)) then
                    response.Content.Headers.TryAddWithoutValidation(name, value) |> ignore

            return response
    }

let private httpClientTransport (server: StubServer) : IHttpTransport =
    let client = new HttpClient(new StubHandler(server), BaseAddress = StubBase)
    HttpClientTransport(client, TimeSpan.FromSeconds 10.0) :> IHttpTransport

let tests =
    Expecto.Tests.testList "IHttpTransport bindings" [
        IHttpTransportContract.tests "HttpClientTransport" httpClientTransport
    ]