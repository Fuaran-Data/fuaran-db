namespace Fuaran.DB.Session

open System
open System.Text
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider

/// The five inputs that fix a statement. The reduction from a tree to a statement is pure, so these
/// are all a host needs to say which statement it ran: two hosts holding the same five hold the same
/// statement, and hash it to the same value.
type StatementIdentity =
    {
        /// The parameterised text.
        Text: string
        /// Each parameter's marker and type, in ordinal order.
        Parameters: (string * ColumnType) list
        /// `sha256:` over the model's canonical text.
        ModelHash: string
        /// The dialect's id.
        Dialect: string
        /// The dialect's version.
        DialectVersion: string
        /// The provider's version.
        ProviderVersion: string
    }

/// The hashes the record is keyed by. Every digest is `sha256:` and 64 lowercase hex digits over an
/// injective pre-image (`Hash.canonicalFields`), so two distinct inputs never share one.
[<RequireQualifiedAccess>]
module SessionHash =

    /// `sha256:` over a text's UTF-8 bytes.
    let digest (text: string) : string = "sha256:" + Hash.sha256Hex text

    /// The model's hash: over its canonical wire text.
    let model (root: ModelNode) : string = digest (ModelWire.encodeNode root)

    /// The provider's version, `major.minor.patch`, read from the provider assembly — never typed by a
    /// host, so two hosts on one provider build agree on it.
    let providerVersion: string =
        let v = typeof<Lowered>.Assembly.GetName().Version
        sprintf "%d.%d.%d" v.Major v.Minor v.Build

    /// The statement's hash: over its text, its parameter names and types, the model's hash, the
    /// dialect's id and version and the provider's version. No parameter VALUE enters it.
    let statement (i: StatementIdentity) : string =
        [ "fuaran-db/statement/1"; i.Text; string (List.length i.Parameters) ]
        @ (i.Parameters |> List.collect (fun (name, ty) -> [ name; ColumnType.tag ty ]))
        @ [ i.ModelHash; i.Dialect; i.DialectVersion; i.ProviderVersion ]
        |> Hash.canonicalFields
        |> digest

    /// The identity of a lowered statement under a session's header.
    let identityOf (header: SessionHeader) (s: Statement) : StatementIdentity =
        { Text = s.Text
          Parameters = s.Parameters |> List.map (fun p -> p.Marker, p.Type)
          ModelHash = header.ModelHash
          Dialect = header.Dialect
          DialectVersion = header.DialectVersion
          ProviderVersion = header.ProviderVersion }

    /// A bound cell as two fields of a pre-image — `Query.invocationKey`'s spelling, so the two keys
    /// read alike: a one-letter tag and the scalar rendering.
    let private cellFields (c: Cell) : string * string =
        match c with
        | Int v -> "i", string v
        | Float v -> "f", FloatLayout.canonical v
        | Bool v -> "b", (if v then "1" else "0")
        | Str v -> "s", v
        | Date v -> "d", v
        | Timestamp v -> "t", v
        | Decimal v -> "m", v
        | Int64 v -> "l", string v
        | Null -> "n", ""

    /// The capture key: `Query.invocationKey`'s pattern — the statement's identity, `#`, and a hash of
    /// the name-sorted bindings, three fields each (marker, cell tag, payload). The same statement with
    /// the same values has the same key, so a captured result answers it. SHA-256 rather than the
    /// invocation key's FNV-1a, so that two distinct bindings sharing a key is not merely unclaimed but
    /// out of reach.
    let captureKey (statementHash: string) (values: (string * Cell) list) : string =
        let fields =
            values
            |> List.sortBy fst
            |> List.collect (fun (name, v) ->
                let tag, payload = cellFields v
                [ name; tag; payload ])

        statementHash
        + "#"
        + Hash.sha256Hex (Hash.canonicalFields ("fuaran-db/capture/1" :: fields))

    /// A table's canonical columnar text, Core's (`ColumnCodec`); `Error` for a table that has none
    /// (a non-finite float).
    let tableText (t: Table) : Result<string, string> =
        ColumnCodec.tryEncode (Embedded t) |> Result.mapError ColumnCodec.errorString

    /// Minimum UTF-8 byte length (128 bits = 16 bytes) enforced on host commitment secrets for
    /// `ResultDigest.Committed` (`DECISIONS.md` D32).
    [<Literal>]
    let minSecretBytes = 16

    /// Validate a commitment secret: must be non-null, non-whitespace, and at least `minSecretBytes`
    /// UTF-8 bytes (128 bits). Returns `Ok ()` or `Error actualUtf8Bytes`.
    let validateSecret (secret: string) : Result<unit, int> =
        if isNull secret || String.IsNullOrWhiteSpace secret then
            let n =
                if isNull secret then
                    0
                else
                    Encoding.UTF8.GetByteCount secret

            Error n
        else
            let n = Encoding.UTF8.GetByteCount secret
            if n < minSecretBytes then Error n else Ok()

    let private checkSecret (secret: string) : Result<unit, string> =
        match validateSecret secret with
        | Ok() -> Ok()
        | Error actual ->
            Error(
                sprintf
                    "commitment secret must be non-blank and at least %d UTF-8 bytes (128 bits), got %d byte(s)"
                    minSecretBytes
                    actual
            )

    /// A result's digest: plain over its text when `secret` is `None`, committed under `Some s`
    /// after enforcing the 16-byte (128-bit) key floor. Returns `Error` when `Some s` is blank or
    /// shorter than `minSecretBytes`.
    let tryResult (secret: string option) (text: string) : Result<ResultDigest, string> =
        match secret with
        | None -> Ok(ResultDigest.Plain(digest text))
        | Some s ->
            checkSecret s
            |> Result.map (fun () ->
                ResultDigest.Committed(digest (Hash.canonicalFields [ "fuaran-db/commit/1"; s; text ])))

    /// A result's digest: plain over its text when `secret` is `None`, committed under it otherwise.
    /// Raises `ArgumentException` when `Some s` is blank or shorter than 16 UTF-8 bytes.
    let result (secret: string option) (text: string) : ResultDigest =
        match tryResult secret text with
        | Ok d -> d
        | Error msg -> invalidArg "secret" msg

    /// Canonical `sha256:` digest of a `FingerprintReading`, shared by `Session.budgetKey` and
    /// `VerificationBundle.SourceFingerprint`.
    let fingerprintReading (reading: FingerprintReading) : string =
        match reading with
        | FingerprintReading.Counter pos -> digest (Hash.canonicalFields [ "fp/counter/1"; pos ])
        | FingerprintReading.Tables ts ->
            let fields =
                ts
                |> List.sortBy _.Table
                |> List.collect (fun t -> [ t.Table; string t.Rows; sprintf "%A" t.MaxChange ])

            digest (Hash.canonicalFields ("fp/tables/1" :: fields))
        | FingerprintReading.File f ->
            digest (
                Hash.canonicalFields
                    [ "fp/file/1"
                      string f.Size
                      string f.ModifiedUtcTicks
                      f.ContentHash |> Option.defaultValue "" ]
            )

    let private clockFields (clock: ClockWitness option) : string list =
        match clock with
        | None -> [ "0" ]
        | Some fn ->
            let dtTag, dtVal = cellFields (fn NowGrain.Date)
            let tsTag, tsVal = cellFields (fn NowGrain.Timestamp)
            [ "1"; dtTag; dtVal; tsTag; tsVal ]

    /// Canonical pre-image of `Bindings`: sorted scalar parameters, sorted list parameters, and
    /// optional pinned clock witness evaluated at both `NowGrain.Date` and `NowGrain.Timestamp`.
    let bindingsText (bindings: Bindings) : string =
        let scalar =
            bindings.Params
            |> Map.toList
            |> List.sortBy fst
            |> List.collect (fun (name, c) ->
                let tag, payload = cellFields c
                [ name; tag; payload ])

        let lists =
            bindings.Lists
            |> Map.toList
            |> List.sortBy fst
            |> List.collect (fun (name, cs) ->
                [ name; string (List.length cs) ]
                @ (cs
                   |> List.collect (fun c ->
                       let tag, payload = cellFields c
                       [ tag; payload ])))

        Hash.canonicalFields (
            [ "fuaran-db/bindings/1"; string bindings.Params.Count ]
            @ scalar
            @ [ string bindings.Lists.Count ]
            @ lists
            @ clockFields bindings.Clock
        )

    /// Cryptographic commitment to `Bindings`: `Plain` when `secret` is `None` (recordable), or
    /// `Committed` under `Some s` (validated >= 16 bytes) when non-recordable.
    let tryCommitBindings (secret: string option) (bindings: Bindings) : Result<ResultDigest, string> =
        let text = bindingsText bindings

        match secret with
        | None -> Ok(ResultDigest.Plain(digest text))
        | Some s ->
            checkSecret s
            |> Result.map (fun () ->
                ResultDigest.Committed(digest (Hash.canonicalFields [ "fuaran-db/param-commit/1"; s; text ])))
