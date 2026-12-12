namespace Fuaran.DB

open Fuaran.Core

/// Structured, machine-actionable repair hint for an automated caller or agent repair loop
/// when a pipeline, policy, or lowering refusal is returned.
[<RequireQualifiedAccess>]
type RemedyAction =
    /// Request a grant over a classification (and optional grant level) or stop reading the column.
    | RequestGrant of classification: string option * level: string option
    /// Rewrite the pipeline according to the structured constraint hint.
    | RewritePipeline of hint: string
    /// Add or tighten a final `Limit` step to at most `maxRows`.
    | AddLimit of maxRows: int
    /// Bind a runtime parameter before checking or lowering the pipeline.
    | BindParameter of param: string
    /// Supply a required subject attribute for a row policy.
    | SupplyAttribute of attribute: string
    /// Declare a missing limit field on the model or table.
    | DeclareModelLimit of field: string
    /// Choose from the model's or step's declared valid options (tables, columns, relations).
    | ChooseFrom of kind: string * allowed: string list
    /// Rename a duplicate output column name.
    | RenameColumn of duplicate: string
    /// Pin a clock grain in the execution bindings.
    | PinClock of grain: string
    /// Keep the refused construct on the in-memory reference side of the fold boundary.
    | EvaluateInMemory of construct: string

/// Machine-actionable remedy payload attached to a refusal.
type RefusalRemedy =
    {
        /// Stable refusal code identifying the violated rule.
        Code: string
        /// Structured repair action an automated loop can branch on without parsing prose.
        Action: RemedyAction
        /// Human-readable summary matching the prose remedy.
        Summary: string
    }

/// Helpers for serialising and inspecting structured refusal remedies.
[<RequireQualifiedAccess>]
module RefusalRemedy =

    /// Encode a `RefusalRemedy` as canonical JSON for agent repair loops.
    let toJson (r: RefusalRemedy) : JVal =
        let actionFields =
            match r.Action with
            | RemedyAction.RequestGrant(cls, lvl) ->
                [ "kind", JStr "requestGrant"
                  yield! cls |> Option.map (fun c -> "classification", JStr c) |> Option.toList
                  yield! lvl |> Option.map (fun l -> "level", JStr l) |> Option.toList ]
            | RemedyAction.RewritePipeline hint -> [ "kind", JStr "rewritePipeline"; "hint", JStr hint ]
            | RemedyAction.AddLimit maxRows -> [ "kind", JStr "addLimit"; "maxRows", JInt maxRows ]
            | RemedyAction.BindParameter p -> [ "kind", JStr "bindParameter"; "param", JStr p ]
            | RemedyAction.SupplyAttribute a -> [ "kind", JStr "supplyAttribute"; "attribute", JStr a ]
            | RemedyAction.DeclareModelLimit field -> [ "kind", JStr "declareModelLimit"; "field", JStr field ]
            | RemedyAction.ChooseFrom(kind, allowed) ->
                [ "kind", JStr "chooseFrom"
                  "target", JStr kind
                  "allowed", JArr(allowed |> List.map JStr) ]
            | RemedyAction.RenameColumn dup -> [ "kind", JStr "renameColumn"; "duplicate", JStr dup ]
            | RemedyAction.PinClock grain -> [ "kind", JStr "pinClock"; "grain", JStr grain ]
            | RemedyAction.EvaluateInMemory construct ->
                [ "kind", JStr "evaluateInMemory"; "construct", JStr construct ]

        JObj [ "code", JStr r.Code; "action", JObj actionFields; "summary", JStr r.Summary ]
