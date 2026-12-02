// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.EntraDirectoryAudienceTests

open System
open System.Collections.Concurrent
open System.Net
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ToolUp.Platform
open ToolUp.AuthProviders
open ToolUp.AuthProviders.EntraDirectory
open ToolUp.Platform.Tests.Contracts

// ─── The Graph audience read, over a stub transport ──────────────────
//
// `EntraDirectoryAudience` reads a group's users through Graph's
// `transitiveMembers` cast, page by page. The stub serves those pages
// from a map keyed on the request's path and query, so the paging, the
// users-only reading and the failure posture run with no tenant and no
// credential.

/// One request the stub observed.
type private Observed = {
    PathAndQuery: string
    Authorization: string
    ConsistencyLevel: string
}

let private notFound =
    HttpStatusCode.NotFound, """{"error":{"code":"Request_ResourceNotFound"}}"""

/// Answers each request with `serve` (path and query) -> (status, body), and
/// records every request.
type private StubGraph(serve: string -> HttpStatusCode * string) =
    inherit HttpMessageHandler()

    let observed = ConcurrentQueue<Observed>()

    member _.Observed = observed |> Seq.toList

    override _.SendAsync(request: HttpRequestMessage, _ct: CancellationToken) : Task<HttpResponseMessage> = task {
        let pathAndQuery = Uri.UnescapeDataString request.RequestUri.PathAndQuery

        let header (name: string) =
            match request.Headers.TryGetValues name with
            | true, values -> String.Join(",", values)
            | _ -> ""

        observed.Enqueue {
            PathAndQuery = pathAndQuery
            Authorization = header "Authorization"
            ConsistencyLevel = header "ConsistencyLevel"
        }

        let status, body = serve pathAndQuery

        let response = new HttpResponseMessage(status)
        response.Content <- new StringContent(body, Encoding.UTF8, "application/json")
        return response
    }

    /// Serves `pages`, path and query to status and body; an unrouted request answers 404.
    new(pages: Map<string, HttpStatusCode * string>) =
        StubGraph(fun pathAndQuery -> Map.tryFind pathAndQuery pages |> Option.defaultValue notFound)

let private endpoint = "https://graph.stub.test"

let private firstPage (groupId: string) =
    $"/v1.0/groups/{groupId}/transitiveMembers/microsoft.graph.user?$count=true&$top=999&$select=id,mail"

let private user (id: string) (mail: string option) =
    match mail with
    | Some mail -> $"""{{"@odata.type":"#microsoft.graph.user","id":"{id}","mail":"{mail}"}}"""
    | None -> $"""{{"@odata.type":"#microsoft.graph.user","id":"{id}","mail":null}}"""

let private page (items: string list) (next: string option) =
    let link =
        match next with
        | Some next -> $""","@odata.nextLink":"{endpoint}{next}" """
        | None -> ""

    $"""{{"value":[{String.Join(",", items)}]{link}}}"""

let private audienceOver (stub: StubGraph) (tokens: int ref) =
    createAudienceWith
        {
            EntraDirectoryConfig.defaults with
                GraphEndpoint = endpoint + "/"
        }
        (new HttpClient(stub))
        (fun () -> async {
            tokens.Value <- tokens.Value + 1
            return "stub-token"
        })

/// The Graph a directory state stands for: each group's users on one page, a
/// group it does not hold 404, and every read 503 while it is unreadable.
let private graphOf (state: unit -> IAudienceDirectoryContract.DirectoryState) (pathAndQuery: string) =
    let current = state ()

    if current.Unreadable then
        HttpStatusCode.ServiceUnavailable, """{"error":{"code":"serviceNotAvailable"}}"""
    else
        current.Groups
        |> Map.toList
        |> List.tryPick (fun (group, users) ->
            if pathAndQuery = firstPage group then
                let items = [ for id, mail in users -> user id (if mail = "" then None else Some mail) ]

                Some(HttpStatusCode.OK, page items None)
            else
                None)
        |> Option.defaultValue notFound

