// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The number fixtures at the precision boundary, run on both
/// hosts. Two families, and the second is the reason the first exists.
module ToolUp.AI.Wire.Conformance.NumberFixtures

open ToolUp.AI.Wire
open ToolUp.Remoting.Json

/// `(name, value built through the builders, wire bytes)`. Every number here
/// is one a double represents exactly, and every golden is the text the
/// float-backed writer emitted for it before that model was retired (pinned
/// against that writer first, then held against its successor): the
/// wire bytes of such a number did not move.
let builtPairs: (string * JsonValue * string) list = [
    "int32 max", jint 2147483647, "2147483647"
    "int32 min", jint -2147483648, "-2147483648"
    "zero", jint 0, "0"
    "integral float", jnum 42.0, "42"
    "negative integral float", jnum -7.0, "-7"
    "largest integral below 1e15", jnum 999999999999999.0, "999999999999999"
    "half", jnum 0.5, "0.5"
    "negative fraction", jnum -2.25, "-2.25"
    "three and a quarter", jnum 3.25, "3.25"
    "shortest round-trip of 0.1", jnum 0.1, "0.1"
    "a usage block",
    jobj [ "input_tokens", jint 1234; "output_tokens", jint 56; "temperature", jnum 0.7 ],
    "{\"input_tokens\":1234,\"output_tokens\":56,\"temperature\":0.7}"
]

/// Wire texts that must survive `JsonHost.parse` then `JsonHost.serialize`
/// byte for byte. Each sits at or past a boundary a double cannot hold: the
/// first integer above 2^53, the 64-bit limits, a decimal written to thirty
/// places, an integer wider than any machine word, an exponent past a
/// double's range. A large id or a money amount in a tool call is exactly
/// this shape.
let roundTrips: (string * string) list = [
    "2^53 + 1", "9007199254740993"
    "-(2^53 + 1)", "-9007199254740993"
    "int64 max", "9223372036854775807"
    "int64 min", "-9223372036854775808"
    "uint64 max", "18446744073709551615"
    "0.1 to thirty places", "0.100000000000000000000000000000"
    "pi to thirty places", "3.141592653589793238462643383279"
    "thirty-digit integer", "123456789012345678901234567890"
    "exponent past a double", "1e400"
    "integral in value, not in form", "1.0"
    "negative zero", "-0"
    "upper-case exponent", "1E+20"
    "money in a tool call",
    "{\"amount\":12345678901234567.89,\"id\":9007199254740993,\"rate\":0.100000000000000000000000000000}"
]

let private zeros (count: int) : string = String.replicate count "0"

