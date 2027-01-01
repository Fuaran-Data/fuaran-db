namespace Fuaran.DB.Session

open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open Fuaran.DB.Provider

/// What a host passes to run a statement: the statement and its bound values, the rows back in the
/// statement's column order, or an error the record does NOT carry (a driver's message can quote a
/// value; the record names the failure by code instead).
type Execute = Statement -> Result<Cell list list, string>

/// How a request's run ended, as the host sees it.
[<RequireQualifiedAccess>]
type RunFailure =
    /// The executor failed.
    | Execute of message: string
    /// The rows did not fit the statement.
    | Shape of message: string
    /// The local suffix failed.
    | Evaluate of EvalError
    /// A table carried a value with no canonical text (a non-finite float).
    | Unencodable of message: string
    /// The statement's rows were cut at the admitted `MaxRows`, and a step left after the split reads
    /// across them (DECISIONS.md D36). Recorded as `DB-ROW-CAP-REACHED`.
    | RowCapReached of RowCapReached

/// The composite key identifying a subject's ad hoc aggregate query budget scope against a
/// specific dataset model and source snapshot (DECISIONS.md D29).
type QueryBudgetKey =
    {
        /// The subject principal being accounted for.
        Subject: string
        /// The canonical hash of the `DatasetModel` (`SessionHash.model`).
        DatasetModelHash: string
        /// Canonical digest of the latest source fingerprint recorded in the session for the
        /// queried table's source, or `""` when no fingerprint has been recorded yet.
        SourceFingerprint: string
    }

/// A typed refusal returned by an `IQueryBudgetLedger` when a subject's ad hoc aggregate query
/// budget is exhausted or denied by host policy (DECISIONS.md D29).
type QueryBudgetRefusal =
    {
        /// Stable refusal code (e.g., `"DB-BUDGET-EXHAUSTED"`).
        Code: string
        /// Human-readable reason for the refusal.
        Reason: string
    }

/// Optional host-side query budget accounting seam (DECISIONS.md D29): keyed by
/// `(subject, datasetModelHash, sourceFingerprint)` so custodian and federated hosts can account
/// for repeated ad hoc aggregate queries without making false differential-privacy claims.
///
/// This seam is an operational query-accounting hook (count/rate/cost caps decided by the host);
/// it does not claim formal epsilon-delta differential privacy or inject noise.
type IQueryBudgetLedger =
    /// Attempt to debit one ad hoc aggregate query for `key` (for request `requestId` reading
    /// `table`). Returns `Ok ()` to admit the query or `Error refusal` to refuse it before execution.
    abstract member TryConsume:
        key: QueryBudgetKey * requestId: string * table: string -> Result<unit, QueryBudgetRefusal>

/// Why a budgeted session request was refused: either by `Policy` or by the host's
/// `IQueryBudgetLedger` (DECISIONS.md D29).
[<RequireQualifiedAccess>]
type RequestRefusal =
    /// Refused by `Policy.admitWithMode`.
    | Policy of PolicyRefusal
    /// Refused by the attached `IQueryBudgetLedger` for an ad hoc aggregate/keyed query.
    | Budget of QueryBudgetRefusal

/// Internal request execution context retained on `Session` so `ReplayVerifier.ofSession`
/// can construct a `VerificationBundle` without leaking secrets or re-querying inputs.
type internal RequestContext =
    { Mode: AdmitMode
      Subject: Subject
      Table: string
      Operands: Operand list
      Pipeline: Transform list
      Bindings: Bindings option
      GuardReading: (string * FingerprintReading) option }

/// A recording session: the record, its folded state, and what the host holds beside it and never
/// publishes — the model, the dialect, the secret results are committed under, the true fingerprint
/// readings, and each request's admitted pipeline and lowering. Built only through `Session`.
type Session =
    private
        { records: OpRecord<SessionOp> list
          state: SessionState
          actor: Actor
          model: ModelNode
          dialect: Dialect
          secret: string
          truth: Map<string, FingerprintReading>
          admitted: Map<string, Admitted>
          lowered: Map<string, Lowered>
          contexts: Map<string, RequestContext>
          budgetLedger: IQueryBudgetLedger option }

    /// The record, oldest first.
    member s.Records = s.records
    /// The record folded.
    member s.State = s.state
    /// The record's head: the last record's hash, `""` before the first.
    member s.Head = OpStream.head StreamConfig.canonical s.records
    member internal s.ModelNode = s.model
    member internal s.DialectSpec = s.dialect
    member internal s.CommitSecret = s.secret
    member internal s.TruthReadings = s.truth
    member internal s.AdmittedMap = s.admitted
    member internal s.LoweredMap = s.lowered
    member internal s.ContextMap = s.contexts

