namespace ToolUp.Remoting.Server


module Errors =
    let unhandled (funcName: string) = {
        error = sprintf "Error occured while running the function %s" funcName
        ignored = true
        handled = false
    }

    let ignored (funcName: string) = {
        error = sprintf "Error occured while running the function %s" funcName
        ignored = true
        handled = true
    }

    let propagated (value: obj) = {
        error = value
        ignored = false
        handled = true
    }

    /// A propagated error the caller can act on, answered with a 4xx status
    /// instead of the fault's 500. An error handler returns
    /// `ErrorResult.Propagate(Errors.refusal 403 message)`; the body is
    /// `propagated message`, unchanged. The status rides the result rather
    /// than the response, so nothing a handler leaves on the response decides
    /// what a fault answers.
    [<NoComparison; NoEquality>]
    type internal Refusal = { Status: int; Error: obj }

    let internal refusal (status: int) (value: obj) : obj = box { Status = status; Error = value }

    /// The status and envelope of a propagated error: a refusal's own status
    /// when it is a client error, and 500 for anything else, so a refusal
    /// cannot answer a fault with a success.
    let internal propagatedWithStatus (value: obj) : int * obj =
        match value with
        | :? Refusal as r when r.Status >= 400 && r.Status < 500 -> r.Status, box (propagated r.Error)
        | :? Refusal as r -> 500, box (propagated r.Error)
        | _ -> 500, box (propagated value)

    /// Categorised error envelope. Same shape as `propagated` plus a
    /// `category` field for client-side branching. Category strings are the
    /// lowercase DU case names ("user", "system", "ratelimit", "auth",
    /// "notfound", "validation"). This variant stamps the supplied
    /// `__schema_version`.
    /// `Errors.categorised` retains the default-1 behaviour for backwards
    /// compatibility with internal callers; adapters that consume
    /// `RemotingOptions.SchemaVersion` use the explicit variant.
    let categorisedWithSchema
        (schemaVersion: int)
        (category: ErrorCategory)
        (value: obj)
        : CategorisedErrorResult<obj> =
        let categoryString =
            match category with
            | ErrorCategory.User -> "user"
            | ErrorCategory.System -> "system"
            | ErrorCategory.RateLimit -> "ratelimit"
            | ErrorCategory.Auth -> "auth"
            | ErrorCategory.NotFound -> "notfound"
            | ErrorCategory.Validation -> "validation"

        {
            error = value
            ignored = false
            handled = true
            category = categoryString
            __schema_version = schemaVersion
        }

    let categorised (category: ErrorCategory) (value: obj) : CategorisedErrorResult<obj> =
        categorisedWithSchema 1 category value