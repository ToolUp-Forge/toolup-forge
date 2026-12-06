// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Classification.Tests.InProcess.ClassificationGateTests

open Expecto
open ToolUp.Platform
open ToolUp.Platform.Classification.Tests.Support
open ToolUp.Platform.Classification.Tests.Support.Doubles
open ToolUp.Platform.Classification.Tests.Contracts
open ToolUp.Platform.Audit

/// The gate over a log that records: a refusal here is a test failure.
let private redactOk classifier policy (audit: IAuditLog) ctx entityName fields = async {
    match! ClassificationGate.redactFields classifier policy audit ctx entityName fields with
    | Ok redacted -> return redacted
    | Error e -> return failtestf "the gated read was refused: %A" e
}

let private recordWritesOk classifier (audit: IAuditLog) ctx entityName paths = async {
    match! ClassificationGate.recordWrites classifier audit ctx entityName paths with
    | Ok() -> ()
    | Error e -> failtestf "the write rows were refused: %A" e
}

let private classifier () : IFieldClassifier =
    DefaultFieldClassifier.create SampleRegistry.customer

let private fixture () : IFieldClassifierContract.FieldClassifierFixture = {
    Classifier = classifier ()
    Classifications = SampleRegistry.customer
}

/// A flat view of a Customer entity's fields, as the gate consumes it.
let private customerFields =
    Map.ofList [
        "Name", "Acme Ltd"
        "Email", "ceo@acme.example"
        "RevenueUsd", "1000000"
        "HealthNotes", "n/a"
        "DisplayHandle", "acme"
    ]

