// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.CsvCell

// The one cell escaper for every CSV a user downloads. A spreadsheet reads a
// cell that begins with `=`, `+`, `-`, `@`, tab or carriage return as a
// formula, so the cell is first prefixed with a single quote (the cell then
// reads as text), and only then quoted per RFC 4180. Every character used is
// plain string API, so the module is Fable-safe and the server exports and the
// client download share it.
//
// A negative number is a cell that begins with `-`, so it is prefixed too:
// the export trades numeric fidelity of negative values for never emitting a
// live formula.

/// True when a spreadsheet would read a cell starting with `c` as a formula.
let private startsFormula (c: char) =
    c = '=' || c = '+' || c = '-' || c = '@' || c = '\t' || c = '\r'

/// Neutralise a leading formula character, then apply RFC 4180 quoting
/// (quote when the cell holds a comma, quote, LF or CR; double inner quotes).
let escape (raw: string) : string =
    let safe =
        if raw.Length > 0 && startsFormula raw.[0] then
            "'" + raw
        else
            raw

    if
        safe.Contains ","
        || safe.Contains "\""
        || safe.Contains "\n"
        || safe.Contains "\r"
    then
        "\"" + safe.Replace("\"", "\"\"") + "\""
    else
        safe