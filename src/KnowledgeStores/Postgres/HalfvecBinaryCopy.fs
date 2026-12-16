// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The binary wire format of pgvector's `halfvec` and `vector` types, and of
/// PostgreSQL's `COPY ... (FORMAT BINARY)` stream, written with the BCL alone.
///
/// The store bulk-loads chunks through `NpgsqlConnection.BeginRawBinaryCopy`,
/// which hands it the raw stream: every field is encoded here, so no pgvector
/// client package is needed. A `halfvec` field is what the server's
/// `halfvec_recv` reads — `int16` dimensions, `int16` zero, then one
/// big-endian IEEE-754 binary16 word per component; a `vector` field is the
/// same header followed by big-endian binary32 components (`vector_recv`).
module ToolUp.KnowledgeStores.Postgres.HalfvecBinaryCopy

open System
open System.Buffers.Binary
open System.IO
open System.Text

/// How an embedding column stores its components.
[<RequireQualifiedAccess>]
type EmbeddingStorage =
    /// pgvector `halfvec(N)`: IEEE-754 binary16, two bytes a component.
    | Halfvec
    /// pgvector `vector(N)`: IEEE-754 binary32, four bytes a component.
    | Vector

/// The SQL spelling of each storage.
[<RequireQualifiedAccess>]
module EmbeddingStorage =

    /// The column type, `halfvec(N)` or `vector(N)`.
    let columnType (storage: EmbeddingStorage) (dimensions: int) : string =
        match storage with
        | EmbeddingStorage.Halfvec -> $"halfvec({dimensions})"
        | EmbeddingStorage.Vector -> $"vector({dimensions})"

    /// The HNSW operator class for cosine distance over the column.
    let cosineOps (storage: EmbeddingStorage) : string =
        match storage with
        | EmbeddingStorage.Halfvec -> "halfvec_cosine_ops"
        | EmbeddingStorage.Vector -> "vector_cosine_ops"

    /// Bytes a component occupies on the wire.
    let componentBytes (storage: EmbeddingStorage) : int =
        match storage with
        | EmbeddingStorage.Halfvec -> 2
        | EmbeddingStorage.Vector -> 4

/// The most components either type holds: the `int16` the header carries.
[<Literal>]
let MaxDimensions = 16000

let private headerBytes = 4

/// The binary field `halfvec_recv` / `vector_recv` reads for `components`.
/// Raises `ArgumentException` for an empty vector, one longer than
/// `MaxDimensions`, or a component that is not finite once stored (a
/// `halfvec` component beyond ±65504 overflows to infinity), naming the
/// component: the server refuses such a field, so it is refused here first.
let encode (storage: EmbeddingStorage) (components: float32 array) : byte array =
    if isNull components || components.Length = 0 then
        invalidArg (nameof components) "An embedding needs at least one component."

    if components.Length > MaxDimensions then
        invalidArg
            (nameof components)
            (sprintf "An embedding holds at most %d components; got %d." MaxDimensions components.Length)

    let width = EmbeddingStorage.componentBytes storage
    let bytes = Array.zeroCreate<byte> (headerBytes + width * components.Length)
    BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(0, 2), int16 components.Length)
    BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(2, 2), 0s)

    components
    |> Array.iteri (fun i c ->
        let at = headerBytes + width * i

        match storage with
        | EmbeddingStorage.Halfvec ->
            let half = Half.op_Explicit c

            if not (Half.IsFinite half) then
                invalidArg
                    (nameof components)
                    (sprintf "Component %d (%g) is not finite as a half-precision value." i (float c))

            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at, 2), BitConverter.HalfToUInt16Bits half)
        | EmbeddingStorage.Vector ->
            if not (Single.IsFinite c) then
                invalidArg (nameof components) (sprintf "Component %d is not finite." i)

            BinaryPrimitives.WriteSingleBigEndian(bytes.AsSpan(at, 4), c))

    bytes