/// `(name, number token, asInt, asInt64, asDecimal)`. What the exact readers
/// answer, on both hosts. A reader that cannot hold a number says `None`: it
/// never answers zero for a number that is not zero, and never a whole number
/// for one that is not whole. The long fractions are also the tokens that a
/// host's own decimal parser may not return from, so a run that stops here
/// has found that defect again.
let exactReads: (string * string * int option * int64 option * decimal option) list = [
    // Whole numbers, however they are written.
    "a count", "42", Some 42, Some 42L, Some 42m
    "past Int32", "2147483648", None, Some 2147483648L, Some 2147483648m
    "a count written with a fraction", "7.0", Some 7, Some 7L, Some 7m
    "a count written to forty places", "7." + zeros 40, Some 7, Some 7L, Some 7m
    "a count written with an exponent", "1e3", Some 1000, Some 1000L, Some 1000m
    "a count written with a negative exponent", "-1200E-2", Some -12, Some -12L, Some -12m
    "a count written with a padded exponent", "12e+0001", Some 120, Some 120L, Some 120m
    "a count whose point the exponent moves", "0." + zeros 30 + "5e31", Some 5, Some 5L, Some 5m
    "int64 max with a fraction", "9223372036854775807.0", None, Some 9223372036854775807L, Some 9223372036854775807m
    "int64 min with a fraction", "-9223372036854775808.0", None, Some -9223372036854775808L, Some -9223372036854775808m
    "one past int64 max", "9223372036854775808.0", None, None, Some 9223372036854775808m
    "one past int64 min", "-9223372036854775809.0", None, None, Some -9223372036854775809m
    "the largest power of ten in an int64", "1e18", None, Some 1000000000000000000L, Some 1000000000000000000m
    "the next power of ten", "1e19", None, None, Some 10000000000000000000m

    // Numbers that are not whole.
    "a fraction", "0.25", None, None, Some 0.25m
    "a fraction written with an exponent", "25e-2", None, None, Some 0.25m

    // Past decimal's range.
    "decimal max", "79228162514264337593543950335", None, None, Some 79228162514264337593543950335m
    "one past decimal max", "79228162514264337593543950336", None, None, None
    "one past decimal min", "-79228162514264337593543950336", None, None, None
    "ten to the 29", "1e29", None, None, None
    "past a double", "1e400", None, None, None
    "an exponent no reader can write out", "1e999999999", None, None, None
    "an exponent past Int64", "1e99999999999999999999", None, None, None

    // Nonzero, and below decimal's smallest step.
    "the smallest step", "1e-28", None, None, Some 0.0000000000000000000000000001m
    "the smallest step written out", "0." + zeros 27 + "1", None, None, Some 0.0000000000000000000000000001m
    "the smallest negative step", "-1e-28", None, None, Some -0.0000000000000000000000000001m
    "half the smallest step", "5e-29", None, None, None
    "just under the smallest step", "9.9e-29", None, None, None
    "a tiny exponent", "1e-400", None, None, None
    "a tiny negative number", "-1e-400", None, None, None
    "a tiny exponent past Int64", "1e-99999999999999999999", None, None, None
    "a digit after 29 zeros", "0." + zeros 29 + "1", None, None, None
    "a digit after 31 zeros", "0." + zeros 31 + "1", None, None, None
    "a negative digit after 31 zeros", "-0." + zeros 31 + "1", None, None, None
    "a digit after a thousand zeros", "0." + zeros 1000 + "1", None, None, None

    // Zero, however it is written.
    "zero", "0", Some 0, Some 0L, Some 0m
    "negative zero", "-0", Some 0, Some 0L, Some 0m
    "zero with a fraction", "0.000", Some 0, Some 0L, Some 0m
    "negative zero with a fraction", "-0.0", Some 0, Some 0L, Some 0m
    "zero to forty places", "0." + zeros 40, Some 0, Some 0L, Some 0m
    "zero with a tiny exponent", "0e-400", Some 0, Some 0L, Some 0m
    "zero with a large exponent", "0e999999999", Some 0, Some 0L, Some 0m
    "zero with an exponent past Int64", "0.0e99999999999999999999", Some 0, Some 0L, Some 0m
]

/// `(name, number token)`. Not whole, but only past the digits a decimal
/// holds, so a reader that asks a rounded decimal takes each for a whole
/// number. The integer readers answer `None`.
let notWhole: (string * string) list = [
    "just over one", "1." + zeros 31 + "1"
    "just over nine, at a decimal's last place", "9." + zeros 27 + "1"
    "just under one", "0." + String.replicate 40 "9"
    "just past int64 max", "9223372036854775807." + zeros 30 + "1"
]

/// `(name, number token, the decimal as it prints)`. On both hosts: a token of
/// up to 28 characters keeps the zeros it was written with, and a longer one
/// prints its digits alone. Each case is also written back and read again, so
/// a small debit cannot come back as a credit.
let printedDecimals: (string * string * string) list = [
    "a short amount", "7.50", "7.50"
    "a short fraction", "0.050", "0.050"
    "a short count with an exponent", "1200e-2", "12.00"
    "a short zero", "0.000", "0.000"
    "the longest token kept as written", "7." + zeros 26, "7." + zeros 26
    "the shortest token printed as its digits", "7." + zeros 27, "7"
    "a long negative amount", "-12.5" + zeros 40, "-12.5"
    "a long zero", "0." + zeros 40, "0"
    "a small negative amount", "-0.05", "-0.05"
    "a small negative amount that ends in a zero", "-0.050", "-0.050"
    "a small negative amount with an exponent", "-0.5e-1", "-0.05"
    "a small negative amount as digits and an exponent", "-5e-2", "-0.05"
    "a long small negative amount", "-0.05" + zeros 40, "-0.05"
    "negative zero", "-0", "0"
    "negative zero with a fraction", "-0.0", "0.0"
]

/// `(name, number token, rounded to 2 places, floor, ceiling)`. A decimal that
/// was read rounds as the number it is.
let roundedDecimals: (string * string * decimal * decimal * decimal) list = [
    "a small amount", "0.055", 0.06m, 0m, 1m
    "a small amount that ends in a zero", "0.0550", 0.06m, 0m, 1m
    "a small negative amount", "-0.055", -0.06m, -1m, 0m
    "an amount below every place", "0.0000004", 0m, 0m, 1m
    "an amount above one", "1.055", 1.06m, 1m, 2m
]

/// A nonzero digit after a long run of zeros. A reader whose time is quadratic
/// in the run takes many seconds over it, and a linear one milliseconds.
let longRun: string = "0." + String.replicate 250 (zeros 1000) + "1"