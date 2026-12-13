namespace Fuaran.DB.Session

open System
open System.Text
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider
open Fuaran.DB.WireDecode

/// Outcome of deterministic verification and replay of a `VerificationBundle` against a
/// dataset model, policy, source snapshot, and optional host signature verifier.
[<RequireQualifiedAccess>]
type BundleReplayVerdict =
    /// Signature (when checked), model/policy admission, split placement, source fingerprint,
    /// parameter commitment, and re-evaluated result digest all agree.
    | Verified
    /// Policy admission failed, model hash mismatched, admitted pipeline hash disagreed, split
    /// explanation diverged, or digest commitment violated the session recording rule.
    | PolicyRefused
    /// The snapshot's source fingerprint or reported schema drifted from the bundle's attested
    /// source state, or an expected fingerprint reading was missing.
    | SourceDrifted
    /// Re-evaluation over the snapshot failed, parameter commitment did not match, row count
    /// differed, or the recomputed result digest (`Plain` or `Committed`) differed.
    | ResultMismatch
    /// Host signature envelope was missing when required, malformed, failed verification, or
    /// did not cover the bundle's canonical in-toto statement.
    | SignatureInvalid

/// Source fingerprint claim carried inside a `VerificationBundle`.
type BundleSourceFingerprint =
    {
        /// Source node identifier (`""` when no fingerprint guarded the request).
        SourceId: string
        /// Fingerprint method declared on the source, when present.
        Method: FingerprintMethod option
        /// Disclosure kind (`Exact` or `Heuristic`), when present.
        Kind: FingerprintKind option
        /// Canonical `sha256:` digest of the source reading (`""` when unguarded).
        Digest: string
        /// Full fingerprint reading, emitted only when recordable so no unrecordable `MaxChange`
        /// value leaks into the bundle.
        Reading: FingerprintReading option
    }

/// Fold-split placement explanation inside a `VerificationBundle`: how many planned steps lowered
/// to the statement vs ran locally in the reference evaluator.
type BundleSplitExplanation =
    {
        /// Number of planned steps lowered into the database statement.
        Lowered: int
        /// Total number of planned steps.
        Planned: int
        /// Optional refusal tag placing the boundary, or `None` when every step lowered.
        Boundary: string option
        /// Local suffix steps, redacted under the session recording rule when unrecordable.
        Suffix: Transform list
        /// Count of literals/bound values redacted from `Suffix`.
        SuffixRedacted: int
        /// Human-readable step-by-step split explanation (`FoldSplit.describe`).
        Summary: string list
    }

/// Opaque host-attached signature envelope at the DSSE attestation seam.
/// `Fuaran.DB.Session` takes zero dependency on any external signing assembly; hosts attach DSSE
/// signatures here and supply a verification callback at replay time.
type BundleSignature =
    {
        /// Payload media type covered by `Signature` (typically `application/vnd.in-toto+json`).
        PayloadType: string
        /// Key identifier in the host keyring.
        KeyId: string
        /// Base64-encoded signature over `Export.pae PayloadType (ReplayVerifier.statementBytes bundle)`.
        Signature: string
    }

/// Host-supplied signature verification callback: receives the attached `BundleSignature` and the
/// canonical PAE bytes over the bundle's in-toto statement (`Export.pae`).
type SignatureVerifier = BundleSignature -> byte[] -> bool

/// Canonical, cross-pillar verification bundle (`fuaran-db-session` predicate) joining model hash,
/// source fingerprint, admitted pipeline hash, bound parameter commitment, split explanation, result
/// digest, fact citations, and optional host signature.
type VerificationBundle =
    {
        /// Bundle wire schema version (`1`).
        Version: int
        /// Session identifier (`SessionHeader.Session`).
        SessionId: string
        /// Request identifier (`RequestRecord.Id`).
        RequestId: string
        /// Session op-stream head hash at bundle creation (64 lowercase hex).
        SessionHead: string
        /// Dataset model root identifier.
        ModelId: string
        /// Canonical `sha256:` digest of the `DatasetModel` (`SessionHash.model`).
        DatasetModelHash: string
        /// Target dialect identifier.
        Dialect: string
        /// Dialect version declared when the session opened.
        DialectVersion: string
        /// Provider assembly version (`major.minor.patch`).
        ProviderVersion: string
        /// Target model table name.
        Table: string
        /// Admitted requesting subject principal.
        Principal: string
        /// Policy admission tier (`AdmitMode.RegisteredTemplate` or `AdmitMode.AdHoc`).
        AdmitMode: AdmitMode
        /// Source fingerprint address and (when recordable) reading guarding the statement.
        SourceFingerprint: BundleSourceFingerprint
        /// Canonical `sha256:` hash of the admitted pipeline (`Fuaran.Compute.Pipeline.hash`).
        AdmittedPipelineHash: string
        /// Pipeline hash minting rule identifier (`compute-pipeline-sha256-v1`).
        PipelineHashAlgorithm: string
        /// Statement identity hash (`SessionHash.statement`).
        StatementHash: string
        /// Cryptographic commitment to bound parameters (`Plain` when recordable, `Committed`
        /// under the host's >=16-byte secret otherwise).
        BoundParamCommitment: ResultDigest
        /// Lowered vs local-suffix split explanation.
        SplitExplanation: BundleSplitExplanation
        /// Digest of the final result table (`Plain` when recordable, `Committed` under the host's
        /// >=16-byte secret otherwise).
        ResultDigest: ResultDigest
        /// Final result row count.
        RowCount: int
        /// `Some MaxRows` when the statement's rows were cut at the admitted `MaxRows` and the answer
        /// read from the first `MaxRows` of them (`Answer.TrimmedAt`, DECISIONS.md D36); `None`
        /// otherwise. Written only when present, so a bundle with no cut keeps its bytes.
        TrimmedAt: int option
        /// Cited external fact identifiers derived from or referenced by this request, sorted and
        /// distinct.
        FactRefs: string list
        /// Timestamp when the request finished.
        RecordedAt: string
        /// Optional host-attached signature envelope at the DSSE signing seam.
        Signature: BundleSignature option
    }