/// The account a record gives of one request — answered from the stream alone, with no database.
type Account =
    {
        /// The request.
        Request: string
        /// The table it read.
        Table: string
        /// The pipeline as received, and how many of its literals were withheld.
        Pipeline: Transform list * int
        /// The grouped operands its joins name, as received: each one's name, table and pipeline. The
        /// verdict holds each as rewritten, and its rules the row policies and floors applied inside.
        Operands: OperandRecord list
        /// The policy's verdict: the rules applied and the pipeline as rewritten, or the refusal.
        Verdict: Verdict option
        /// The statement it ran.
        Statement: StatementRecord option
        /// The schemas the sources had reported when it arrived.
        Schemas: Map<string, SchemaEntry>
        /// The fingerprints that guarded the statement.
        Guards: Guard list
        /// The statement's row count and result digest.
        Returned: (int * ResultDigest) option
        /// The outcome.
        Outcome: Outcome option
        /// When it arrived, ran and ended.
        Received: string
        /// When the statement ran.
        Ran: string option
    }

/// What a replay of one request reached.
[<RequireQualifiedAccess>]
type ReplayVerdict =
    /// The local suffix, run again over the captured rows, reached the recorded result.
    | Reached of digest: string
    /// It reached another result.
    | Diverged of recorded: string * replayed: string
    /// The record cannot replay it: the rows were withheld, never returned, or it did not finish.
    | NotCaptured of reason: string
    /// The suffix failed on the captured rows.
    | Unevaluable of reason: string
    /// The captured rows were cut at the admitted `MaxRows`, and the replay refused the steps after
    /// the split by the code the record ended with (DECISIONS.md D36).
    | Refused of code: string