let tests =
    testList "EntraDirectory audience" [
        IAudienceDirectoryContract.tests "EntraDirectory" (fun state ->
            audienceOver (new StubGraph(graphOf state)) (ref 0))

        test "GroupMembers follows every page of every group and returns each addressable user once" {
            let stub =
                new StubGraph(
                    Map [
                        firstPage "g-board",
                        (HttpStatusCode.OK,
                         page
                             [
                                 user "u1" (Some "ann@example.com")
                                 user "u2" None
                                 """{"@odata.type":"#microsoft.graph.device","id":"d1","mail":"printer@example.com"}"""
                             ]
                             (Some "/v1.0/groups/g-board/transitiveMembers/microsoft.graph.user?$skiptoken=p2"))
                        "/v1.0/groups/g-board/transitiveMembers/microsoft.graph.user?$skiptoken=p2",
                        (HttpStatusCode.OK, page [ user "u3" (Some "dan@example.com") ] None)
                        firstPage "g-chairs", (HttpStatusCode.OK, page [ user "u1" (Some "ann@example.com") ] None)
                    ]
                )

            let tokens = ref 0
            let audience = audienceOver stub tokens

            match audience.GroupMembers [ "g-board"; "g-chairs" ] |> Async.RunSynchronously with
            | Ok members ->
                Expect.equal
                    (members |> List.map (fun m -> m.UserId, m.Email))
                    [ "u1", "ann@example.com"; "u3", "dan@example.com" ]
                    "both pages read; no mailbox, no address; a device is not a reader; one user once"
            | Error e -> failtestf "expected the members, got %s" e

            Expect.equal (stub.Observed |> List.length) 3 "one request per page"

            Expect.isTrue
                (stub.Observed
                 |> List.forall (fun o -> o.Authorization = "Bearer stub-token" && o.ConsistencyLevel = "eventual"))
                "every page carries the bearer token and the advanced-query header the cast needs"
        }

        test "GroupMembers reads the directory afresh on every call" {
            let stub =
                new StubGraph(
                    Map [
                        firstPage "g-board", (HttpStatusCode.OK, page [ user "u1" (Some "ann@example.com") ] None)
                    ]
                )

            let tokens = ref 0
            let audience = audienceOver stub tokens

            for _ in 1..2 do
                audience.GroupMembers [ "g-board" ] |> Async.RunSynchronously |> ignore

            Expect.equal (stub.Observed |> List.length) 2 "nothing is cached between sends"
            Expect.equal tokens.Value 2 "and each read asks for its token"
        }

        test "GroupMembers fails the whole read when one page fails" {
            let stub =
                new StubGraph(
                    Map [
                        firstPage "g-board",
                        (HttpStatusCode.OK,
                         page
                             [ user "u1" (Some "ann@example.com") ]
                             (Some "/v1.0/groups/g-board/transitiveMembers/microsoft.graph.user?$skiptoken=p2"))
                        "/v1.0/groups/g-board/transitiveMembers/microsoft.graph.user?$skiptoken=p2",
                        (HttpStatusCode.ServiceUnavailable, """{"error":{"code":"serviceNotAvailable"}}""")
                    ]
                )

            match
                audienceOver stub (ref 0)
                |> _.GroupMembers([ "g-board" ])
                |> Async.RunSynchronously
            with
            | Error reason -> Expect.stringContains reason "503" "the failure names the status"
            | Ok members -> failtestf "a partial audience must not be returned, got %A" members
        }

        test "GroupMembers of no group reads nothing" {
            let stub = new StubGraph(Map.empty)

            match audienceOver stub (ref 0) |> _.GroupMembers([ " " ]) |> Async.RunSynchronously with
            | Ok members -> Expect.isEmpty members "no group, no members"
            | Error e -> failtestf "expected no members, got %s" e

            Expect.isEmpty stub.Observed "and no request"
        }
    ]