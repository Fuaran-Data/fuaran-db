namespace Fuaran.DB

open Fuaran.Core
open Fuaran.Compute

/// Policy admission: column authorisation, row policies, the group floor, cost limits and
/// Two-Tier SafeAggregate enforcement.
[<RequireQualifiedAccess>]
module Policy =
    let code = PolicyVocab.code
    let codes = PolicyVocab.codes
    let ruleTag = PolicyVocab.ruleTag
    let ruleTags = PolicyVocab.ruleTags
    let levelTag = PolicyVocab.levelTag
    let levelTags = PolicyVocab.levelTags
    let tryLevel = PolicyVocab.tryLevel
    let attributeRead = PolicyVocab.attributeRead
    let remedy = PolicyVocab.remedy
    let remedyPayload = PolicyVocab.remedyPayload
    let describe = PolicyVocab.describe
    let level = PolicyGrants.level
    let columns = PolicyAdmit.columns
    let internal columnsWithheld = PolicyAdmit.columnsWithheld
    let admitWithMode = PolicyAdmit.admitWithMode
    let admitMode = PolicyAdmit.admitMode
    let admitWith = PolicyAdmit.admitWith
    let admit = PolicyAdmit.admit

/// Why a Tier 1 `PipelineQuery` template was refused at registration time (DECISIONS.md D29).
[<RequireQualifiedAccess>]
type TemplateRegistrationError =
    /// `PipelineQuery.check` or `PipelineQueryRegistry.register` refused the query declaration,
    /// result schema, or parameter declarations.
    | PipelineQuery of PipelineQueryError
    /// A source declared in `PipelineQuery.Sources` is unknown to the `DatasetModel` or its
    /// schema disagrees with the model's declared table schema.
    | SourceSchemaMismatch of table: string * reason: string
    /// `PipelineCheck.checkWith` refused the template's pipeline against the `DatasetModel`.
    | ModelCheck of PipelineRefusal
    /// An expression of the template's pipeline, or of a grouped operand it joins, is past `ExprBounds`
    /// (DECISIONS.md D43). `step` counts from 1; an operand's expression is placed at the step that joins it.
    | ExpressionTooLarge of step: int * bound: ExprBound

/// Why dispatching a Tier 1 registered template failed at runtime (DECISIONS.md D29).
[<RequireQualifiedAccess>]
type TemplateDispatchError =
    /// `PipelineQueryRegistry.dispatch` refused the template id or runtime parameter bindings.
    | Query of QueryError
    /// Policy admission (`AdmitMode.RegisteredTemplate`) refused the bound template for this subject.
    | Policy of PolicyRefusal

/// A registry of Tier 1 `PipelineQuery` templates bound to a `DatasetModel` (DECISIONS.md D29).
/// Every template in a `TemplateRegistry` passed `PipelineQuery.check`, source-schema agreement
/// with the model, and `PipelineCheck.checkWith` at registration time. Runtime callers identify a
/// template by id and supply only typed parameter `Cell` values — never an arbitrary pipeline.
type TemplateRegistry =
    private
        { model: ModelNode
          registry: PipelineQueryRegistry
          operands: Map<string, Operand list> }