/// The recorder, the reader, the capture and the replay (`domain:Fuaran.DB.Session`).
///
/// The host drives a request through four steps — `request` (the policy), `lower` (the provider),
/// `guard` (a fingerprint taken before the statement), `run` (the statement and the local suffix) —
/// and each appends what happened to the record. Nothing here opens a connection or reads a clock:
/// the host's executor runs the statement, and the host's clock readings arrive as text.
[<RequireQualifiedAccess>]
module Session =

    let private append (s: Session) (ops: SessionOp list) : Result<Session, SessionRejection> =
        ops
        |> List.fold
            (fun acc op ->
                acc
                |> Result.bind (fun (cur: Session) ->
                    OpStream.append SessionWire.stream cur.actor op cur.state cur.records
                    |> Result.map (fun (state, records) ->
                        { cur with
                            state = state
                            records = records })))
            (Ok s)

    let private header (s: Session) : SessionHeader =
        match s.state.Header with
        | Some h -> h
        | None -> invalidOp "a session is opened when it is built"

    /// Why a step cannot run for a request now: the reducer's own answer, as it would refuse the op.
    let private notReady (s: Session) (id: string) (op: string) : SessionRejection =
        match Map.tryFind id s.state.Requests with
        | None -> SessionRejection.UnknownRequest(id, s.state.Order)
        | Some r -> SessionRejection.OutOfOrder(id, op, SessionOps.next r)

    /// Stable `"DB-SESSION-EVAL-..."` wire code for an `EvalError` (`FS0025`-enforced exhaustive
    /// match with zero reflection).
    let evalErrorCode (e: EvalError) : string =
        match e with
        | EvalError.UnknownColumn _ -> "DB-SESSION-EVAL-UNKNOWNCOLUMN"
        | EvalError.TypeError _ -> "DB-SESSION-EVAL-TYPEERROR"
        | EvalError.AggError _ -> "DB-SESSION-EVAL-AGGERROR"
        | EvalError.JoinError _ -> "DB-SESSION-EVAL-JOINERROR"
        | EvalError.ArityError _ -> "DB-SESSION-EVAL-ARITYERROR"
        | EvalError.UnresolvedSource _ -> "DB-SESSION-EVAL-UNRESOLVEDSOURCE"
        | EvalError.OverflowError _ -> "DB-SESSION-EVAL-OVERFLOWERROR"
        | EvalError.UnboundParam _ -> "DB-SESSION-EVAL-UNBOUNDPARAM"
        | EvalError.UnpinnedClock _ -> "DB-SESSION-EVAL-UNPINNEDCLOCK"
        | EvalError.UnitMismatch _ -> "DB-SESSION-EVAL-UNITMISMATCH"
        | EvalError.FunctionError _ -> "DB-SESSION-EVAL-FUNCTIONERROR"
        | EvalError.RecursiveFunction _ -> "DB-SESSION-EVAL-RECURSIVEFUNCTION"
        | EvalError.ExpansionTooLarge _ -> "DB-SESSION-EVAL-EXPANSIONTOOLARGE"
        | EvalError.InvalidKnots _ -> "DB-SESSION-EVAL-INVALIDKNOTS"
        | EvalError.UnsupportedFit _ -> "DB-SESSION-EVAL-UNSUPPORTEDFIT"
        | EvalError.FitError _ -> "DB-SESSION-EVAL-FITERROR"
        | EvalError.KMeansError _ -> "DB-SESSION-EVAL-KMEANSERROR"
        | EvalError.BootstrapError _ -> "DB-SESSION-EVAL-BOOTSTRAPERROR"
        | EvalError.DownsampleError _ -> "DB-SESSION-EVAL-DOWNSAMPLEERROR"

    let private unrecordableOf (s: Session) (request: string) : string list =
        match Map.tryFind request s.state.Requests with
        | Some r -> SessionOps.unrecordable (header s).Recordable r
        | None -> []

    /// Open a session over `model`, speaking `dialect` at `dialectVersion`. `secret` is the value the
    /// host keeps and never publishes, under which a withheld result's digest is committed; it is
    /// enforced non-blank and at least 16 UTF-8 bytes (128 bits), failing closed with
    /// `SessionRejection.WeakSecretKey` otherwise.
    let start
        (actor: Actor)
        (model: ModelNode)
        (dialect: Dialect)
        (dialectVersion: string)
        (sessionId: string)
        (secret: string)
        (at: string)
        : Result<Session, SessionRejection> =
        match SessionHash.validateSecret secret with
        | Error actualBytes -> Error(SessionRejection.WeakSecretKey(actualBytes, SessionHash.minSecretBytes))
        | Ok() ->
            let recordable =
                Model.spec model
                |> Option.map _.Recordable
                |> Option.defaultValue []
                |> List.distinct
                |> List.sort

            let opened =
                SessionOp.Opened
                    { Session = sessionId
                      Model = model.Id
                      ModelHash = SessionHash.model model
                      Recordable = recordable
                      Dialect = dialect.Name
                      DialectVersion = dialectVersion
                      ProviderVersion = SessionHash.providerVersion
                      At = at }

            append
                { records = OpStream.empty
                  state = SessionOps.empty
                  actor = actor
                  model = model
                  dialect = dialect
                  secret = secret
                  truth = Map.empty
                  admitted = Map.empty
                  lowered = Map.empty
                  contexts = Map.empty
                  budgetLedger = None }
                [ opened ]

    /// Record a source's reported schema and its drift verdict against the model.
    let reportSchema (source: string) (reported: ReportedSchema) (at: string) (s: Session) =
        append s [ SessionOp.SchemaReported(source, reported, Drift.check s.model source reported, at) ]

    /// Each operand as the record holds it: verbatim, or with its literals withheld.
    let private operandRecords (withhold: bool) (operands: Operand list) : OperandRecord list =
        operands
        |> List.map (fun o ->
            let pipeline, redacted =
                if withhold then
                    Recording.redact o.Pipeline
                else
                    o.Pipeline, 0

            { Name = o.Name
              Table = o.Table
              Pipeline = pipeline
              Redacted = redacted })

    /// Attach an optional host-side `IQueryBudgetLedger` to `s` (DECISIONS.md D29). Used by
    /// `Session.requestWithLedger` to account for admitted ad hoc queries over `Aggregate`/`Keyed`
    /// columns.
    let withBudgetLedger (ledger: IQueryBudgetLedger) (s: Session) : Session = { s with budgetLedger = Some ledger }

    let private sourceIdForTable (table: string) (model: ModelNode) : string option =
        ModelNode.preorder model
        |> List.tryPick (fun n ->
            match n.Kind with
            | NodeKind.Source _ ->
                if
                    n.Children
                    |> List.exists (fun c ->
                        match c.Kind with
                        | NodeKind.Table t -> t.Name = table
                        | _ -> false)
                then
                    Some n.Id
                else
                    None
            | _ -> None)

    /// Compute the composite `QueryBudgetKey` `(subject, datasetModelHash, sourceFingerprint)` for
    /// `subject` reading `table` in session `s` (DECISIONS.md D29).
    let budgetKey (subject: Subject) (table: string) (s: Session) : QueryBudgetKey =
        let fp =
            sourceIdForTable table s.model
            |> Option.bind (fun srcId -> Map.tryFind srcId s.truth)
            |> Option.map SessionHash.fingerprintReading
            |> Option.defaultValue ""

        { Subject = subject.Principal
          DatasetModelHash = (header s).ModelHash
          SourceFingerprint = fp }

    let private readsRestricted (admitted: Admitted) : bool =
        admitted.Applied
        |> List.exists (function
            | PolicyRule.ColumnsGranted cols ->
                cols
                |> List.exists (fun (_, lvl) -> lvl = GrantLevel.Aggregate || lvl = GrantLevel.Keyed)
            | _ -> false)

    /// Receive a pipeline over `table` for `subject` under `mode` (`AdmitMode.RegisteredTemplate` or
    /// `AdmitMode.AdHoc`), its joins bringing in `operands` by name, and enforce any attached
    /// `IQueryBudgetLedger` for admitted `AdHoc` queries reading `Aggregate` or `Keyed` columns
    /// (DECISIONS.md D29). Registered templates and `RowLevel`-only queries do not debit the ledger.
    let requestWithLedger
        (mode: AdmitMode)
        (id: string)
        (subject: Subject)
        (table: string)
        (operands: Operand list)
        (pipeline: Transform list)
        (at: string)
        (s: Session)
        : Result<Session * Result<Admitted, RequestRefusal>, SessionRejection> =
        let recordable = (header s).Recordable

        let verdict =
            Policy.admitWithMode mode s.model subject operands (Ref table) pipeline

        let named =
            SessionOps.joined (operands |> List.map _.Name) pipeline
            |> List.choose (fun n -> Operand.tryFind n operands)

        let keep (reads: string list) =
            List.isEmpty (SessionOps.unrecordableReads recordable reads)

        match verdict with
        | Error refusal ->
            let w, wn = Recording.redact pipeline

            append
                s
                [ SessionOp.Received(id, table, w, wn, operandRecords true named, at)
                  SessionOp.Refused(id, subject.Principal, Policy.code refusal) ]
            |> Result.map (fun s' -> s', Error(RequestRefusal.Policy refusal))
        | Ok admitted ->
            let budgetCheck =
                match mode, s.budgetLedger with
                | AdmitMode.AdHoc, Some ledger when readsRestricted admitted ->
                    ledger.TryConsume(budgetKey subject table s, id, table)
                | _ -> Ok()

            match budgetCheck with
            | Error budgetRefusal ->
                let w, wn = Recording.redact pipeline

                append
                    s
                    [ SessionOp.Received(id, table, w, wn, operandRecords true named, at)
                      SessionOp.Refused(id, subject.Principal, budgetRefusal.Code) ]
                |> Result.map (fun s' -> s', Error(RequestRefusal.Budget budgetRefusal))
            | Ok() ->
                let reads = Recording.reads s.model admitted.Applied
                let withhold = not (keep reads)

                let written, writtenRedacted, rules, rewritten, redacted =
                    if withhold then
                        let w, wn = Recording.redact pipeline
                        let rw, rn = Recording.redact admitted.Pipeline
                        let rules, n = Recording.redactRules rn admitted.Applied
                        w, wn, rules, rw, n
                    else
                        pipeline, 0, admitted.Applied, admitted.Pipeline, 0

                append
                    s
                    [ SessionOp.Received(id, table, written, writtenRedacted, operandRecords withhold named, at)
                      SessionOp.Admitted(
                          id,
                          subject.Principal,
                          reads,
                          rules,
                          rewritten,
                          redacted,
                          operandRecords withhold admitted.Operands
                      ) ]
                |> Result.map (fun s' ->
                    let ctx =
                        { Mode = mode
                          Subject = subject
                          Table = table
                          Operands = operands
                          Pipeline = pipeline
                          Bindings = None
                          GuardReading = None }

                    { s' with
                        admitted = Map.add id admitted s'.admitted
                        contexts = Map.add id ctx s'.contexts },
                    Ok admitted)

    /// Receive a pipeline over `table` for `subject` under `mode`, its joins bringing in `operands`
    /// by name (DECISIONS.md D16, D17, D29). Does not invoke `IQueryBudgetLedger`; use
    /// `requestWithLedger` when budget accounting is armed.
    let requestWithMode
        (mode: AdmitMode)
        (id: string)
        (subject: Subject)
        (table: string)
        (operands: Operand list)
        (pipeline: Transform list)
        (at: string)
        (s: Session)
        : Result<Session * Result<Admitted, PolicyRefusal>, SessionRejection> =
        let sNoLedger = { s with budgetLedger = None }

        requestWithLedger mode id subject table operands pipeline at sNoLedger
        |> Result.map (fun (s', r) ->
            let r' =
                match r with
                | Ok a -> Ok a
                | Error(RequestRefusal.Policy p) -> Error p
                | Error(RequestRefusal.Budget _) -> invalidOp "unreachable: budget ledger disabled"

            { s' with
                budgetLedger = s.budgetLedger },
            r')

    /// Receive a pipeline over `table` for `subject`, its joins bringing in `operands` by name
    /// (DECISIONS.md D16, D17), and decide it under `AdmitMode.AdHoc`.
    let requestWith
        (id: string)
        (subject: Subject)
        (table: string)
        (operands: Operand list)
        (pipeline: Transform list)
        (at: string)
        (s: Session)
        : Result<Session * Result<Admitted, PolicyRefusal>, SessionRejection> =
        requestWithMode AdmitMode.AdHoc id subject table operands pipeline at s

    /// `requestWith` with no grouped operand: the request 0.2.0 recorded, op for op.
    let request
        (id: string)
        (subject: Subject)
        (table: string)
        (pipeline: Transform list)
        (at: string)
        (s: Session)
        : Result<Session * Result<Admitted, PolicyRefusal>, SessionRejection> =
        requestWith id subject table [] pipeline at s

    /// Lower an admitted request through the session's dialect and record the split; a pipeline that
    /// does not lower at all is recorded as failed, by the refusal's tag.
    let lower
        (id: string)
        (bindings: Bindings)
        (at: string)
        (s: Session)
        : Result<Session * Result<Lowered, Refusal>, SessionRejection> =
        match Map.tryFind id s.admitted with
        | None -> Error(notReady s id "lowered")
        | Some admitted ->
            match FoldSplit.lower admitted s.dialect bindings with
            | Error r ->
                append s [ SessionOp.Failed(id, "DB-LOWER-" + Refusal.tag r, at) ]
                |> Result.map (fun s' -> s', Error r)
            | Ok lowered ->
                let suffix, redacted =
                    if List.isEmpty (unrecordableOf s id) then
                        lowered.Suffix, 0
                    else
                        Recording.redact lowered.Suffix

                let boundary = lowered.Split.Boundary |> Option.map Refusal.tag

                append s [ SessionOp.Lowered(id, lowered.Split.Lowered, suffix, redacted, boundary) ]
                |> Result.map (fun s' ->
                    let contexts' =
                        match Map.tryFind id s'.contexts with
                        | Some ctx -> Map.add id { ctx with Bindings = Some bindings } s'.contexts
                        | None -> s'.contexts

                    { s' with
                        lowered = Map.add id lowered s'.lowered
                        contexts = contexts' },
                    Ok lowered)

    /// Record a fingerprint of `source` read before request `id`'s statement and guarding it (the
    /// carried task 2008.t3): the method the model declares (`Fingerprint.ofSource`), its kind
    /// (`Fingerprint.disclose`), the reading — from `Probe.forSource` and `Probe.readTables`, or the
    /// host's file metadata — and `Fingerprint.compare`'s verdict against the session's previous
    /// reading of the source. The verdict is computed over the TRUE readings the session holds; the
    /// record withholds a change value whose column is not recordable. `Error None` when the model
    /// declares no fingerprint for the source.
    let guard
        (id: string)
        (source: string)
        (reading: FingerprintReading)
        (at: string)
        (s: Session)
        : Result<Session, SessionRejection option> =
        match Fingerprint.ofSource source s.model with
        | None -> Error None
        | Some m ->
            let verdict =
                Map.tryFind source s.truth
                |> Option.map (fun before -> Fingerprint.compare m before reading)

            let recorded, withheld =
                Recording.fingerprint s.model (header s).Recordable m reading

            append s [ SessionOp.Fingerprinted(id, source, m, Fingerprint.kind m, recorded, withheld, verdict, at) ]
            |> Result.map (fun s' ->
                let contexts' =
                    match Map.tryFind id s'.contexts with
                    | Some ctx ->
                        Map.add
                            id
                            { ctx with
                                GuardReading = Some(source, reading) }
                            s'.contexts
                    | None -> s'.contexts

                { s' with
                    truth = Map.add source reading s'.truth
                    contexts = contexts' })
            |> Result.mapError Some

    /// Run a lowered request: the statement through `execute`, then the local suffix in the reference
    /// evaluator over its result. The record gains the statement by hash with its parameter types, the
    /// values or their withholding, the row count and digest, the rows or their withholding, and the
    /// outcome. `now` is the host's clock, read before the statement and after it returns and after
    /// the suffix; `resolve` answers any other source the suffix names.
    let run
        (id: string)
        (execute: Execute)
        (now: unit -> string)
        (resolve: string -> Result<Table, EvalError>)
        (bindings: Bindings)
        (s: Session)
        : Result<Session * Result<Table, RunFailure>, SessionRejection> =
        match Map.tryFind id s.lowered with
        | None -> Error(notReady s id "ran")
        | Some lowered ->
            let h = header s
            let statement = lowered.Statement
            let hash = SessionHash.statement (SessionHash.identityOf h statement)
            let values = statement.Parameters |> List.map (fun p -> p.Marker, p.Value)
            let unrecordable = unrecordableOf s id
            let recordable = List.isEmpty unrecordable
            let secret = if recordable then None else Some s.secret

            let record =
                { Hash = hash
                  Text = statement.Text
                  Parameters = statement.Parameters |> List.map (fun p -> p.Marker, p.Type)
                  Columns = Statement.schema statement
                  TimeoutSeconds = statement.TimeoutSeconds
                  CaptureKey =
                    if recordable && not (List.isEmpty values) then
                        Some(SessionHash.captureKey hash values)
                    else
                        None
                  RowCap = statement.RowCap
                  PendingSum = statement.PendingSum }

            let valueOps =
                match values, recordable with
                | [], _ -> []
                | _, true -> [ SessionOp.ValuesRecorded(id, values) ]
                | _, false -> [ SessionOp.Withheld(id, WithheldPart.Parameters, unrecordable) ]

            let fail (s': Session) (code: string) (failure: RunFailure) =
                append s' [ SessionOp.Failed(id, code, now ()) ]
                |> Result.map (fun s'' -> s'', Error failure)

            append s (SessionOp.Ran(id, record, now ()) :: valueOps)
            |> Result.bind (fun s1 ->
                match execute statement with
                | Error message -> fail s1 "DB-SESSION-EXECUTE-FAILED" (RunFailure.Execute message)
                | Ok rows ->
                    // The rows as returned, the sentinel row of a cut result included: the record
                    // holds what crossed the boundary, and `answer` reads the cut.
                    match Statement.toTable { statement with RowCap = None } rows with
                    | Error e -> fail s1 "DB-SESSION-RESULT-SHAPE" (RunFailure.Shape(ColumnCodec.errorString e))
                    | Ok table ->
                        match SessionHash.tableText table with
                        | Error e -> fail s1 "DB-SESSION-RESULT-UNENCODABLE" (RunFailure.Unencodable e)
                        | Ok text ->
                            let rowOps =
                                if recordable then
                                    [ SessionOp.RowsRecorded(id, rows) ]
                                else
                                    [ SessionOp.Withheld(id, WithheldPart.Rows, unrecordable) ]

                            append
                                s1
                                (SessionOp.Returned(id, List.length rows, SessionHash.result secret text, now ())
                                 :: rowOps)
                            |> Result.bind (fun s2 ->
                                match FoldSplit.answer lowered resolve bindings rows with
                                | Error(Unanswered.Unreadable e) ->
                                    fail s2 "DB-SESSION-RESULT-SHAPE" (RunFailure.Shape(ColumnCodec.errorString e))
                                | Error(Unanswered.RowCapReached r) ->
                                    fail s2 RowCapReached.code (RunFailure.RowCapReached r)
                                | Error(Unanswered.Evaluation e) -> fail s2 (evalErrorCode e) (RunFailure.Evaluate e)
                                | Ok { Table = final } ->
                                    match SessionHash.tableText final with
                                    | Error e -> fail s2 "DB-SESSION-RESULT-UNENCODABLE" (RunFailure.Unencodable e)
                                    | Ok finalText ->
                                        append
                                            s2
                                            [ SessionOp.Finished(
                                                  id,
                                                  Table.rowCount final,
                                                  SessionHash.result secret finalText,
                                                  now ()
                                              ) ]
                                        |> Result.map (fun s3 -> s3, Ok final)))

    /// The account of one request, from a folded record alone.
    let account (state: SessionState) (request: string) : Account option =
        Map.tryFind request state.Requests
        |> Option.map (fun r ->
            { Request = r.Id
              Table = r.Table
              Pipeline = r.Pipeline, r.Redacted
              Operands = r.Operands
              Verdict = r.Verdict
              Statement = r.Statement |> Option.map fst
              Schemas = r.Schemas
              Guards = r.Guards
              Returned = r.Returned |> Option.map (fun (n, d, _) -> n, d)
              Outcome = r.Outcome
              Received = r.ReceivedAt
              Ran = r.Statement |> Option.map snd })

    /// The captured results of a record, by capture key: each statement whose values and rows the
    /// record holds.
    let captures (state: SessionState) : Map<string, StatementRecord * Cell list list> =
        state.Order
        |> List.choose (fun id ->
            let r = state.Requests.[id]

            match r.Statement, r.Rows with
            | Some(st, _), Some(Recorded.Recorded rows) ->
                // a statement with no parameters is keyed by its hash alone
                let key = st.CaptureKey |> Option.defaultValue (st.Hash + "#")
                Some(key, (st, rows))
            | _ -> None)
        |> Map.ofList

    /// An executor that answers from a record's captures and never reaches a database: the same
    /// statement with the same values gets the captured rows, byte for byte; anything else is refused
    /// by name. A host swaps it in for its real executor to re-run a session.
    let replayExecutor (state: SessionState) : Execute =
        let captured = captures state

        let header =
            match state.Header with
            | Some h -> h
            | None -> invalidArg "state" "the record never opened"

        fun (statement: Statement) ->
            let hash = SessionHash.statement (SessionHash.identityOf header statement)

            let key =
                match statement.Parameters with
                | [] -> hash + "#"
                | ps -> SessionHash.captureKey hash (ps |> List.map (fun p -> p.Marker, p.Value))

            match Map.tryFind key captured with
            | Some(_, rows) -> Ok rows
            | None -> Error("DB-SESSION-CAPTURE-MISS: the record holds no capture for " + key)

    /// The recorded rows read back and the recorded suffix run over them, as `FoldSplit.answer` reads a
    /// live result: a result longer than the statement's `RowCap` is read as cut (DECISIONS.md D36). A
    /// captured cell its column's type cannot hold is refused as the table's validation would refuse
    /// it, never thrown. The schema is the recorded fields, units included, so the suffix meets the
    /// evaluator's unit check as it did live. A suffix that names another source is refused.
    let private replayed (st: StatementRecord) (split: Split) (rows: Cell list list) : Result<Answer, Unanswered> =
        let read (rows: Cell list list) =
            st.Columns
            |> List.mapi (fun j f -> Column.ofCells f.Name f.Type (rows |> List.map (List.item j)))
            |> List.fold (fun acc c -> acc |> Result.bind (fun cs -> c |> Result.map (fun c -> c :: cs))) (Ok [])
            |> Result.map (fun columns ->
                { Schema = st.Columns
                  Columns = List.rev columns })
            |> Result.bind (fun table -> Table.validate table |> Result.map (fun () -> table))

        let refuse name = Error(EvalError.UnresolvedSource name)

        FoldSplit.answerWith
            st.RowCap
            st.PendingSum
            split.Lowered
            split.Suffix
            read
            (DataFrame.evalPipelineWithInEnv refuse Map.empty)
            rows

    /// Replay one request from the record alone: rebuild its statement's result from the captured rows,
    /// run the recorded local suffix again in the reference evaluator, and compare the digest it
    /// reaches with the recorded one. No executor is taken, so no database can be reached; a suffix
    /// that names another source is refused rather than resolved. A suffix that joins a grouped
    /// operand is not captured (DECISIONS.md D17): the record holds the operand's pipeline but not the
    /// rows of the table it reads, so the verdict names the operand rather than reaching anything.
    /// Captured rows longer than the statement's recorded cap were cut, and are read as `FoldSplit.answer`
    /// read them live: a trim reaches its digest again, and a refusal recorded as `DB-ROW-CAP-REACHED` is
    /// `Refused` when the replay refuses again (DECISIONS.md D36).
    let replay (state: SessionState) (request: string) : ReplayVerdict =
        match Map.tryFind request state.Requests with
        | None -> ReplayVerdict.NotCaptured "no such request"
        | Some r ->
            let suffixOperand =
                r.Split
                |> Option.bind (fun split ->
                    SessionOps.joined (r.Operands |> List.map _.Name) split.Suffix |> List.tryHead)

            match r.Statement, r.Rows, r.Split, r.Outcome with
            | _, _, _, Some(Outcome.Finished _) when Option.isSome suffixOperand ->
                ReplayVerdict.NotCaptured(
                    sprintf
                        "the local suffix joins the grouped operand '%s', whose rows the record does not capture"
                        suffixOperand.Value
                )
            | Some(st, _),
              Some(Recorded.Recorded rows),
              Some split,
              Some(Outcome.Finished(_, ResultDigest.Plain recorded, _)) ->
                match replayed st split rows with
                | Error(Unanswered.Unreadable e) -> ReplayVerdict.Unevaluable(ColumnCodec.errorString e)
                | Error(Unanswered.Evaluation e) -> ReplayVerdict.Unevaluable(evalErrorCode e)
                | Error(Unanswered.RowCapReached _) -> ReplayVerdict.Diverged(recorded, RowCapReached.code)
                | Ok answer ->
                    match SessionHash.tableText answer.Table with
                    | Error e -> ReplayVerdict.Unevaluable e
                    | Ok text ->
                        let replayed = SessionHash.digest text

                        if replayed = recorded then
                            ReplayVerdict.Reached recorded
                        else
                            ReplayVerdict.Diverged(recorded, replayed)
            | Some(st, _), Some(Recorded.Recorded rows), Some split, Some(Outcome.Failed(code, _)) when
                code = RowCapReached.code
                ->
                match replayed st split rows with
                | Error(Unanswered.RowCapReached _) -> ReplayVerdict.Refused code
                | Error(Unanswered.Unreadable e) -> ReplayVerdict.Unevaluable(ColumnCodec.errorString e)
                | Error(Unanswered.Evaluation e) -> ReplayVerdict.Unevaluable(evalErrorCode e)
                | Ok answer ->
                    match SessionHash.tableText answer.Table with
                    | Error e -> ReplayVerdict.Unevaluable e
                    | Ok text -> ReplayVerdict.Diverged(code, SessionHash.digest text)
            | _, Some(Recorded.Withheld cs), _, _ ->
                ReplayVerdict.NotCaptured("the rows were withheld: " + String.concat ", " cs)
            | _, _, _, Some(Outcome.Failed(code, _)) -> ReplayVerdict.NotCaptured("the request failed: " + code)
            | _ -> ReplayVerdict.NotCaptured "the request did not finish"
