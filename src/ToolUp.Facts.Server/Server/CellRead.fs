// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open System.Globalization
open Fuaran.Core

// ─── Reading one kernel cell ─────────────────────────────────────────
//
// The typed reads the Facts server makes of a cell of an evaluated table.
// Every match names every case and none has a default arm, so a case the
// kernel gains stops the build here rather than reading as absent.

module internal CellRead =

    /// The text a text cell holds.
    let text (cell: Cell) : string option =
        match cell with
        | Str s -> Some s
        | Null
        | Int _
        | Int64 _
        | Float _
        | Decimal _
        | Bool _
        | Date _
        | Timestamp _ -> None

    /// The instant a timestamp cell names; `DateTime.MinValue` for any other.
    let instant (cell: Cell) : DateTime =
        match cell with
        | Timestamp t -> FactBrowseSlice.parseTimestamp t
        | Null
        | Int _
        | Int64 _
        | Float _
        | Decimal _
        | Bool _
        | Str _
        | Date _ -> DateTime.MinValue

    /// Does the cell hold no value?
    let isNull (cell: Cell) : bool =
        match cell with
        | Null -> true
        | Int _
        | Int64 _
        | Float _
        | Decimal _
        | Bool _
        | Str _
        | Date _
        | Timestamp _ -> false

    /// The number a cell holds, as a decimal. Both integer widths and the
    /// decimal are exact: no integer passes through a float.
    let number (cell: Cell) : decimal option =
        match cell with
        | Decimal digits -> Some(Decimal.Parse(digits, NumberStyles.Float, CultureInfo.InvariantCulture))
        | Int i -> Some(decimal i)
        | Int64 i -> Some(decimal i)
        | Float f -> Some(decimal f)
        | Null
        | Bool _
        | Str _
        | Date _
        | Timestamp _ -> None

    /// The text of `cell` where `other` holds nothing: a fact id no policy
    /// withholds, a term no estimate was made for.
    let textWhereNull (cell: Cell, other: Cell) : string option =
        if isNull other then text cell else None