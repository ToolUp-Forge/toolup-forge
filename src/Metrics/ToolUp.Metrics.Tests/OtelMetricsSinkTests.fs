// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Metrics.Tests.OtelMetricsSinkTests

open System
open System.Diagnostics.Metrics
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Metrics
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Metrics.OpenTelemetry

// ─── OtelMetricsSink — a metric used as a kind it is not registered as ──
//
// A name has one registered kind. Emitting it as another is a caller's
// mistake: the observation is dropped, the caller is not failed, and the
// sink says so once per name, however often the call site repeats it.

let private metric name kind : MetricRegistration = {
    Module = None
    Definition = {
        Name = name
        Kind = kind
        Description = "test metric"
        Unit = "1"
        Tags = []
    }
}

let private registrations = [
    metric "test.counter" Counter
    metric "test.histogram" (Histogram [ 1.0; 10.0 ])
    metric "test.gauge" Gauge
]

/// Run `body` against a sink on a meter of its own, and return the
/// measurements it published and the warnings it logged, oldest first.
let private run (body: IMetricsSink -> unit) : (string * float) list * string list =
    let meterName = $"ToolUp.Metrics.Tests.{Guid.NewGuid():N}"
    let measurements = ResizeArray<string * float>()
    let warnings = ResizeArray<string>()

    let logger =
        { new ILogger with
            member _.Debug _ = ()
            member _.Info _ = ()

            member _.Warn message =
                lock warnings (fun () -> warnings.Add message)

            member _.Error(_, _) = ()
        }

    use listener = new MeterListener()

    listener.InstrumentPublished <-
        fun instrument source ->
            if instrument.Meter.Name = meterName then
                source.EnableMeasurementEvents instrument

    listener.SetMeasurementEventCallback<double>(fun instrument value _ _ ->
        lock measurements (fun () -> measurements.Add(instrument.Name, value)))

    listener.Start()

    use sink =
        new OtelMetricsSink(registrations, logger, meterName = meterName, meterVersion = "1.0.0")

    body sink
    listener.RecordObservableInstruments()
    List.ofSeq measurements, List.ofSeq warnings

let tests =
    testList "OtelMetricsSink" [

        testCase "each registered kind reaches its own instrument and logs nothing"
        <| fun _ ->
            let measurements, warnings =
                run (fun sink ->
                    sink.Increment("test.counter", Map.empty)
                    sink.Record("test.histogram", 5.0, Map.empty)
                    sink.SetGauge("test.gauge", 7.0, Map.empty))

            Expect.equal
                measurements
                [ "test.counter", 1.0; "test.histogram", 5.0; "test.gauge", 7.0 ]
                "one measurement per emission"

            Expect.isEmpty warnings "a correct emission is not reported"

        testCase "a counter then recorded as a histogram drops the observation and warns once"
        <| fun _ ->
            let measurements, warnings =
                run (fun sink ->
                    sink.Increment("test.counter", Map.empty)
                    sink.Record("test.counter", 5.0, Map.empty)
                    sink.Record("test.counter", 6.0, Map.empty)
                    sink.Increment("test.counter", Map.empty))

            Expect.equal
                measurements
                [ "test.counter", 1.0; "test.counter", 1.0 ]
                "the counter keeps counting and the recorded values are dropped"

            Expect.hasLength warnings 1 "two wrong calls on one name are one warning"
            Expect.stringContains warnings[0] "test.counter" "the warning names the metric"
            Expect.stringContains warnings[0] "counter" "the warning names the registered kind"
            Expect.stringContains warnings[0] "Record" "the warning names the call that was made"

        testCase "every wrong pairing is dropped, and each name is reported once"
        <| fun _ ->
            let measurements, warnings =
                run (fun sink ->
                    sink.SetGauge("test.counter", 1.0, Map.empty)
                    sink.Record("test.counter", 1.0, Map.empty)
                    sink.Increment("test.histogram", Map.empty)
                    sink.SetGauge("test.histogram", 1.0, Map.empty)
                    sink.Increment("test.gauge", Map.empty)
                    sink.Record("test.gauge", 1.0, Map.empty))

            Expect.isEmpty measurements "no wrong pairing publishes a measurement"

            for name in [ "test.counter"; "test.histogram"; "test.gauge" ] do
                let about = warnings |> List.filter (fun line -> line.Contains name)
                Expect.hasLength about 1 $"{name} is reported once across both wrong calls"

        testCase "a name nobody registered is dropped without a warning"
        <| fun _ ->
            let measurements, warnings =
                run (fun sink -> sink.Increment("test.unknown", Map.empty))

            Expect.isEmpty measurements "an unregistered name publishes nothing"
            Expect.isEmpty warnings "an unregistered name is not a kind mismatch"
    ]