/// Snapshot executor callback used during deterministic replay: receives the lowered statement and
/// physical snapshot tables built via `PlacementLaws.physicalTables`.
type SnapshotExecute = Statement -> Map<string, Table> -> Result<Cell list list, string>

/// Independent verification inputs supplied to `ReplayVerifier.verify` and `verifyDetailed`.
type ReplayInputs =
    {
        /// Dataset model to validate and admit against.
        Model: ModelNode
        /// Requesting subject principal, attributes, and grants.
        Subject: Subject
        /// Expected policy admission tier.
        AdmitMode: AdmitMode
        /// Target model table name.
        Table: string
        /// Grouped operands referenced by joins in `Pipeline`.
        Operands: Operand list
        /// Original requested pipeline before admission rewrites.
        Pipeline: Transform list
        /// Scalar, list, and clock bindings used for lowering and suffix execution.
        Bindings: Bindings
        /// Target dialect for lowering (`DialectVersion` is checked against the bundle when `Some`).
        Dialect: Dialect
        /// Optional expected dialect version; when `None`, uses the bundle's declared version.
        DialectVersion: string option
        /// Snapshot tables keyed by model table name.
        Snapshot: Map<string, Table>
        /// Pure executor over physical tables (such as `ReplayVerifier.ofDialectExecutor ReferenceDialect.execute`).
        Execute: SnapshotExecute
        /// Current snapshot source fingerprint reading, required when the bundle records a guard.
        CurrentFingerprint: FingerprintReading option
        /// Optional reported source schema checked for drift via `Drift.check`.
        ReportedSchema: ReportedSchema option
        /// Host secret (at least 16 UTF-8 bytes) required to verify `Committed` commitments/digests.
        Secret: string option
        /// Optional signature verification callback; when `Some`, `bundle.Signature` must be present
        /// and verify cleanly.
        VerifySignature: SignatureVerifier option
    }

/// Detailed verification report pairing `BundleReplayVerdict` with diagnostic context and
/// recomputed digests.
type BundleVerificationReport =
    {
        /// Typed deterministic replay verdict.
        Verdict: BundleReplayVerdict
        /// Human-readable reason for the verdict.
        Detail: string
        /// Recomputed admitted pipeline hash when policy admission succeeded.
        RecomputedPipelineHash: string option
        /// Recomputed final result digest when replay evaluation succeeded.
        RecomputedResultDigest: ResultDigest option
    }

