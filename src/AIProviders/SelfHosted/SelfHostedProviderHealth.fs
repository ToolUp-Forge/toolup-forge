// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module SelfHostedProviderHealth

open System.Net.Http
open ToolUp.AI.Wire
open ToolUp.Remoting.Json
open ToolUp.Platform.HealthChecks
open ToolUp.Platform.Secrets
open SelfHostedProvider

// ─── The self-hosted model server's readiness probe ──────────────
//
// Asks the server for its model list (`GET /v1/models`) on the provider's
// own client, and is healthy when the list names the settings' model. It
// sends no prompt, so a probe costs the server nothing and carries no text;
// every result is a fixed sentence, never the server's reply.

/// Whether the server's model list names `model`: `None` when the list
/// does not read as `{ "data": [ { "id": … } ] }`.
let internal listsModel (model: string) (body: string) : bool option =
    JsonHost.parse body
    |> Option.bind (JsonValue.tryMember "data")
    |> Option.bind (fun data ->
        match data with
        | JsonValue.Array entries ->
            entries
            |> Array.exists (fun entry ->
                entry |> JsonValue.tryMember "id" |> Option.bind JsonValue.asString = Some model)
            |> Some
        | _ -> None)

type private SelfHostedHealthCheck(prepared: Prepared) =
    interface IHealthCheck with
        member _.Name = "ai_provider:self-hosted"
        member _.Kind = Readiness
        member _.Timeout = IHealthCheck.defaultTimeout

        member _.Check() = async {
            try
                match! prepared.Credential() with
                | Error _ -> return Unhealthy "the key secret the settings name is not set in the secret store"
                | Ok headers ->
                    use request = new HttpRequestMessage(HttpMethod.Get, $"{prepared.Root}/v1/models")

                    for name, value in headers do
                        request.Headers.TryAddWithoutValidation(name, value) |> ignore

                    let! cancellationToken = Async.CancellationToken

                    use! response = prepared.Client.SendAsync(request, cancellationToken) |> Async.AwaitTask

                    if not response.IsSuccessStatusCode then
                        return Unhealthy $"the model server answered HTTP {int response.StatusCode} to the model list"
                    else
                        let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask

                        match listsModel prepared.Settings.Model body with
                        | Some true -> return Healthy
                        | Some false ->
                            return Unhealthy "the model server answers, and does not list the model the settings name"
                        | None -> return Unhealthy "the model server answers, and its model list could not be read"
            with _ ->
                return Unhealthy "the model server could not be reached, or the egress policy refused it"
        }

/// The readiness probe for the server `settings` name, or every refusal the
/// settings earn.
let create
    (secretStore: ISecretStore)
    (settings: SelfHostedSettings)
    : Result<IHealthCheck, SelfHostedSettingError list> =
    prepare secretStore settings
    |> Result.map (fun prepared -> SelfHostedHealthCheck prepared :> IHealthCheck)