let private gateTests =
    testList "ClassificationGate — policy + redaction + audit" [
        testCaseAsync "defaultPolicy: Public + Confidential always Allow"
        <| async {
            let ctx = Ctx.plainUser "u1"
            Expect.equal (ClassificationGate.defaultPolicy Public ctx) Allow "Public allowed"
            Expect.equal (ClassificationGate.defaultPolicy Confidential ctx) Allow "Confidential allowed"
        }

        testCaseAsync "defaultPolicy: sensitive Redact for a plain user, Allow for a reader, Allow for admin"
        <| async {
            let plain = Ctx.plainUser "u1"
            let piiReader = Ctx.readerOf Pii "u2"
            let admin = Ctx.admin "u3"
            Expect.equal (ClassificationGate.defaultPolicy Pii plain) Redact "plain user redacted"
            Expect.equal (ClassificationGate.defaultPolicy Pii piiReader) Allow "PiiReader allowed"
            Expect.equal (ClassificationGate.defaultPolicy Pii admin) Allow "PlatformAdmin allowed"
            // A PiiReader is NOT automatically a FinancialReader.
            Expect.equal
                (ClassificationGate.defaultPolicy Financial piiReader)
                Redact
                "PiiReader does not satisfy Financial"
        }

        testCaseAsync "redactFields redacts sensitive fields for a non-reader, leaving Public/Confidential intact"
        <| async {
            let audit = InMemoryAuditLog()
            let ctx = Ctx.plainUser "u1"

            let! result = redactOk (classifier ()) ClassificationGate.defaultPolicy audit ctx "Customer" customerFields

            Expect.equal result["Email"] ClassificationGate.RedactedPlaceholder "Pii redacted for plain user"
            Expect.equal result["RevenueUsd"] ClassificationGate.RedactedPlaceholder "Financial redacted"
            Expect.equal result["HealthNotes"] ClassificationGate.RedactedPlaceholder "Spi redacted"
            Expect.equal result["Name"] "Acme Ltd" "Confidential passes through"
            Expect.equal result["DisplayHandle"] "acme" "Public passes through"
        }

        testCaseAsync "redactFields leaves the Pii value intact for a PiiReader"
        <| async {
            let audit = InMemoryAuditLog()
            let ctx = Ctx.readerOf Pii "u2"

            let! result = redactOk (classifier ()) ClassificationGate.defaultPolicy audit ctx "Customer" customerFields

            Expect.equal result["Email"] "ceo@acme.example" "Pii visible to a PiiReader"
            // But Financial (different axis) is still redacted.
            Expect.equal
                result["RevenueUsd"]
                ClassificationGate.RedactedPlaceholder
                "Financial still redacted for a PiiReader"
        }

        testCaseAsync
            "redactFields emits ClassifiedFieldRead audit (AuditOnRead fields only) with the redacted flag, value-free"
        <| async {
            let audit = InMemoryAuditLog()
            let ctx = Ctx.plainUser "u1"

            let! _ = redactOk (classifier ()) ClassificationGate.defaultPolicy audit ctx "Customer" customerFields

            let reads =
                audit.AllEvents
                |> List.choose (fun (_, e) ->
                    match e with
                    | AuditEvent.ClassifiedFieldRead p -> Some p
                    | _ -> None)

            // Email (Pii) + HealthNotes (Spi) have AuditOnRead; RevenueUsd
            // (Financial) does NOT, so no read event for it even though it
            // was redacted.
            let paths = reads |> List.map _.FieldPath |> List.sort
            Expect.equal paths [ "Email"; "HealthNotes" ] "only AuditOnRead fields emit read events"
            Expect.all reads _.Redacted "plain user — both reads recorded as redacted"
            Expect.all reads (fun p -> p.UserId = UserId "u1") "caller stamped"

            Expect.all
                reads
                (fun p -> p.Level = "Pii" || p.Level = "Spi")
                "level recorded; no field value travels in the payload shape"
        }

        testCaseAsync "redactFields records a non-redacted read for a reader (AuditOnRead set)"
        <| async {
            let audit = InMemoryAuditLog()
            let ctx = Ctx.readerOf Pii "u2"

            let! _ = redactOk (classifier ()) ClassificationGate.defaultPolicy audit ctx "Customer" customerFields

            let emailRead =
                audit.AllEvents
                |> List.choose (fun (_, e) ->
                    match e with
                    | AuditEvent.ClassifiedFieldRead p when p.FieldPath = "Email" -> Some p
                    | _ -> None)
                |> List.tryHead

            match emailRead with
            | Some p -> Expect.isFalse p.Redacted "PiiReader's Email read recorded as not-redacted"
            | None -> failtest "expected a ClassifiedFieldRead for Email"
        }

        testCaseAsync "recordWrites emits ClassifiedFieldWritten for classified written fields only"
        <| async {
            let audit = InMemoryAuditLog()
            let ctx = Ctx.plainUser "u1"

            do! recordWritesOk (classifier ()) audit ctx "Customer" [ "Email"; "DisplayHandle"; "NotAField" ]

            let writes =
                audit.AllEvents
                |> List.choose (fun (_, e) ->
                    match e with
                    | AuditEvent.ClassifiedFieldWritten p -> Some p.FieldPath
                    | _ -> None)
                |> List.sort

            // Email is classified; DisplayHandle is Public (still classified
            // → recorded); NotAField is unclassified → no event.
            Expect.equal writes [ "DisplayHandle"; "Email" ] "only classified fields emit write events"
        }
    ]