/// Canonical `VerificationBundle` codec, `fuaran-db-session` in-toto predicate projection, and
/// deterministic offline `ReplayVerifier` (`validator:Fuaran.DB.Session.ReplayVerifier`).
[<RequireQualifiedAccess>]
module ReplayVerifier =

    /// Registered predicate short name in the cross-domain evidence pack registry (`roadmap-engine#932` `U1`).
    [<Literal>]
    let PredicateName = "fuaran-db-session"

    /// Registered in-toto predicate type URI for a `Fuaran.DB.Session` verification bundle.
    [<Literal>]
    let PredicateType = "https://fuaran-data.io/attestation/fuaran-db-session/v0.1"

    /// Supported `VerificationBundle` wire schema version.
    [<Literal>]
    let Version = 1

    let private isLowerHex (s: string) =
        s.Length > 0
        && s |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))

    let private isPrefixedSha256 (s: string) =
        s.StartsWith("sha256:", StringComparison.Ordinal)
        && s.Length = 71
        && isLowerHex (s.Substring 7)

    let private admitModeTag (m: AdmitMode) =
        match m with
        | AdmitMode.RegisteredTemplate -> "registeredTemplate"
        | AdmitMode.AdHoc -> "adHoc"

    let private admitModeOf (path: string) (s: string) : Result<AdmitMode, WireError> =
        match s with
        | "registeredTemplate" -> Ok AdmitMode.RegisteredTemplate
        | "adHoc" -> Ok AdmitMode.AdHoc
        | other -> Error(WireError.UnknownKind(path, other, [ "registeredTemplate"; "adHoc" ]))

    let private optional (name: string) (v: JVal option) =
        v |> Option.map (fun j -> name, j) |> Option.toList

    let private optVal
        (path: string)
        (name: string)
        (fs: (string * JVal) list)
        (decode: JVal -> Result<'a, WireError>)
        =
        match SessionWire.optField name fs with
        | None -> Ok None
        | Some v -> decode v |> Result.map Some

    let private sourceFingerprintJson (sf: BundleSourceFingerprint) : JVal =
        JObj(
            [ "sourceId", JStr sf.SourceId; "digest", JStr sf.Digest ]
            @ optional "method" (sf.Method |> Option.map ModelWire.fingerprintJson)
            @ optional "kind" (sf.Kind |> Option.map (SessionWire.kindTag >> JStr))
            @ optional "reading" (sf.Reading |> Option.map SessionWire.readingJson)
        )

    let private splitExplanationJson (sp: BundleSplitExplanation) : JVal =
        JObj(
            [ "lowered", JInt sp.Lowered; "planned", JInt sp.Planned ]
            @ optional "boundary" (sp.Boundary |> Option.map JStr)
            @ [ "suffix", SessionWire.pipelineJson sp.Suffix
                "suffixRedacted", JInt sp.SuffixRedacted
                "summary", JArr(sp.Summary |> List.map JStr) ]
        )

    let private signatureJson (sigEnv: BundleSignature) : JVal =
        JObj
            [ "payloadType", JStr sigEnv.PayloadType
              "keyid", JStr sigEnv.KeyId
              "sig", JStr sigEnv.Signature ]

    let private bundleFields (includeSignature: bool) (b: VerificationBundle) : (string * JVal) list =
        [ "version", JInt b.Version
          "sessionId", JStr b.SessionId
          "requestId", JStr b.RequestId
          "sessionHead", JStr b.SessionHead
          "modelId", JStr b.ModelId
          "datasetModelHash", JStr b.DatasetModelHash
          "dialect", JStr b.Dialect
          "dialectVersion", JStr b.DialectVersion
          "providerVersion", JStr b.ProviderVersion
          "table", JStr b.Table
          "principal", JStr b.Principal
          "admitMode", JStr(admitModeTag b.AdmitMode)
          "sourceFingerprint", sourceFingerprintJson b.SourceFingerprint
          "admittedPipelineHash", JStr b.AdmittedPipelineHash
          "pipelineHashAlgorithm", JStr b.PipelineHashAlgorithm
          "statementHash", JStr b.StatementHash
          "boundParamCommitment", SessionWire.digestJson b.BoundParamCommitment
          "splitExplanation", splitExplanationJson b.SplitExplanation
          "resultDigest", SessionWire.digestJson b.ResultDigest
          "rowCount", JInt b.RowCount
          "factRefs", JArr(b.FactRefs |> List.map JStr)
          "recordedAt", JStr b.RecordedAt ]
        @ optional "trimmedAt" (b.TrimmedAt |> Option.map JInt)
        @ if includeSignature then
              optional "signature" (b.Signature |> Option.map signatureJson)
          else
              []

    /// Canonical `fuaran-db-session` predicate JSON (`JVal`) excluding the outer host signature.
    let predicateJson (bundle: VerificationBundle) : JVal = JObj(bundleFields false bundle)

    /// Canonical UTF-8 bytes of `predicateJson bundle`.
    let predicateBytes (bundle: VerificationBundle) : byte[] =
        Encoding.UTF8.GetBytes(Canonical.write Rendering.CrossHost (predicateJson bundle))

    /// Canonical in-toto Statement v1 (`JVal`) carrying the `fuaran-db-session` predicate and whose
    /// subject digest is the SHA-256 of `predicateBytes bundle`.
    let statementJson (bundle: VerificationBundle) : JVal =
        let predDigest =
            Hash.sha256Hex (Canonical.write Rendering.CrossHost (predicateJson bundle))

        JObj
            [ "_type", JStr Export.StatementType
              "subject",
              JArr
                  [ JObj
                        [ "name", JStr(bundle.SessionId + "/" + bundle.RequestId)
                          "digest", JObj [ "sha256", JStr predDigest ] ] ]
              "predicateType", JStr PredicateType
              "predicate", predicateJson bundle ]

    /// Canonical UTF-8 bytes of the `fuaran-db-session` in-toto Statement v1 (what a DSSE
    /// signer signs via `Export.pae`).
    let statementBytes (bundle: VerificationBundle) : byte[] =
        Encoding.UTF8.GetBytes(Canonical.write Rendering.CrossHost (statementJson bundle))

    /// Attach a host signature to `bundle` using `Export.pae Export.PayloadType (statementBytes bundle)`.
    let sign (signer: Signer) (bundle: VerificationBundle) : VerificationBundle =
        let unsigned = { bundle with Signature = None }
        let pae = Export.pae Export.PayloadType (statementBytes unsigned)

        { unsigned with
            Signature =
                Some
                    { PayloadType = Export.PayloadType
                      KeyId = signer.KeyId
                      Signature = Convert.ToBase64String(signer.Sign pae) } }

    /// Canonical wire JSON object (`JVal`) for the complete `VerificationBundle` (including optional
    /// host `signature`).
    let encodeJson (bundle: VerificationBundle) : JVal = JObj(bundleFields true bundle)

    /// Canonical wire JSON text for the complete `VerificationBundle`.
    let encode (bundle: VerificationBundle) : string =
        Canonical.write Rendering.CrossHost (encodeJson bundle)

    let private requireSha256 (path: string) (s: string) : Result<string, WireError> =
        if isPrefixedSha256 s then
            Ok s
        else
            Error(WireError.WrongShape(path, "a sha256:<64 lowercase hex> digest"))

    let private requireHex64 (path: string) (s: string) : Result<string, WireError> =
        if s.Length = 64 && isLowerHex s then
            Ok s
        else
            Error(WireError.WrongShape(path, "64 lowercase hex digits"))

    let private requireNonEmpty (path: string) (s: string) : Result<string, WireError> =
        if String.IsNullOrWhiteSpace s then
            Error(WireError.WrongShape(path, "a non-empty string"))
        else
            Ok s

    let private sourceFingerprintOf (path: string) (v: JVal) : Result<BundleSourceFingerprint, WireError> =
        result {
            let! fs = fieldsOf path v
            do! only path [ "sourceId"; "digest"; "method"; "kind"; "reading" ] fs
            let! sourceId = str path "sourceId" fs
            let! digest = str path "digest" fs

            let! method = optVal path "method" fs (fun mv -> ModelWire.fingerprintOf (path + ".method") mv)

            let! kind =
                optVal path "kind" fs (fun kv ->
                    match kv with
                    | JStr k -> SessionWire.kindOf (path + ".kind") k
                    | _ -> Error(WireError.WrongShape(path + ".kind", "a string")))

            let! reading = optVal path "reading" fs (fun rv -> SessionWire.readingOf (path + ".reading") rv)

            do!
                if digest = "" then
                    if sourceId <> "" || method.IsSome || kind.IsSome || reading.IsSome then
                        Error(
                            WireError.WrongShape(
                                path,
                                "an unguarded sourceFingerprint must omit method/kind/reading and set sourceId empty"
                            )
                        )
                    else
                        Ok()
                else
                    requireNonEmpty (path + ".sourceId") sourceId
                    |> Result.bind (fun _ -> requireSha256 (path + ".digest") digest |> Result.map ignore)

            return
                { SourceId = sourceId
                  Method = method
                  Kind = kind
                  Digest = digest
                  Reading = reading }
        }

    let private splitExplanationOf (path: string) (v: JVal) : Result<BundleSplitExplanation, WireError> =
        result {
            let! fs = fieldsOf path v
            do! only path [ "lowered"; "planned"; "boundary"; "suffix"; "suffixRedacted"; "summary" ] fs
            let! lowered = intField path "lowered" fs
            let! planned = intField path "planned" fs
            let! boundary = SessionWire.optStr path "boundary" fs
            let! suffix = SessionWire.pipelineOf path "suffix" fs
            let! suffixRedacted = intField path "suffixRedacted" fs
            let! summary = strList path "summary" fs

            do!
                if lowered < 0 || planned < lowered || suffixRedacted < 0 then
                    Error(WireError.WrongShape(path, "non-negative counts with planned >= lowered"))
                else
                    Ok()

            return
                { Lowered = lowered
                  Planned = planned
                  Boundary = boundary
                  Suffix = suffix
                  SuffixRedacted = suffixRedacted
                  Summary = summary }
        }

    let private signatureOf (path: string) (v: JVal) : Result<BundleSignature, WireError> =
        result {
            let! fs = fieldsOf path v
            do! only path [ "payloadType"; "keyid"; "sig" ] fs

            let! payloadType =
                str path "payloadType" fs
                |> Result.bind (requireNonEmpty (path + ".payloadType"))

            let! keyId = str path "keyid" fs |> Result.bind (requireNonEmpty (path + ".keyid"))
            let! signature = str path "sig" fs |> Result.bind (requireNonEmpty (path + ".sig"))

            return
                { PayloadType = payloadType
                  KeyId = keyId
                  Signature = signature }
        }

    let private decodeCoreJson (allowSignature: bool) (v: JVal) : Result<VerificationBundle, WireError> =
        let p = "$"

        let allowed =
            [ "version"
              "sessionId"
              "requestId"
              "sessionHead"
              "modelId"
              "datasetModelHash"
              "dialect"
              "dialectVersion"
              "providerVersion"
              "table"
              "principal"
              "admitMode"
              "sourceFingerprint"
              "admittedPipelineHash"
              "pipelineHashAlgorithm"
              "statementHash"
              "boundParamCommitment"
              "splitExplanation"
              "resultDigest"
              "rowCount"
              "factRefs"
              "recordedAt"
              "trimmedAt" ]
            @ (if allowSignature then [ "signature" ] else [])

        result {
            let! fs = fieldsOf p v
            do! only p allowed fs
            let! version = intField p "version" fs

            do!
                if version <> Version then
                    Error(WireError.UnsupportedVersion(version, [ Version ]))
                else
                    Ok()

            let! sessionId = str p "sessionId" fs |> Result.bind (requireNonEmpty "$.sessionId")
            let! requestId = str p "requestId" fs |> Result.bind (requireNonEmpty "$.requestId")
            let! sessionHead = str p "sessionHead" fs |> Result.bind (requireHex64 "$.sessionHead")
            let! modelId = str p "modelId" fs |> Result.bind (requireNonEmpty "$.modelId")
            let! datasetModelHash = str p "datasetModelHash" fs |> Result.bind (requireSha256 "$.datasetModelHash")
            let! dialect = str p "dialect" fs |> Result.bind (requireNonEmpty "$.dialect")
            let! dialectVersion = str p "dialectVersion" fs |> Result.bind (requireNonEmpty "$.dialectVersion")
            let! providerVersion = str p "providerVersion" fs |> Result.bind (requireNonEmpty "$.providerVersion")
            let! table = str p "table" fs |> Result.bind (requireNonEmpty "$.table")
            let! principal = str p "principal" fs |> Result.bind (requireNonEmpty "$.principal")
            let! modeStr = str p "admitMode" fs
            let! admitMode = admitModeOf "$.admitMode" modeStr
            let! sfVal = field p "sourceFingerprint" fs
            let! sourceFingerprint = sourceFingerprintOf "$.sourceFingerprint" sfVal

            let! admittedPipelineHash =
                str p "admittedPipelineHash" fs
                |> Result.bind (requireSha256 "$.admittedPipelineHash")

            let! pipelineHashAlgorithm =
                str p "pipelineHashAlgorithm" fs
                |> Result.bind (requireNonEmpty "$.pipelineHashAlgorithm")

            let! statementHash = str p "statementHash" fs |> Result.bind (requireSha256 "$.statementHash")
            let! paramVal = field p "boundParamCommitment" fs
            let! boundParamCommitment = SessionWire.digestOf "$.boundParamCommitment" paramVal
            let! splitVal = field p "splitExplanation" fs
            let! splitExplanation = splitExplanationOf "$.splitExplanation" splitVal
            let! resVal = field p "resultDigest" fs
            let! resultDigest = SessionWire.digestOf "$.resultDigest" resVal
            let! rowCount = intField p "rowCount" fs

            do!
                if rowCount < 0 then
                    Error(WireError.WrongShape("$.rowCount", "a non-negative integer"))
                else
                    Ok()

            let! trimmedAt = optInt p "trimmedAt" fs

            do!
                match trimmedAt with
                | Some n when n < 0 -> Error(WireError.WrongShape("$.trimmedAt", "a non-negative integer"))
                | _ -> Ok()

            let! factRefs = strList p "factRefs" fs
            let! _ = traverse (fun i f -> requireNonEmpty (sprintf "$.factRefs[%d]" i) f) factRefs

            let! recordedAt = str p "recordedAt" fs |> Result.bind (requireNonEmpty "$.recordedAt")

            let! signature =
                if allowSignature then
                    optVal p "signature" fs (signatureOf "$.signature")
                else
                    Ok None

            return
                { Version = version
                  SessionId = sessionId
                  RequestId = requestId
                  SessionHead = sessionHead
                  ModelId = modelId
                  DatasetModelHash = datasetModelHash
                  Dialect = dialect
                  DialectVersion = dialectVersion
                  ProviderVersion = providerVersion
                  Table = table
                  Principal = principal
                  AdmitMode = admitMode
                  SourceFingerprint = sourceFingerprint
                  AdmittedPipelineHash = admittedPipelineHash
                  PipelineHashAlgorithm = pipelineHashAlgorithm
                  StatementHash = statementHash
                  BoundParamCommitment = boundParamCommitment
                  SplitExplanation = splitExplanation
                  ResultDigest = resultDigest
                  RowCount = rowCount
                  TrimmedAt = trimmedAt
                  FactRefs = factRefs
                  RecordedAt = recordedAt
                  Signature = signature }
        }

    /// Decode a `VerificationBundle` from a parsed `JVal`.
    let decodeJson (v: JVal) : Result<VerificationBundle, WireError> = decodeCoreJson true v

    /// Decode a `VerificationBundle` from canonical JSON text.
    let decode (text: string) : Result<VerificationBundle, WireError> =
        Json.parse text |> Result.mapError WireError.NotJson |> Result.bind decodeJson

    /// Decode a `VerificationBundle` from canonical `fuaran-db-session` in-toto Statement v1 UTF-8
    /// bytes (verifying `_type`, `predicateType`, and `subject[0].digest.sha256` over the predicate).
    let decodeStatement (bytes: byte[]) (signature: BundleSignature option) : Result<VerificationBundle, WireError> =
        let text = Encoding.UTF8.GetString bytes

        Json.parse text
        |> Result.mapError WireError.NotJson
        |> Result.bind (fun root ->
            result {
                let! fs = fieldsOf "$" root
                do! only "$" [ "_type"; "subject"; "predicateType"; "predicate" ] fs
                let! stmtType = str "$" "_type" fs

                do!
                    if stmtType <> Export.StatementType then
                        Error(WireError.WrongShape("$._type", Export.StatementType))
                    else
                        Ok()

                let! predType = str "$" "predicateType" fs

                do!
                    if predType <> PredicateType then
                        Error(WireError.WrongShape("$.predicateType", PredicateType))
                    else
                        Ok()

                let! subjects = arr "$" "subject" fs

                do!
                    if List.length subjects <> 1 then
                        Error(WireError.WrongShape("$.subject", "a single subject entry"))
                    else
                        Ok()

                let! subFs = fieldsOf "$.subject[0]" subjects[0]
                do! only "$.subject[0]" [ "name"; "digest" ] subFs

                let! _ =
                    str "$.subject[0]" "name" subFs
                    |> Result.bind (requireNonEmpty "$.subject[0].name")

                let! digestVal = field "$.subject[0]" "digest" subFs
                let! digestFs = fieldsOf "$.subject[0].digest" digestVal
                do! only "$.subject[0].digest" [ "sha256" ] digestFs

                let! statedDigest =
                    str "$.subject[0].digest" "sha256" digestFs
                    |> Result.bind (requireHex64 "$.subject[0].digest.sha256")

                let! predVal = field "$" "predicate" fs
                let computedDigest = Hash.sha256Hex (Canonical.write Rendering.CrossHost predVal)

                do!
                    if statedDigest <> computedDigest then
                        Error(
                            WireError.WrongShape(
                                "$.subject[0].digest.sha256",
                                sprintf "matches canonical predicate sha256 (%s)" computedDigest
                            )
                        )
                    else
                        Ok()

                let! bundle = decodeCoreJson false predVal
                return { bundle with Signature = signature }
            })

    /// Build a `VerificationBundle` from a completed request in `session`.
    let ofSession
        (requestId: string)
        (factRefs: string list)
        (signer: Signer option)
        (session: Session)
        : Result<VerificationBundle, string> =
        match session.State.Header, Map.tryFind requestId session.State.Requests with
        | None, _ -> Error "session has not been opened"
        | _, None -> Error(sprintf "unknown request '%s'" requestId)
        | Some header, Some req ->
            match
                req.Outcome,
                req.Statement,
                req.Split,
                Map.tryFind requestId session.AdmittedMap,
                Map.tryFind requestId session.LoweredMap,
                Map.tryFind requestId session.ContextMap
            with
            | Some(Outcome.Finished(rowCount, resultDigest, recordedAt)),
              Some(stmtRecord, _),
              Some splitRecord,
              Some admitted,
              Some lowered,
              Some ctx ->
                let bindings = ctx.Bindings |> Option.defaultValue Bindings.none
                let unrecordable = SessionOps.unrecordable header.Recordable req
                let recordable = List.isEmpty unrecordable
                let secretOpt = if recordable then None else Some session.CommitSecret

                match Pipeline.hash admitted.Pipeline, SessionHash.tryCommitBindings secretOpt bindings with
                | Error e, _ -> Error("could not hash admitted pipeline: " + e)
                | _, Error e -> Error("could not commit bound parameters: " + e)
                | Ok pipelineHash, Ok paramCommitment ->
                    let sourceFingerprint =
                        match List.tryLast req.Guards, ctx.GuardReading with
                        | Some g, Some(srcId, trueReading) when g.Source = srcId ->
                            { SourceId = srcId
                              Method = Some g.Method
                              Kind = Some g.Kind
                              Digest = SessionHash.fingerprintReading trueReading
                              Reading = if List.isEmpty g.Withheld then Some g.Reading else None }
                        | _ ->
                            { SourceId = ""
                              Method = None
                              Kind = None
                              Digest = ""
                              Reading = None }

                    let cleanFactRefs =
                        factRefs
                        |> List.filter (fun s -> not (String.IsNullOrWhiteSpace s))
                        |> List.distinct
                        |> List.sort

                    let bundle =
                        { Version = Version
                          SessionId = header.Session
                          RequestId = req.Id
                          SessionHead = session.Head
                          ModelId = header.Model
                          DatasetModelHash = header.ModelHash
                          Dialect = header.Dialect
                          DialectVersion = header.DialectVersion
                          ProviderVersion = header.ProviderVersion
                          Table = ctx.Table
                          Principal = ctx.Subject.Principal
                          AdmitMode = ctx.Mode
                          SourceFingerprint = sourceFingerprint
                          AdmittedPipelineHash = pipelineHash
                          PipelineHashAlgorithm = Pipeline.hashAlgorithm
                          StatementHash = stmtRecord.Hash
                          BoundParamCommitment = paramCommitment
                          SplitExplanation =
                            { Lowered = splitRecord.Lowered
                              Planned = List.length lowered.Split.Plan.Planned
                              Boundary = splitRecord.Boundary
                              Suffix = splitRecord.Suffix
                              SuffixRedacted = splitRecord.Redacted
                              Summary = FoldSplit.describe lowered.Split }
                          ResultDigest = resultDigest
                          RowCount = rowCount
                          TrimmedAt =
                            match stmtRecord.RowCap, req.Returned with
                            | Some cap, Some(returned, _, _) when returned > cap -> Some cap
                            | _ -> None
                          FactRefs = cleanFactRefs
                          RecordedAt = recordedAt
                          Signature = None }

                    Ok(
                        match signer with
                        | Some s -> sign s bundle
                        | None -> bundle
                    )
            | Some(Outcome.Failed(code, _)), _, _, _, _, _ ->
                Error(sprintf "request '%s' failed (%s) and has no finished result to bundle" requestId code)
            | _ -> Error(sprintf "request '%s' is incomplete; finish lowering and running before exporting" requestId)

    /// Adapt a dialect executor returning `Result<Cell list list, EvalError>` (such as
    /// `Fuaran.DB.Conformance.ReferenceDialect.execute`) to `SnapshotExecute`.
    let ofDialectExecutor
        (executor: Statement -> Map<string, Table> -> Result<Cell list list, EvalError>)
        : SnapshotExecute =
        fun stmt tables -> executor stmt tables |> Result.mapError Session.evalErrorCode

    let private report
        (verdict: BundleReplayVerdict)
        (detail: string)
        (pipeHash: string option)
        (resDigest: ResultDigest option)
        =
        { Verdict = verdict
          Detail = detail
          RecomputedPipelineHash = pipeHash
          RecomputedResultDigest = resDigest }

    let private digestMatchesRecordability (recordable: bool) (d: ResultDigest) =
        match recordable, d with
        | true, ResultDigest.Plain _
        | false, ResultDigest.Committed _ -> true
        | _ -> false

    let private tryBase64 (s: string) : byte[] option =
        if String.IsNullOrWhiteSpace s then
            None
        else
            try
                let bytes = Convert.FromBase64String s
                if bytes.Length = 0 then None else Some bytes
            with :? FormatException ->
                None

    let private checkSignature (verifyOpt: SignatureVerifier option) (bundle: VerificationBundle) : string option =
        match bundle.Signature, verifyOpt with
        | None, Some _ -> Some "signature verification requested, but bundle carries no signature"
        | None, None -> None
        | Some sigEnv, _ ->
            if String.IsNullOrWhiteSpace sigEnv.KeyId then
                Some "bundle signature carries an empty key id"
            elif sigEnv.PayloadType <> Export.PayloadType then
                Some(sprintf "unexpected signature payloadType '%s'" sigEnv.PayloadType)
            else
                match tryBase64 sigEnv.Signature with
                | None -> Some "bundle signature is not valid non-empty base64"
                | Some _ ->
                    match verifyOpt with
                    | None -> None
                    | Some verifier ->
                        let pae = Export.pae sigEnv.PayloadType (statementBytes bundle)

                        if verifier sigEnv pae then
                            None
                        else
                            Some(sprintf "signature verification failed for key '%s'" sigEnv.KeyId)

    let private checkDrift (inputs: ReplayInputs) (sf: BundleSourceFingerprint) : string option =
        let schemaDrift =
            match inputs.ReportedSchema with
            | Some reported when sf.SourceId <> "" ->
                match Drift.check inputs.Model sf.SourceId reported with
                | Some ds ->
                    let drifted =
                        ds
                        |> List.tryFind (function
                            | TableDrift.Drifted _
                            | TableDrift.MissingAtSource _ -> true
                            | TableDrift.InStep _
                            | TableDrift.Unmodelled _ -> false)

                    drifted |> Option.map (sprintf "reported source schema drifted: %A")
                | None -> Some(sprintf "bundle source '%s' is not declared by the model" sf.SourceId)
            | _ -> None

        match schemaDrift with
        | Some msg -> Some msg
        | None ->
            if sf.Digest = "" then
                match inputs.CurrentFingerprint with
                | Some _ -> Some "snapshot provided a fingerprint reading where bundle recorded none"
                | None -> None
            else
                match inputs.CurrentFingerprint with
                | None -> Some "bundle requires a current source fingerprint reading, none was supplied"
                | Some current ->
                    let currentDigest = SessionHash.fingerprintReading current

                    if currentDigest <> sf.Digest then
                        Some(sprintf "source fingerprint digest drifted: expected %s, got %s" sf.Digest currentDigest)
                    else
                        match sf.Method, sf.Reading with
                        | Some m, Some recorded ->
                            match Fingerprint.compare m recorded current with
                            | FingerprintVerdict.Unchanged
                            | FingerprintVerdict.NoChangeSeen _ -> None
                            | FingerprintVerdict.Changed what ->
                                Some("source fingerprint moved: " + String.concat "; " what)
                            | FingerprintVerdict.Incomparable reason ->
                                Some("source fingerprint incomparable: " + reason)
                        | _ -> None

    /// Verify and deterministically replay `bundle` against `inputs`, returning a full
    /// `BundleVerificationReport`.
    let verifyDetailed (inputs: ReplayInputs) (bundle: VerificationBundle) : BundleVerificationReport =
        if bundle.Version <> Version then
            report
                BundleReplayVerdict.SignatureInvalid
                (sprintf "unsupported bundle version %d" bundle.Version)
                None
                None
        else
            match checkSignature inputs.VerifySignature bundle with
            | Some sigErr -> report BundleReplayVerdict.SignatureInvalid sigErr None None
            | None ->
                let expectedModelHash = SessionHash.model inputs.Model

                let dialectVerOk =
                    match inputs.DialectVersion with
                    | Some v -> v = bundle.DialectVersion
                    | None -> true

                if inputs.Table <> bundle.Table then
                    report
                        BundleReplayVerdict.PolicyRefused
                        (sprintf "table mismatch: bundle names '%s', inputs name '%s'" bundle.Table inputs.Table)
                        None
                        None
                elif inputs.Subject.Principal <> bundle.Principal then
                    report
                        BundleReplayVerdict.PolicyRefused
                        (sprintf
                            "principal mismatch: bundle names '%s', inputs name '%s'"
                            bundle.Principal
                            inputs.Subject.Principal)
                        None
                        None
                elif inputs.AdmitMode <> bundle.AdmitMode then
                    report BundleReplayVerdict.PolicyRefused "admission mode mismatch" None None
                elif expectedModelHash <> bundle.DatasetModelHash then
                    report
                        BundleReplayVerdict.PolicyRefused
                        (sprintf
                            "dataset model hash mismatch: expected %s, bundle states %s"
                            expectedModelHash
                            bundle.DatasetModelHash)
                        None
                        None
                elif
                    inputs.Dialect.Name <> bundle.Dialect
                    || not dialectVerOk
                    || bundle.ProviderVersion <> SessionHash.providerVersion
                then
                    report BundleReplayVerdict.PolicyRefused "dialect or provider version mismatch" None None
                else
                    match
                        Policy.admitWithMode
                            inputs.AdmitMode
                            inputs.Model
                            inputs.Subject
                            inputs.Operands
                            (Ref inputs.Table)
                            inputs.Pipeline
                    with
                    | Error r -> report BundleReplayVerdict.PolicyRefused (Policy.describe r) None None
                    | Ok admitted ->
                        match Pipeline.hash admitted.Pipeline with
                        | Error e ->
                            report
                                BundleReplayVerdict.PolicyRefused
                                ("admitted pipeline cannot be hashed: " + e)
                                None
                                None
                        | Ok pipeHash ->
                            if
                                bundle.PipelineHashAlgorithm <> Pipeline.hashAlgorithm
                                || pipeHash <> bundle.AdmittedPipelineHash
                            then
                                report
                                    BundleReplayVerdict.PolicyRefused
                                    (sprintf
                                        "admitted pipeline hash mismatch: computed %s, bundle states %s"
                                        pipeHash
                                        bundle.AdmittedPipelineHash)
                                    (Some pipeHash)
                                    None
                            else
                                let modelRecordable =
                                    Model.spec inputs.Model |> Option.map _.Recordable |> Option.defaultValue []

                                let reads = Recording.reads inputs.Model admitted.Applied
                                let recordable = SessionOps.unrecordableReads modelRecordable reads |> List.isEmpty

                                if
                                    not (digestMatchesRecordability recordable bundle.ResultDigest)
                                    || not (digestMatchesRecordability recordable bundle.BoundParamCommitment)
                                then
                                    report
                                        BundleReplayVerdict.PolicyRefused
                                        "bundle digest or parameter commitment form violates session recording rule"
                                        (Some pipeHash)
                                        None
                                else
                                    match FoldSplit.lower admitted inputs.Dialect inputs.Bindings with
                                    | Error r ->
                                        report
                                            BundleReplayVerdict.PolicyRefused
                                            (Refusal.describe r)
                                            (Some pipeHash)
                                            None
                                    | Ok lowered ->
                                        let stmtId: StatementIdentity =
                                            { Text = lowered.Statement.Text
                                              Parameters =
                                                lowered.Statement.Parameters |> List.map (fun p -> p.Marker, p.Type)
                                              ModelHash = bundle.DatasetModelHash
                                              Dialect = bundle.Dialect
                                              DialectVersion = bundle.DialectVersion
                                              ProviderVersion = bundle.ProviderVersion }

                                        let expectedStmtHash = SessionHash.statement stmtId

                                        let expectedSuffix, expectedRedacted =
                                            if recordable then
                                                lowered.Suffix, 0
                                            else
                                                Recording.redact lowered.Suffix

                                        let expectedSplit: BundleSplitExplanation =
                                            { Lowered = lowered.Split.Lowered
                                              Planned = List.length lowered.Split.Plan.Planned
                                              Boundary = lowered.Split.Boundary |> Option.map Refusal.tag
                                              Suffix = expectedSuffix
                                              SuffixRedacted = expectedRedacted
                                              Summary = FoldSplit.describe lowered.Split }

                                        if expectedStmtHash <> bundle.StatementHash then
                                            report
                                                BundleReplayVerdict.PolicyRefused
                                                (sprintf
                                                    "statement hash mismatch: computed %s, bundle states %s"
                                                    expectedStmtHash
                                                    bundle.StatementHash)
                                                (Some pipeHash)
                                                None
                                        elif expectedSplit <> bundle.SplitExplanation then
                                            report
                                                BundleReplayVerdict.PolicyRefused
                                                "fold-split explanation diverges from lowered plan"
                                                (Some pipeHash)
                                                None
                                        else
                                            match checkDrift inputs bundle.SourceFingerprint with
                                            | Some driftErr ->
                                                report BundleReplayVerdict.SourceDrifted driftErr (Some pipeHash) None
                                            | None ->
                                                let secretOpt = if recordable then None else inputs.Secret

                                                if not recordable && secretOpt.IsNone then
                                                    report
                                                        BundleReplayVerdict.ResultMismatch
                                                        "unrecordable bundle requires a >=16-byte host commitment secret"
                                                        (Some pipeHash)
                                                        None
                                                else
                                                    match SessionHash.tryCommitBindings secretOpt inputs.Bindings with
                                                    | Error msg ->
                                                        report
                                                            BundleReplayVerdict.ResultMismatch
                                                            msg
                                                            (Some pipeHash)
                                                            None
                                                    | Ok expectedParamCommit ->
                                                        if expectedParamCommit <> bundle.BoundParamCommitment then
                                                            report
                                                                BundleReplayVerdict.ResultMismatch
                                                                "bound parameter commitment does not match bindings"
                                                                (Some pipeHash)
                                                                None
                                                        else
                                                            let physical =
                                                                PlacementLaws.physicalTables
                                                                    inputs.Model
                                                                    inputs.Snapshot

                                                            match inputs.Execute lowered.Statement physical with
                                                            | Error msg ->
                                                                report
                                                                    BundleReplayVerdict.ResultMismatch
                                                                    ("snapshot statement execution failed: " + msg)
                                                                    (Some pipeHash)
                                                                    None
                                                            | Ok rows ->
                                                                let resolve name =
                                                                    match Map.tryFind name inputs.Snapshot with
                                                                    | Some t -> Ok t
                                                                    | None -> Error(EvalError.UnresolvedSource name)

                                                                match
                                                                    FoldSplit.answer
                                                                        lowered
                                                                        resolve
                                                                        inputs.Bindings
                                                                        rows
                                                                with
                                                                | Error(Unanswered.Unreadable e) ->
                                                                    report
                                                                        BundleReplayVerdict.ResultMismatch
                                                                        ("snapshot result shape mismatch: "
                                                                         + ColumnCodec.errorString e)
                                                                        (Some pipeHash)
                                                                        None
                                                                | Error(Unanswered.RowCapReached r) ->
                                                                    report
                                                                        BundleReplayVerdict.ResultMismatch
                                                                        (RowCapReached.code
                                                                         + ": "
                                                                         + RowCapReached.describe r)
                                                                        (Some pipeHash)
                                                                        None
                                                                | Error(Unanswered.Evaluation e) ->
                                                                    report
                                                                        BundleReplayVerdict.ResultMismatch
                                                                        ("suffix evaluation failed: "
                                                                         + Session.evalErrorCode e)
                                                                        (Some pipeHash)
                                                                        None
                                                                | Ok answer when answer.TrimmedAt <> bundle.TrimmedAt ->
                                                                    report
                                                                        BundleReplayVerdict.ResultMismatch
                                                                        (sprintf
                                                                            "row-cap trim mismatch: bundle states %A, replayed %A"
                                                                            bundle.TrimmedAt
                                                                            answer.TrimmedAt)
                                                                        (Some pipeHash)
                                                                        None
                                                                | Ok { Table = finalTable } ->
                                                                    let actualRows = Table.rowCount finalTable

                                                                    if actualRows <> bundle.RowCount then
                                                                        report
                                                                            BundleReplayVerdict.ResultMismatch
                                                                            (sprintf
                                                                                "row count mismatch: expected %d, replayed %d"
                                                                                bundle.RowCount
                                                                                actualRows)
                                                                            (Some pipeHash)
                                                                            None
                                                                    else
                                                                        match SessionHash.tableText finalTable with
                                                                        | Error e ->
                                                                            report
                                                                                BundleReplayVerdict.ResultMismatch
                                                                                ("unencodable final table: " + e)
                                                                                (Some pipeHash)
                                                                                None
                                                                        | Ok finalText ->
                                                                            match
                                                                                SessionHash.tryResult
                                                                                    secretOpt
                                                                                    finalText
                                                                            with
                                                                            | Error msg ->
                                                                                report
                                                                                    BundleReplayVerdict.ResultMismatch
                                                                                    msg
                                                                                    (Some pipeHash)
                                                                                    None
                                                                            | Ok recomputed ->
                                                                                if recomputed = bundle.ResultDigest then
                                                                                    report
                                                                                        BundleReplayVerdict.Verified
                                                                                        "bundle signature, policy admission, split placement, source fingerprint, parameter commitment, and replayed result digest verified"
                                                                                        (Some pipeHash)
                                                                                        (Some recomputed)
                                                                                else
                                                                                    report
                                                                                        BundleReplayVerdict.ResultMismatch
                                                                                        "recomputed result digest does not match bundle result digest"
                                                                                        (Some pipeHash)
                                                                                        (Some recomputed)

    /// Deterministically verify and replay `bundle` against `inputs`, returning `BundleReplayVerdict`.
    let verify (inputs: ReplayInputs) (bundle: VerificationBundle) : BundleReplayVerdict =
        (verifyDetailed inputs bundle).Verdict
