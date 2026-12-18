/// The SendGrid sink's start-up check.
module ToolUp.Platform.NotificationChannels.Email.SendGridValidator

open System
open ToolUp.Platform.ConfigValidation
open ToolUp.Platform.NotificationChannels.Email.SendGrid

/// The start-up check a setup comes to. A configured setup answers `Ok`: the sender is set, and the API key is
/// probed by the health check. An unconfigured one answers one `Warning` line, the start-up finding, saying mail is
/// not configured, which settings are missing and that every email is refused until they are set.
let ofSetup (setup: SendGridSetup) : IConfigValidator =
    let result =
        match setup with
        | SendGridSetup.Configured _ -> Ok
        | SendGridSetup.Unconfigured missing -> Warning(notConfigured missing)

    { new IConfigValidator with
        member _.Name = "sendgrid-notification"
        member _.Timeout = TimeSpan.FromSeconds 1.0
        member _.Validate() = async { return result }
    }