/// The components a binary field holds, widened to `float32`: the inverse of
/// `encode` up to the storage's precision. Raises `ArgumentException` for a
/// field whose length does not match its header.
let decode (storage: EmbeddingStorage) (field: byte array) : float32 array =
    if isNull field || field.Length < headerBytes then
        invalidArg (nameof field) "A binary embedding field carries a four-byte header."

    let dimensions =
        int (BinaryPrimitives.ReadInt16BigEndian(ReadOnlySpan(field, 0, 2)))

    let width = EmbeddingStorage.componentBytes storage

    if field.Length <> headerBytes + width * dimensions then
        invalidArg
            (nameof field)
            (sprintf "The header names %d components; the field holds %d bytes." dimensions field.Length)

    Array.init dimensions (fun i ->
        let at = headerBytes + width * i

        match storage with
        | EmbeddingStorage.Halfvec ->
            float32 (BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16BigEndian(ReadOnlySpan(field, at, 2))))
        | EmbeddingStorage.Vector -> BinaryPrimitives.ReadSingleBigEndian(ReadOnlySpan(field, at, 4)))

/// One field of a `COPY ... (FORMAT BINARY)` row.
[<RequireQualifiedAccess>]
type CopyField =
    | Null
    | Text of string
    | Int32 of int
    /// A `jsonb` field: the format version byte, then the JSON text.
    | Jsonb of json: string
    | Embedding of storage: EmbeddingStorage * components: float32 array

/// The `COPY` binary stream: signature, flags and header extension, then one
/// tuple per row (an `int16` field count, each field as an `int32` length and
/// its bytes, `-1` for NULL), then the `int16` `-1` trailer.
[<RequireQualifiedAccess>]
module CopyStream =

    /// The eleven-byte signature, a zero flags word and a zero-length header
    /// extension.
    let header: byte array =
        Array.concat [
            [|
                byte 'P'
                byte 'G'
                byte 'C'
                byte 'O'
                byte 'P'
                byte 'Y'
                10uy
                255uy
                13uy
                10uy
                0uy
            |]
            Array.zeroCreate 8
        ]

    /// The end-of-data marker.
    let trailer: byte array = [| 255uy; 255uy |]

    let private fieldBytes (field: CopyField) : byte array option =
        match field with
        | CopyField.Null -> None
        | CopyField.Text s -> Some(Encoding.UTF8.GetBytes s)
        | CopyField.Int32 n ->
            let b = Array.zeroCreate 4
            BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(), n)
            Some b
        | CopyField.Jsonb json -> Some(Array.append [| 1uy |] (Encoding.UTF8.GetBytes json))
        | CopyField.Embedding(storage, components) -> Some(encode storage components)

    /// One tuple's bytes.
    let encodeRow (fields: CopyField list) : byte array =
        use buffer = new MemoryStream()
        let word = Array.zeroCreate<byte> 4
        BinaryPrimitives.WriteInt16BigEndian(word.AsSpan(0, 2), int16 fields.Length)
        buffer.Write(word, 0, 2)

        for field in fields do
            match fieldBytes field with
            | None ->
                BinaryPrimitives.WriteInt32BigEndian(word.AsSpan(), -1)
                buffer.Write(word, 0, 4)
            | Some bytes ->
                BinaryPrimitives.WriteInt32BigEndian(word.AsSpan(), bytes.Length)
                buffer.Write(word, 0, 4)
                buffer.Write(bytes, 0, bytes.Length)

        buffer.ToArray()

    /// Write a whole stream of `rows` to `target`: the header, each tuple and
    /// the trailer.
    let write (target: Stream) (rows: CopyField list seq) : unit =
        target.Write(header, 0, header.Length)

        for row in rows do
            let bytes = encodeRow row
            target.Write(bytes, 0, bytes.Length)

        target.Write(trailer, 0, trailer.Length)