let private registryTests =
    let email = FieldClassification.create "Customer" "Email" Pii
    let iban = FieldClassification.create "Invoice" "Iban" Spi

    testList "ModuleClassificationRegistry" [
        testCase "folds modules, collapses identical repeats, and answers per module"
        <| fun () ->
            let registry =
                ModuleClassificationRegistry.ofDeclarations [
                    "Orders", [ email ]
                    "Billing", [ iban; email ]
                    "Orders", [ FieldClassification.create "Customer" "Phone" Pii ]
                ]

            Expect.hasLength (ModuleClassificationRegistry.classifications registry) 3 "email is declared twice, once"
            Expect.isEmpty (ModuleClassificationRegistry.conflicts registry) "an identical repeat is no conflict"
            Expect.equal (ModuleClassificationRegistry.entitiesOf "Orders" registry) [ "Customer" ] "one entity, twice"

            Expect.equal
                (ModuleClassificationRegistry.entitiesOf "Billing" registry)
                [ "Invoice"; "Customer" ]
                "a module's entities"

            Expect.isEmpty (ModuleClassificationRegistry.entitiesOf "Nobody" registry) "an undeclared module has none"

        testCase "a field declared two ways is a conflict, by name"
        <| fun () ->
            let registry =
                ModuleClassificationRegistry.ofDeclarations [
                    "Orders", [ email ]
                    "Marketing", [ FieldClassification.create "Customer" "Email" Public ]
                ]

            Expect.equal (ModuleClassificationRegistry.conflicts registry) [ "Customer.Email" ] "named"

        testCase "empty means no declaration anywhere"
        <| fun () ->
            Expect.isTrue (ModuleClassificationRegistry.isEmpty (ModuleClassificationRegistry.ofDeclarations [])) "none"

            Expect.isTrue
                (ModuleClassificationRegistry.isEmpty (ModuleClassificationRegistry.ofDeclarations [ "Orders", [] ]))
                "a module declaring an empty list"

            Expect.isFalse
                (ModuleClassificationRegistry.isEmpty (
                    ModuleClassificationRegistry.ofDeclarations [ "Orders", [ email ] ]
                ))
                "one declaration"
    ]

/// A response shape a module's route returns: its type name is the
/// declared entity's.
type Order = {
    Id: string
    Type: string
    Version: int
    CustomerEmail: string
    Total: decimal
    Contact: Contact option
}

and Contact = { Phone: string }

type OrderPage = {
    Items: Order list
    Next: string option
}

type OrderSummary = { Id: string; Total: decimal }

type OrdersApi = {
    getOrder: string -> Async<Order>
    listOrders: int -> int -> Async<Result<OrderPage, string>>
    summarise: string -> Async<OrderSummary>
}

/// Another module's `Order`, which has no `CustomerEmail`.
module Elsewhere =
    type Order = { Id: string; Total: decimal }

    type ElsewhereApi = { getOrder: string -> Async<Order> }

let private orderEmail = FieldClassification.create "Order" "CustomerEmail" Pii
let private orderPhone = FieldClassification.create "Order" "Contact.Phone" Pii
let private orderTotal = FieldClassification.create "Order" "Total" Public

/// Denies a sensitive field on a route response, as a deployment that keeps
/// personal data off its routes would.
let private deniesOnResponse: EgressPolicy =
    fun level crossing ->
        if
            crossing.Boundary = EgressBoundary.RpcResponse
            && ClassificationLevel.isSensitive level
        then
            EgressDecision.Redact
        else
            EgressDecision.Allow

let private routes (narrowed: string list) = [
    {
        Module = "Orders"
        Routes = {
            Apis = [ typeof<OrdersApi> ]
            Narrowed = narrowed
        }
        UnreadHandlers = 0
    }
]