/// Tier 1 registered template registration and parameter-substituted dispatch (`Fuaran.Compute.PipelineQuery`).
[<RequireQualifiedAccess>]
module TemplateRegistry =

    /// An empty Tier 1 template registry bound to `model`.
    let empty (model: ModelNode) : TemplateRegistry =
        { model = model
          registry = PipelineQueryRegistry.empty
          operands = Map.empty }

    /// The `DatasetModel` this registry is bound to.
    let model (r: TemplateRegistry) : ModelNode = r.model

    /// The underlying `PipelineQueryRegistry` of validated templates.
    let underlying (r: TemplateRegistry) : PipelineQueryRegistry = r.registry

    /// Find a registered template by id.
    let tryFind (id: string) (r: TemplateRegistry) : PipelineQuery option =
        PipelineQueryRegistry.tryFind id r.registry

    /// Enumerate every registered template in id order.
    let enumerate (r: TemplateRegistry) : PipelineQuery list =
        PipelineQueryRegistry.enumerate r.registry

    /// Register a `PipelineQuery` template with optional grouped `operands`. Holds every expression of the
    /// pipeline, and of each operand it joins, to `ExprBounds` (DECISIONS.md D43), then validates `pq` via
    /// `PipelineQuery.check`, verifies every non-operand source schema in `pq.Sources` agrees with
    /// `r.model`, validates the pipeline against `r.model` via `PipelineCheck.checkWith`, and adds
    /// `pq` to the underlying `PipelineQueryRegistry`.
    let registerWith
        (operands: Operand list)
        (pq: PipelineQuery)
        (r: TemplateRegistry)
        : Result<TemplateRegistry, TemplateRegistrationError> =
        let modelSchemas = Model.schemas r.model
        let operandNames = operands |> List.map _.Name |> Set.ofList

        let checkSources =
            pq.Sources
            |> Map.toList
            |> List.fold
                (fun acc (name, declared) ->
                    acc
                    |> Result.bind (fun () ->
                        if Set.contains name operandNames then
                            Ok()
                        else
                            match Map.tryFind name modelSchemas with
                            | None ->
                                Error(
                                    TemplateRegistrationError.SourceSchemaMismatch(
                                        name,
                                        "table is not declared in the DatasetModel"
                                    )
                                )
                            | Some expected when expected <> declared ->
                                Error(
                                    TemplateRegistrationError.SourceSchemaMismatch(
                                        name,
                                        "declared PipelineQuery source schema disagrees with the DatasetModel table schema"
                                    )
                                )
                            | Some _ -> Ok()))
                (Ok())

        // The bounds first (DECISIONS.md D43): `PipelineQuery.check` and `PipelineCheck.checkWith` both recurse
        // through every expression, and the first of them is Compute's.
        PipelineCheck.withinBounds operands pq.Pipeline
        |> Result.mapError TemplateRegistrationError.ExpressionTooLarge
        |> Result.bind (fun () ->
            PipelineQuery.check pq
            |> Result.mapError TemplateRegistrationError.PipelineQuery)
        |> Result.bind (fun () -> checkSources)
        |> Result.bind (fun () ->
            PipelineCheck.checkWith r.model operands pq.Query.Source pq.Pipeline
            |> Result.mapError TemplateRegistrationError.ModelCheck)
        |> Result.bind (fun _ ->
            PipelineQueryRegistry.register pq r.registry
            |> Result.mapError TemplateRegistrationError.PipelineQuery
            |> Result.map (fun reg ->
                { r with
                    registry = reg
                    operands = Map.add pq.Query.Id operands r.operands }))

    /// Register a `PipelineQuery` template with no grouped operands.
    let register (pq: PipelineQuery) (r: TemplateRegistry) : Result<TemplateRegistry, TemplateRegistrationError> =
        registerWith [] pq r

    /// Validate runtime parameter `Cell` bindings through `PipelineQueryRegistry.dispatch`
    /// (substituting them via `PipelineQuery.substitute`) and admit the bound pipeline under
    /// `AdmitMode.RegisteredTemplate` for `subject`.
    let admit
        (r: TemplateRegistry)
        (id: string)
        (subject: Subject)
        (args: (string * Cell) list)
        : Result<Admitted, TemplateDispatchError> =
        let mutable verdict: Result<Admitted, PolicyRefusal> option = None
        let ops = Map.tryFind id r.operands |> Option.defaultValue []

        match
            PipelineQueryRegistry.dispatch r.registry id args (fun boundPq ->
                verdict <-
                    Some(
                        Policy.admitWithMode
                            AdmitMode.RegisteredTemplate
                            r.model
                            subject
                            ops
                            boundPq.Query.Source
                            boundPq.Pipeline
                    )

                Deferred.Pending)
        with
        | Error qe -> Error(TemplateDispatchError.Query qe)
        | Ok _ ->
            match verdict with
            | Some(Ok admitted) -> Ok admitted
            | Some(Error refusal) -> Error(TemplateDispatchError.Policy refusal)
            | None ->
                Error(
                    TemplateDispatchError.Query(QueryError.ExecutionFailed(id, [ "template dispatch did not resolve" ]))
                )

    /// Admit a Tier 1 registered template with runtime `args` via `PipelineQueryRegistry.dispatch`
    /// and execute the admitted pipeline through `execute`.
    let dispatch
        (r: TemplateRegistry)
        (id: string)
        (subject: Subject)
        (args: (string * Cell) list)
        (execute: Admitted -> Deferred<QueryResult>)
        : Result<Deferred<QueryResult>, TemplateDispatchError> =
        admit r id subject args |> Result.map execute
