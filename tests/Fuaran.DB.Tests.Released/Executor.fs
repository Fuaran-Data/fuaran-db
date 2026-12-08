/// An executor compiled against the released Fuaran.DB.Provider 0.6.0 (DECISIONS.md D25): it is handed a
/// dialect value and an admitted pipeline, and calls the provider's entry points by their 0.6.0 signatures.
module Fuaran.DB.Tests.Released.Executor

open Fuaran.DB
open Fuaran.DB.Provider

/// The text of the statement `admitted` lowers to through `dialect`, or the refusal.
let statementText (admitted: Admitted) (dialect: Dialect) : Result<string, string> =
    match FoldSplit.lower admitted dialect Bindings.none with
    | Ok lowered -> Ok lowered.Statement.Text
    | Error r -> Error(Refusal.describe r)

/// The text of each table probe of `sourceId` in `model` through `dialect`, or why there are none.
let probeTexts (dialect: Dialect) (sourceId: string) (model: ModelNode) : Result<string list, string> =
    match Probe.forSource dialect sourceId model with
    | Ok(Probe.Tables probes) -> Ok(probes |> List.map _.Text)
    | Ok other -> Error(sprintf "%A" other)
    | Error r -> Error(Probe.code r)