let private routeTests =
    testList "ClassifiedRoutes" [
        testCase "a response carries a declared field through every shape that can hold it"
        <| fun () ->
            let declared = [ orderEmail; orderPhone; orderTotal ]

            Expect.equal
                (ClassifiedRoutes.carried declared typeof<Async<Order>>)
                declared
                "the entity itself, its nested path through an option included"

            Expect.equal
                (ClassifiedRoutes.carried declared typeof<Async<Result<OrderPage, string>>>)
                declared
                "inside a page, a list and a result"

            Expect.isEmpty
                (ClassifiedRoutes.carried declared typeof<Async<OrderSummary>>)
                "a narrower shape carries none"

            Expect.equal
                (ClassifiedRoutes.carried declared typeof<Async<Elsewhere.Order>>)
                [ orderTotal ]
                "a type of the same name carries only the declared fields it has"

        testCase "the methods of an API record and what each finally returns"
        <| fun () ->
            Expect.equal
                (ClassifiedRoutes.methods typeof<OrdersApi>)
                [
                    "getOrder", typeof<Async<Order>>
                    "listOrders", typeof<Async<Result<OrderPage, string>>>
                    "summarise", typeof<Async<OrderSummary>>
                ]
                "every field, through its curried arguments"

        testCase "a route returning a field the policy denies on a response is refused, by name"
        <| fun () ->
            let refusals =
                ClassifiedRoutes.refusals deniesOnResponse [ orderEmail; orderTotal ] (routes [])

            Expect.hasLength refusals 2 "getOrder and listOrders; summarise carries none"
            Expect.stringContains refusals[0] "Orders: OrdersApi.getOrder returns Order.CustomerEmail" "named"
            Expect.stringContains refusals[0] "withNarrowedResponses [ \"getOrder\" ]" "the remedy names the method"
            Expect.isFalse (refusals[0].Contains "Order.Total") "a field the policy admits is not named"
            Expect.stringContains refusals[1] "OrdersApi.listOrders" "the page carries it too"

        testCase "a route that declares it narrows passes"
        <| fun () ->
            Expect.isEmpty
                (ClassifiedRoutes.refusals deniesOnResponse [ orderEmail ] (routes [ "getOrder"; "listOrders" ]))
                "both narrow"

        testCase "the policy is asked about the route's crossing, for any caller"
        <| fun () ->
            let asked = ref []

            let recording: EgressPolicy =
                fun level crossing ->
                    asked.Value <- crossing :: asked.Value
                    deniesOnResponse level crossing

            ClassifiedRoutes.refusals recording [ orderEmail ] (routes [ "listOrders" ])
            |> ignore

            Expect.equal
                asked.Value
                [
                    EgressContext.create EgressBoundary.RpcResponse ClassifiedRoutes.AnyCaller
                    |> EgressContext.withDestination "OrdersApi.getOrder"
                ]
                "one crossing per carried field of an unnarrowed method"

        testCase "a route is admitted on a surface the policy permits"
        <| fun () ->
            Expect.isEmpty
                (ClassifiedRoutes.refusals EgressGate.declaredDefaultPolicy [ orderEmail ] (routes []))
                "the default policy denies only the model boundary"

            Expect.isEmpty
                (ClassifiedRoutes.refusals deniesOnResponse [] (routes []))
                "nothing declared, nothing refused"

        testCase "a policy refusing a field on a route response names the handlers nothing checked"
        <| fun () ->
            let withUnread =
                routes []
                @ [
                    {
                        Module = "Uploads"
                        Routes = ClassifiedRoutes.empty
                        UnreadHandlers = 2
                    }
                ]

            Expect.equal
                (ClassifiedRoutes.unkeptClaims deniesOnResponse [ orderEmail; orderTotal ] withUnread)
                [
                    "Uploads serves 2 route handler(s) added with ServerModule.withHandlers, which the classification check cannot read; the policy refuses Order.CustomerEmail on a route response, and nothing checked that these handlers do not return them."
                ]
                "only the module with unread handlers, and only the refused field"

            Expect.isEmpty
                (ClassifiedRoutes.unkeptClaims EgressGate.declaredDefaultPolicy [ orderEmail ] withUnread)
                "a policy that admits every field on a route response implies nothing about them"

        testCase "a narrowing declaration naming no method of the module is refused"
        <| fun () ->
            Expect.equal
                (ClassifiedRoutes.refusals EgressGate.declaredDefaultPolicy [] (routes [ "getOrdr" ]))
                [
                    "Orders: withNarrowedResponses names 'getOrdr', which no guarded API of the module has"
                ]
                "a typo cannot stand for a narrowing"
    ]

/// An entity store that records what reached it and answers nothing else.
type private RecordingStore() =
    let saved = System.Collections.Generic.List<obj>()
    member _.Saved = List.ofSeq saved

    interface ToolUp.Platform.Infra.IEntityStore.IEntityStore with
        member _.Save<'T>(_, _, entity: 'T) = async {
            saved.Add(box entity)

            return
                Ok {
                    EntityTypes.EntityRef.Id = "o1"
                    EntityTypes.EntityRef.Type = "Order"
                    EntityTypes.EntityRef.Version = 1
                }
        }

        member _.SaveIfVersion<'T>(_, _, entity: 'T, expected) = async {
            saved.Add(box entity)

            return
                Ok {
                    EntityTypes.EntityRef.Id = "o1"
                    EntityTypes.EntityRef.Type = "Order"
                    EntityTypes.EntityRef.Version = expected + 1
                }
        }

        member _.Get<'T>(_, _, _) : Async<Result<'T, EntityTypes.EntityError>> = failwith "unused"
        member _.GetVersion<'T>(_, _, _, _) : Async<Result<'T, EntityTypes.EntityError>> = failwith "unused"
        member _.ListVersions<'T>(_, _, _) : Async<EntityTypes.EntityRef<'T> list> = failwith "unused"
        member _.Delete(_, _, _, _) = failwith "unused"
        member _.DeleteIfVersion(_, _, _, _, _) = failwith "unused"

        member _.FindByIndex<'T>(_, _, _, _) : Async<Result<EntityTypes.EntityRef<'T> list, EntityTypes.EntityError>> =
            failwith "unused"

        member _.Count(_, _) = failwith "unused"
        member _.ListAll<'T>(_, _, _, _) : Async<EntityTypes.EntityRef<'T> list> = failwith "unused"
        member _.Query<'T>(_, _) : Async<Result<'T list, EntityTypes.EntityError>> = failwith "unused"

let private order = {
    Id = "o1"
    Type = "Order"
    Version = 1
    CustomerEmail = "a@b.example"
    Total = 12m
    Contact = Some { Phone = "0123" }
}

let private writeTests =
    let classifier =
        DefaultFieldClassifier.create [ orderEmail; orderPhone; orderTotal ]

    let actor = EntityTypes.EntityPrincipal.system

    testList "ClassifiedWriteGuard" [
        testCaseAsync "a write carrying the placeholder in a classified field is refused, named and not persisted"
        <| async {
            let inner = RecordingStore()

            let guarded =
                ClassifiedWriteGuard(classifier, inner) :> ToolUp.Platform.Infra.IEntityStore.IEntityStore

            let redacted = {
                order with
                    CustomerEmail = ClassificationGate.RedactedPlaceholder
                    Contact =
                        Some {
                            Phone = ClassificationGate.RedactedPlaceholder
                        }
            }

            let! saved = guarded.Save("t1", actor, redacted)
            let! savedIfVersion = guarded.SaveIfVersion("t1", actor, redacted, 1)

            for result in [ saved; savedIfVersion ] do
                match result with
                | Error(EntityTypes.InvalidEntityShape message) ->
                    Expect.stringContains message "Order.CustomerEmail, Order.Contact.Phone" "each field named"
                | other -> failtestf "expected the write refused, got %A" other

            Expect.isEmpty inner.Saved "nothing reached the store"
        }

        testCaseAsync "a write of real values, or of the placeholder in an unclassified field, passes"
        <| async {
            let inner = RecordingStore()

            let guarded =
                ClassifiedWriteGuard(classifier, inner) :> ToolUp.Platform.Infra.IEntityStore.IEntityStore

            let! real = guarded.Save("t1", actor, order)

            let! notDeclared =
                guarded.Save(
                    "t1",
                    actor,
                    {
                        order with
                            Id = ClassificationGate.RedactedPlaceholder
                    }
                )

            Expect.isOk real "real values are written"
            Expect.isOk notDeclared "no classification, no refusal"
            Expect.hasLength inner.Saved 2 "both reached the store"
        }
    ]

[<Tests>]
let tests =
    testList "ToolUp.Platform.Classification" [
        IFieldClassifierContract.tests "DefaultFieldClassifier" fixture
        gateTests
        registryTests
        routeTests
        writeTests
    ]