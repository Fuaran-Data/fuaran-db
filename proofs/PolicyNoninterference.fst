(*
   Copyright 2026 Andrew J. Willshire

   Licensed under the Apache License, Version 2.0 (the "License");
   you may not use this file except in compliance with the License.
   You may obtain a copy of the License at

       http://www.apache.org/licenses/LICENSE-2.0

   Unless required by applicable law or agreed to in writing, software
   distributed under the License is distributed on an "AS IS" BASIS,
   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
   See the License for the specific language governing permissions and
   limitations under the License.
*)

/// Concrete F* model of the Fuaran.DB Policy Kernel (`src/Fuaran.DB/Policy.fs`,
/// `src/Fuaran.DB/ModelProjection.fs`, and `DataFrame.joinRightNames`).
///
/// Proved theorem families (zero `admit()`, zero `assume`):
///   * GrantLevel diamond lattice & Policy.level precedence (`resolve_level_precedence`,
///     `grant_covers_partial_order`, `grant_covers_diamond_incomparable`,
///     `use_monotone_in_covers`, `keyed_vs_aggregate_separation`).
///   * T1 (Noninterference & disclosure boundary):
///       - T1a: `single_record_noninterference_below_floor`,
///              `single_record_insertion_below_floor`,
///              `differencing_closure_closes_two_agg_attack`.
///       - T1b: `keyed_rollup_bijection_invariant`,
///              `filter_presence_bijection_commutes`,
///              `equi_join_bijection_commutes`,
///              `count_distinct_bijection_invariant`.
///   * T2 (Monotone limit composition):
///       - `tightest_upper_is_min`, `tightest_lower_is_max`,
///         `combine_limits_monotone`, `cost_admitted_monotone`,
///         `combine_limits_order_invariant`.
///   * T3 (Schema-lineage totality, SafeAggregate normal form, and join renaming):
///       - `join_right_names_properties`, `lin_of_fails_closed`,
///         `safe_aggregate_stage_monotone`, `join_renaming_preserves_lineage`,
///         `advance_preserves_lineage_totality`, `pipeline_lineage_total`.
module PolicyNoninterference

#set-options "--fuel 0 --ifuel 0"

(* ───────────────────────────────────────────────────────────────────
   Closed option and small list helpers
   ─────────────────────────────────────────────────────────────────── *)

type opt (a: Type0) =
  | ONone : opt a
  | OSome : item: a -> opt a

#push-options "--fuel 1 --ifuel 1"

let opt_default (#a: Type0) (d: a) (o: opt a) : a =
  match o with
  | ONone -> d
  | OSome x -> x

let rec mem_eq (#a: eqtype) (x: a) (xs: list a) : Tot bool (decreases xs) =
  match xs with
  | [] -> false
  | y :: rest -> x = y || mem_eq x rest

let rec append_list (#a: Type0) (xs ys: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> ys
  | x :: rest -> x :: append_list rest ys

let rec map_list (#a #b: Type0) (f: a -> b) (xs: list a) : Tot (list b) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> f x :: map_list f rest

let rec filter_list (#a: Type0) (p: a -> bool) (xs: list a) : Tot (list a) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest -> if p x then x :: filter_list p rest else filter_list p rest

let rec length_list (#a: Type0) (xs: list a) : Tot nat (decreases xs) =
  match xs with
  | [] -> 0
  | _ :: rest -> 1 + length_list rest

let rec forall_list (#a: Type0) (p: a -> bool) (xs: list a) : Tot bool (decreases xs) =
  match xs with
  | [] -> true
  | x :: rest -> p x && forall_list p rest

let rec exists_list (#a: Type0) (p: a -> bool) (xs: list a) : Tot bool (decreases xs) =
  match xs with
  | [] -> false
  | x :: rest -> p x || exists_list p rest

let rec no_repeats (#a: eqtype) (xs: list a) : Tot bool (decreases xs) =
  match xs with
  | [] -> true
  | x :: rest -> not (mem_eq x rest) && no_repeats rest

let rec zip_lists (#a #b: Type0) (xs: list a) (ys: list b)
  : Tot (list (a & b)) (decreases xs) =
  match xs, ys with
  | x :: xr, y :: yr -> (x, y) :: zip_lists xr yr
  | _, _ -> []

let rec mem_append (#a: eqtype) (z: a) (xs ys: list a)
  : Lemma (ensures mem_eq z (append_list xs ys) <==> (mem_eq z xs \/ mem_eq z ys))
          (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> mem_append z rest ys

let rec length_append (#a: Type0) (xs ys: list a)
  : Lemma (ensures length_list (append_list xs ys) == length_list xs + length_list ys)
          (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> length_append rest ys

let rec length_map (#a #b: Type0) (f: a -> b) (xs: list a)
  : Lemma (ensures length_list (map_list f xs) == length_list xs)
          (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> length_map f rest

let rec mem_map (#a #b: eqtype) (f: a -> b) (x: a) (xs: list a)
  : Lemma (requires mem_eq x xs)
          (ensures mem_eq (f x) (map_list f xs))
          (decreases xs) =
  match xs with
  | [] -> ()
  | y :: rest -> if x = y then () else mem_map f x rest

let rec mem_map_elim (#a #b: eqtype) (f: a -> b) (y: b) (xs: list a)
  : Lemma (requires mem_eq y (map_list f xs))
          (ensures exists (x: a). mem_eq x xs /\ f x = y)
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> if f x = y then () else mem_map_elim f y rest

let rec no_repeats_append (#a: eqtype) (xs ys: list a)
  : Lemma (requires no_repeats xs /\ no_repeats ys /\
                    (forall (z: a). mem_eq z xs ==> not (mem_eq z ys)))
          (ensures no_repeats (append_list xs ys))
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
      mem_append x rest ys;
      no_repeats_append rest ys

let rec assoc_find (#k: eqtype) (#v: Type0) (key: k) (xs: list (k & v))
  : Tot (opt v) (decreases xs) =
  match xs with
  | [] -> ONone
  | (k', v') :: rest -> if key = k' then OSome v' else assoc_find key rest

let rec assoc_upsert_replace (#k: eqtype) (#v: Type0) (key: k) (vl: v) (xs: list (k & v))
  : Tot (list (k & v)) (decreases xs) =
  match xs with
  | [] -> []
  | (k', v') :: rest ->
      if key = k' then (key, vl) :: assoc_upsert_replace key vl rest
      else (k', v') :: assoc_upsert_replace key vl rest

let rec assoc_upsert (#k: eqtype) (#v: Type0) (key: k) (vl: v) (xs: list (k & v))
  : Tot (list (k & v)) (decreases xs) =
  match xs with
  | [] -> [(key, vl)]
  | (k', v') :: rest ->
      if key = k' then (key, vl) :: assoc_upsert_replace key vl rest
      else (k', v') :: assoc_upsert key vl rest

let rec assoc_find_upsert_same (#k: eqtype) (#v: Type0) (key: k) (vl: v) (xs: list (k & v))
  : Lemma (ensures assoc_find key (assoc_upsert key vl xs) == OSome vl)
          (decreases xs) =
  match xs with
  | [] -> ()
  | (k', _) :: rest -> if key = k' then () else assoc_find_upsert_same key vl rest

let rec assoc_find_upsert_replace_other (#k: eqtype) (#v: Type0) (key other: k) (vl: v) (xs: list (k & v))
  : Lemma (requires key <> other)
          (ensures assoc_find other (assoc_upsert_replace key vl xs) == assoc_find other xs)
          (decreases xs) =
  match xs with
  | [] -> ()
  | (k', _) :: rest ->
      if other = k' then () else assoc_find_upsert_replace_other key other vl rest

let rec assoc_find_upsert_other (#k: eqtype) (#v: Type0) (key other: k) (vl: v) (xs: list (k & v))
  : Lemma (requires key <> other)
          (ensures assoc_find other (assoc_upsert key vl xs) == assoc_find other xs)
          (decreases xs) =
  match xs with
  | [] -> ()
  | (k', _) :: rest ->
      if key = k' then assoc_find_upsert_replace_other key other vl rest
      else if other = k' then ()
      else assoc_find_upsert_other key other vl rest

let rec assoc_find_append_left (#k: eqtype) (#v: Type0) (key: k) (xs ys: list (k & v))
  : Lemma (requires OSome? (assoc_find key xs))
          (ensures assoc_find key (append_list xs ys) == assoc_find key xs)
          (decreases xs) =
  match xs with
  | [] -> ()
  | (k', _) :: rest -> if key = k' then () else assoc_find_append_left key rest ys

let rec assoc_find_append_right (#k: eqtype) (#v: Type0) (key: k) (xs ys: list (k & v))
  : Lemma (requires ONone? (assoc_find key xs))
          (ensures assoc_find key (append_list xs ys) == assoc_find key ys)
          (decreases xs) =
  match xs with
  | [] -> ()
  | (_, _) :: rest -> assoc_find_append_right key rest ys

let rec assoc_find_some_iff_mem_keys (#k: eqtype) (#v: Type0) (key: k) (xs: list (k & v))
  : Lemma (ensures OSome? (assoc_find key xs) <==> mem_eq key (map_list fst xs))
          (decreases xs) =
  match xs with
  | [] -> ()
  | (k', _) :: rest -> if key = k' then () else assoc_find_some_iff_mem_keys key rest

#pop-options

(* ───────────────────────────────────────────────────────────────────
   Section 1 — GrantLevel diamond lattice, Policy.level precedence,
               and exact checkUse admission semantics (Policy.fs)
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 1 --ifuel 2"

/// `Fuaran.DB.GrantLevel` (`Policy.fs` L29-39).
type grant_level =
  | Aggregate
  | Keyed
  | RowLevel

/// `Fuaran.DB.Grant` (`Policy.fs` L42-48).
type grant = {
  g_class: string;
  g_level: grant_level;
}

/// `Policy.Use` (`Policy.fs` L883-888).
type policy_use =
  | UCarry
  | UAggInput
  | UKey
  | UReturned
  | UExpose

/// `Fuaran.DB.AdmitMode` (`Policy.fs` L98-107).
type admit_mode =
  | RegisteredTemplate
  | AdHoc

/// Precedence order used by `Policy.level`: `RowLevel > Keyed > Aggregate > None`.
let level_rank (l: opt grant_level) : nat =
  match l with
  | ONone -> 0
  | OSome Aggregate -> 1
  | OSome Keyed -> 2
  | OSome RowLevel -> 3

let rec has_grant_level (grants: list grant) (cls: string) (lvl: grant_level)
  : Tot bool (decreases grants) =
  match grants with
  | [] -> false
  | g :: rest -> (g.g_class = cls && g.g_level = lvl) || has_grant_level rest cls lvl

/// Exact model of `Policy.level` (`Policy.fs` L1096-1103):
/// RowLevel governs Keyed and Aggregate; Keyed governs Aggregate (D18.6).
let resolve_level (grants: list grant) (cls: string) : opt grant_level =
  if has_grant_level grants cls RowLevel then OSome RowLevel
  else if has_grant_level grants cls Keyed then OSome Keyed
  else if has_grant_level grants cls Aggregate then OSome Aggregate
  else ONone

/// Exact model of `ModelProjection.covers` (`ModelProjection.fs` L95-100):
/// The admission partial order is a diamond lattice, NOT a linear chain.
/// `None` is bottom; `RowLevel` is top; `Aggregate` and `Keyed` are incomparable.
let grant_covers (wide narrow: opt grant_level) : bool =
  match narrow, wide with
  | ONone, _ -> true
  | _, OSome RowLevel -> true
  | OSome n, OSome w -> n = w
  | OSome _, ONone -> false

/// Exact model of `Policy.checkUse` (`Policy.fs` L1106-1138) for a single column `c`
/// whose lineage at the site carries `(is_raw, is_agg, is_picked, is_tested)`.
let use_admitted_col
  (lvl: opt grant_level)
  (is_raw is_agg is_picked is_tested: bool)
  (how: policy_use)
  : bool =
  match lvl with
  | ONone -> false
  | OSome Aggregate ->
      if is_raw || is_tested then
        (match how with
         | UCarry | UAggInput -> true
         | UKey | UReturned | UExpose -> false)
      else true
  | OSome Keyed ->
      if is_raw || is_picked then
        (match how with
         | UKey | UCarry | UAggInput -> true
         | UReturned | UExpose -> false)
      else true
  | OSome RowLevel -> true

/// Exact model of `Policy.aggregateOnly` (`Policy.fs` L1143-1151): whether a column
/// needs a group-floor `Count` under `lvl`.
let needs_floor_col (lvl: opt grant_level) (is_raw is_picked is_tested: bool) : bool =
  match lvl with
  | OSome Aggregate -> is_raw || is_tested
  | OSome Keyed -> is_raw || is_picked
  | OSome RowLevel -> false
  | ONone -> false

/// `resolve_level_sound_complete`. Each return case of `Policy.level` holds iff
/// the subject carries that highest-precedence grant for `cls`.
let resolve_level_sound_complete (grants: list grant) (cls: string)
  : Lemma (ensures (resolve_level grants cls == OSome RowLevel <==>
                      has_grant_level grants cls RowLevel) /\
                   (resolve_level grants cls == OSome Keyed <==>
                      (not (has_grant_level grants cls RowLevel) /\
                       has_grant_level grants cls Keyed)) /\
                   (resolve_level grants cls == OSome Aggregate <==>
                      (not (has_grant_level grants cls RowLevel) /\
                       not (has_grant_level grants cls Keyed) /\
                       has_grant_level grants cls Aggregate)) /\
                   (resolve_level grants cls == ONone <==>
                      (not (has_grant_level grants cls RowLevel) /\
                       not (has_grant_level grants cls Keyed) /\
                       not (has_grant_level grants cls Aggregate)))) =
  ()

let rec resolve_level_precedence_member (grants: list grant) (cls: string) (g: grant)
  : Lemma (requires mem_eq g grants /\ g.g_class = cls)
          (ensures level_rank (resolve_level grants cls) >= level_rank (OSome g.g_level))
          (decreases grants) =
  match grants with
  | [] -> ()
  | hd :: rest -> if hd = g then () else resolve_level_precedence_member rest cls g

/// `resolve_level_precedence`. Precedence respects `RowLevel > Keyed > Aggregate > None`,
/// `Keyed` governs `Aggregate`, and adjacent grant reordering preserves the resolved level.
#push-options "--fuel 3 --ifuel 2"
let resolve_level_precedence (g1 g2: grant) (rest: list grant) (cls: string)
  : Lemma (ensures resolve_level (g1 :: g2 :: rest) cls == resolve_level (g2 :: g1 :: rest) cls /\
                   resolve_level [{ g_class = cls; g_level = Aggregate };
                                  { g_class = cls; g_level = Keyed }] cls == OSome Keyed /\
                   resolve_level [{ g_class = cls; g_level = Keyed };
                                  { g_class = cls; g_level = RowLevel }] cls == OSome RowLevel) =
  ()
#pop-options

/// `grant_covers_partial_order`. `grant_covers` is a true partial order with bottom `ONone`
/// and top `OSome RowLevel`.
let grant_covers_partial_order (a b c: opt grant_level)
  : Lemma (ensures grant_covers a a = true /\
                   grant_covers a ONone = true /\
                   grant_covers (OSome RowLevel) a = true /\
                   ((grant_covers a b && grant_covers b a) ==> a == b) /\
                   ((grant_covers a b && grant_covers b c) ==> grant_covers a c)) =
  ()

/// `grant_covers_diamond_incomparable`. `Aggregate` and `Keyed` are incomparable in the
/// admission partial order, refuting any total-chain assumption.
let grant_covers_diamond_incomparable ()
  : Lemma (ensures grant_covers (OSome Keyed) (OSome Aggregate) = false /\
                   grant_covers (OSome Aggregate) (OSome Keyed) = false) =
  ()

/// `use_monotone_in_covers`. Whenever `wide` covers `narrow` in the diamond lattice,
/// every column use admitted at `narrow` is also admitted at `wide`.
let use_monotone_in_covers
  (wide narrow: opt grant_level)
  (r a p t: bool)
  (how: policy_use)
  : Lemma (requires grant_covers wide narrow /\ use_admitted_col narrow r a p t how)
          (ensures use_admitted_col wide r a p t how) =
  ()

/// `keyed_vs_aggregate_separation`. Concrete witnesses separating `Keyed` and `Aggregate`
/// in both directions: `Keyed` admits `UKey` and D20 `Tested` where `Aggregate` refuses;
/// `Aggregate` admits returning `Picked` (`Min`/`Max`/`Median`) where `Keyed` refuses.
let keyed_vs_aggregate_separation ()
  : Lemma (ensures use_admitted_col (OSome Keyed) true false false false UKey = true /\
                   use_admitted_col (OSome Aggregate) true false false false UKey = false /\
                   use_admitted_col (OSome Keyed) false false false true UExpose = true /\
                   use_admitted_col (OSome Aggregate) false false false true UExpose = false /\
                   use_admitted_col (OSome Aggregate) false true true false UReturned = true /\
                   use_admitted_col (OSome Keyed) false true true false UReturned = false) =
  ()

#pop-options

(* ───────────────────────────────────────────────────────────────────
   Section 2 — T2: Monotone limit composition (Policy.fs cost limits)
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 1 --ifuel 2"

/// `Fuaran.DB.LimitSpec` (`Model.fs` L175-190).
type limit_spec = {
  l_max_rows: int;
  l_max_joins: opt int;
  l_max_group_keys: opt int;
  l_min_group_size: opt int;
  l_timeout_seconds: opt int;
}

/// `Fuaran.DB.CostLimits` (`Policy.fs` L81-94).
type cost_limits = {
  c_max_rows: int;
  c_max_joins: opt int;
  c_max_group_keys: opt int;
  c_min_group_size: opt int;
  c_timeout_seconds: int;
}

let rec min_pos (cur: int) (xs: list int) : Tot int (decreases xs) =
  match xs with
  | [] -> cur
  | x :: rest -> min_pos (if x < cur then x else cur) rest

let rec max_pos (cur: int) (xs: list int) : Tot int (decreases xs) =
  match xs with
  | [] -> cur
  | x :: rest -> max_pos (if x > cur then x else cur) rest

/// Exact model of `Policy.tightestUpper` (`Policy.fs` L1284-1285).
let tightest_upper (xs: list int) : opt int =
  match xs with
  | [] -> ONone
  | x :: rest -> OSome (min_pos x rest)

/// Exact model of `Policy.tightestLower` (`Policy.fs` L1287-1288).
let tightest_lower (xs: list int) : opt int =
  match xs with
  | [] -> ONone
  | x :: rest -> OSome (max_pos x rest)

let rec choose_opt (#a #b: Type0) (f: a -> opt b) (xs: list a) : Tot (list b) (decreases xs) =
  match xs with
  | [] -> []
  | x :: rest ->
      (match f x with
       | ONone -> choose_opt f rest
       | OSome y -> y :: choose_opt f rest)

/// Exact model of `Policy.cost` limit aggregation (`Policy.fs` L1398-1412).
let combine_limits (decls: list limit_spec) : opt cost_limits =
  match tightest_upper (map_list (fun d -> d.l_max_rows) decls),
        tightest_upper (choose_opt (fun d -> d.l_timeout_seconds) decls) with
  | OSome max_rows, OSome timeout ->
      OSome {
        c_max_rows = max_rows;
        c_max_joins = tightest_upper (choose_opt (fun d -> d.l_max_joins) decls);
        c_max_group_keys = tightest_upper (choose_opt (fun d -> d.l_max_group_keys) decls);
        c_min_group_size = tightest_lower (choose_opt (fun d -> d.l_min_group_size) decls);
        c_timeout_seconds = timeout;
      }
  | _, _ -> ONone

/// Exact model of `Policy.within` (`Policy.fs` L1414-1418).
let within_cap (n: int) (cap: opt int) : bool =
  n = 0 || (match cap with | OSome c -> n <= c | ONone -> false)

let cost_admitted (lim: cost_limits) (rows joins keys: int) : bool =
  rows <= lim.c_max_rows && within_cap joins lim.c_max_joins && within_cap keys lim.c_max_group_keys

let cap_tighter (tight loose: opt int) : bool =
  match tight, loose with
  | ONone, _ -> true
  | OSome x, OSome y -> x <= y
  | OSome _, ONone -> false

let floor_tighter (tight loose: opt int) : bool =
  match tight, loose with
  | _, ONone -> true
  | OSome x, OSome y -> x >= y
  | ONone, OSome _ -> false

let limits_tighter (tight loose: cost_limits) : bool =
  tight.c_max_rows <= loose.c_max_rows &&
  tight.c_timeout_seconds <= loose.c_timeout_seconds &&
  cap_tighter tight.c_max_joins loose.c_max_joins &&
  cap_tighter tight.c_max_group_keys loose.c_max_group_keys &&
  floor_tighter tight.c_min_group_size loose.c_min_group_size

let rec min_pos_le_cur (cur: int) (xs: list int)
  : Lemma (ensures min_pos cur xs <= cur) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> min_pos_le_cur (if x < cur then x else cur) rest

let rec min_pos_mem (cur: int) (xs: list int)
  : Lemma (ensures min_pos cur xs = cur \/ mem_eq (min_pos cur xs) xs) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> min_pos_mem (if x < cur then x else cur) rest

let rec min_pos_le_all (cur: int) (xs: list int) (y: int)
  : Lemma (requires mem_eq y xs)
          (ensures min_pos cur xs <= y)
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
      if x = y then min_pos_le_cur (if x < cur then x else cur) rest
      else min_pos_le_all (if x < cur then x else cur) rest y

/// `tightest_upper_is_min`. `tightest_upper` returns `ONone` on empty and the exact
/// minimum element otherwise.
let tightest_upper_is_min (xs: list int) (y: int)
  : Lemma (ensures (xs == [] <==> ONone? (tightest_upper xs)) /\
                   (mem_eq y xs ==>
                      (match tightest_upper xs with
                       | OSome m -> m <= y /\ mem_eq m xs
                       | ONone -> False))) =
  match xs with
  | [] -> ()
  | hd :: rest ->
      min_pos_mem hd rest;
      if y = hd then min_pos_le_cur hd rest
      else if mem_eq y rest then min_pos_le_all hd rest y

let rec max_pos_ge_cur (cur: int) (xs: list int)
  : Lemma (ensures max_pos cur xs >= cur) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> max_pos_ge_cur (if x > cur then x else cur) rest

let rec max_pos_mem (cur: int) (xs: list int)
  : Lemma (ensures max_pos cur xs = cur \/ mem_eq (max_pos cur xs) xs) (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest -> max_pos_mem (if x > cur then x else cur) rest

let rec max_pos_ge_all (cur: int) (xs: list int) (y: int)
  : Lemma (requires mem_eq y xs)
          (ensures max_pos cur xs >= y)
          (decreases xs) =
  match xs with
  | [] -> ()
  | x :: rest ->
      if x = y then max_pos_ge_cur (if x > cur then x else cur) rest
      else max_pos_ge_all (if x > cur then x else cur) rest y

/// `tightest_lower_is_max`. `tightest_lower` returns `ONone` on empty and the exact
/// maximum element otherwise.
let tightest_lower_is_max (xs: list int) (y: int)
  : Lemma (ensures (xs == [] <==> ONone? (tightest_lower xs)) /\
                   (mem_eq y xs ==>
                      (match tightest_lower xs with
                       | OSome m -> m >= y /\ mem_eq m xs
                       | ONone -> False))) =
  match xs with
  | [] -> ()
  | hd :: rest ->
      max_pos_mem hd rest;
      if y = hd then max_pos_ge_cur hd rest
      else if mem_eq y rest then max_pos_ge_all hd rest y

let rec min_pos_prepend_comm (x: int) (cur: int) (xs: list int)
  : Lemma (ensures min_pos (if x < cur then x else cur) xs ==
                   (let m = min_pos cur xs in if x < m then x else m))
          (decreases xs) =
  match xs with
  | [] -> ()
  | y :: rest ->
      min_pos_prepend_comm x (if y < cur then y else cur) rest;
      min_pos_le_cur (if y < cur then y else cur) rest

let rec max_pos_prepend_comm (x: int) (cur: int) (xs: list int)
  : Lemma (ensures max_pos (if x > cur then x else cur) xs ==
                   (let m = max_pos cur xs in if x > m then x else m))
          (decreases xs) =
  match xs with
  | [] -> ()
  | y :: rest ->
      max_pos_prepend_comm x (if y > cur then y else cur) rest;
      max_pos_ge_cur (if y > cur then y else cur) rest

let tightest_upper_cons (x: int) (xs: list int)
  : Lemma (ensures (match tightest_upper xs with
                    | ONone -> tightest_upper (x :: xs) == OSome x
                    | OSome m -> tightest_upper (x :: xs) == OSome (if x < m then x else m))) =
  match xs with
  | [] -> ()
  | hd :: rest -> min_pos_prepend_comm x hd rest

let tightest_lower_cons (x: int) (xs: list int)
  : Lemma (ensures (match tightest_lower xs with
                    | ONone -> tightest_lower (x :: xs) == OSome x
                    | OSome m -> tightest_lower (x :: xs) == OSome (if x > m then x else m))) =
  match xs with
  | [] -> ()
  | hd :: rest -> max_pos_prepend_comm x hd rest

/// `combine_limits_monotone`. Adding a `limit_spec` `d` onto existing declarations `decls`
/// tightens or preserves `MaxRows` and `TimeoutSeconds` unconditionally, tightens or preserves
/// `MaxJoins` and `MaxGroupKeys` whenever `d` omits them or `decls` already declares them,
/// and raises or preserves `MinGroupSize` unconditionally.
let combine_limits_monotone (d: limit_spec) (decls: list limit_spec)
  : Lemma (requires OSome? (combine_limits decls) /\
                    (ONone? d.l_max_joins \/ OSome? (OSome?.item (combine_limits decls)).c_max_joins) /\
                    (ONone? d.l_max_group_keys \/ OSome? (OSome?.item (combine_limits decls)).c_max_group_keys))
          (ensures (match combine_limits (d :: decls), combine_limits decls with
                    | OSome next, OSome prev -> limits_tighter next prev
                    | _, _ -> False)) =
  let rows = map_list (fun l -> l.l_max_rows) decls in
  let tos = choose_opt (fun l -> l.l_timeout_seconds) decls in
  let joins = choose_opt (fun l -> l.l_max_joins) decls in
  let keys = choose_opt (fun l -> l.l_max_group_keys) decls in
  let floors = choose_opt (fun l -> l.l_min_group_size) decls in
  tightest_upper_cons d.l_max_rows rows;
  (match d.l_timeout_seconds with | ONone -> () | OSome t -> tightest_upper_cons t tos);
  (match d.l_max_joins with | ONone -> () | OSome j -> tightest_upper_cons j joins);
  (match d.l_max_group_keys with | ONone -> () | OSome k -> tightest_upper_cons k keys);
  (match d.l_min_group_size with | ONone -> () | OSome f -> tightest_lower_cons f floors)

/// `cost_admitted_monotone`. If `tight` is tighter than or equal to `loose`, any request
/// admitted under `tight` is also admitted under `loose`.
let cost_admitted_monotone (tight loose: cost_limits) (rows joins keys: int)
  : Lemma (requires limits_tighter tight loose /\ cost_admitted tight rows joins keys)
          (ensures cost_admitted loose rows joins keys) =
  ()

#push-options "--fuel 2 --ifuel 2"
let tightest_upper_swap (x y: int) (xs: list int)
  : Lemma (ensures tightest_upper (x :: y :: xs) == tightest_upper (y :: x :: xs)) =
  tightest_upper_cons x (y :: xs);
  tightest_upper_cons y xs;
  tightest_upper_cons y (x :: xs);
  tightest_upper_cons x xs

let tightest_lower_swap (x y: int) (xs: list int)
  : Lemma (ensures tightest_lower (x :: y :: xs) == tightest_lower (y :: x :: xs)) =
  tightest_lower_cons x (y :: xs);
  tightest_lower_cons y xs;
  tightest_lower_cons y (x :: xs);
  tightest_lower_cons x xs

let choose_opt_swap (#a: Type0) (f: a -> opt int) (x y: a) (xs: list a)
  : Lemma (ensures tightest_upper (choose_opt f (x :: y :: xs)) ==
                   tightest_upper (choose_opt f (y :: x :: xs)) /\
                   tightest_lower (choose_opt f (x :: y :: xs)) ==
                   tightest_lower (choose_opt f (y :: x :: xs))) =
  match f x, f y with
  | OSome fx, OSome fy ->
      tightest_upper_swap fx fy (choose_opt f xs);
      tightest_lower_swap fx fy (choose_opt f xs)
  | _, _ -> ()

/// `combine_limits_order_invariant`. Combining limits is invariant to the order of adjacent
/// declarations (so table-first and model-first yield identical `CostLimits`).
let combine_limits_order_invariant (a b: limit_spec) (rest: list limit_spec)
  : Lemma (ensures combine_limits (a :: b :: rest) == combine_limits (b :: a :: rest)) =
  tightest_upper_swap a.l_max_rows b.l_max_rows (map_list (fun l -> l.l_max_rows) rest);
  choose_opt_swap (fun l -> l.l_timeout_seconds) a b rest;
  choose_opt_swap (fun l -> l.l_max_joins) a b rest;
  choose_opt_swap (fun l -> l.l_max_group_keys) a b rest;
  choose_opt_swap (fun l -> l.l_min_group_size) a b rest
#pop-options

#pop-options

(* ───────────────────────────────────────────────────────────────────
   Section 3 — T1: Group-size floor noninterference, single-query
               differencing closure (D29), and Keyed-bijection invariance
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 1 --ifuel 2"

type val_t =
  | VNull : val_t
  | VInt  : v: int -> val_t
  | VStr  : s: string -> val_t

type row = list (string & val_t)

let lookup_col (c: string) (r: row) : val_t =
  opt_default VNull (assoc_find c r)

let is_non_null (v: val_t) : bool =
  match v with
  | VNull -> false
  | VInt _ -> true
  | VStr _ -> true

/// D20 presence predicate: non-null and non-empty string.
let is_present_val (v: val_t) : bool =
  match v with
  | VNull -> false
  | VStr "" -> false
  | VInt _ -> true
  | VStr _ -> true

let rec contrib_count (col: string) (rows: list row) : Tot nat (decreases rows) =
  match rows with
  | [] -> 0
  | r :: rest ->
      (if is_non_null (lookup_col col r) then 1 else 0) + contrib_count col rest

let rec sum_col (col: string) (rows: list row) : Tot int (decreases rows) =
  match rows with
  | [] -> 0
  | r :: rest ->
      let v = match lookup_col col r with | VInt n -> n | _ -> 0 in
      v + sum_col col rest

let rec all_zero_or_at_floor (floor: int) (cols: list string) (grp: list row)
  : Tot bool (decreases cols) =
  match cols with
  | [] -> true
  | c :: rest ->
      let cnt = contrib_count c grp in
      (cnt = 0 || cnt >= floor) && all_zero_or_at_floor floor rest grp

let rec any_at_floor (floor: int) (cols: list string) (grp: list row)
  : Tot bool (decreases cols) =
  match cols with
  | [] -> false
  | c :: rest -> contrib_count c grp >= floor || any_at_floor floor rest grp

/// Exact model of `Policy.floored` group retention predicate (`Policy.fs` L1592-1620, D21).
let floor_keeps_group (floor: int) (counted_cols: list string) (grp: list row) : bool =
  if floor <= 1 then true
  else
    match counted_cols with
    | [] -> true
    | [c] -> contrib_count c grp >= floor
    | _ :: _ -> all_zero_or_at_floor floor counted_cols grp && any_at_floor floor counted_cols grp

let group_agg_output (floor: int) (counted_cols: list string) (agg_col: string) (grp: list row)
  : opt int =
  if floor_keeps_group floor counted_cols grp then OSome (sum_col agg_col grp) else ONone

/// Exact model of `Policy.checkDifferencing` (`Policy.fs` L1938-1973, D29).
let check_differencing (floor: opt int) (distinct_classified_inputs: nat) : bool =
  match floor with
  | OSome f -> if f > 1 && distinct_classified_inputs > 1 then false else true
  | ONone -> true

/// `single_record_noninterference_below_floor`. Under any `floor > 1`, any two group databases
/// `g1` and `g2` whose contributor counts on protected column `c` are both strictly below `floor`
/// produce the identical suppressed group output (`ONone`).
let single_record_noninterference_below_floor
  (floor: int)
  (c agg_col: string)
  (g1 g2: list row)
  : Lemma (requires floor > 1 /\ contrib_count c g1 < floor /\ contrib_count c g2 < floor)
          (ensures group_agg_output floor [c] agg_col g1 == ONone /\
                   group_agg_output floor [c] agg_col g2 == ONone /\
                   group_agg_output floor [c] agg_col g1 == group_agg_output floor [c] agg_col g2) =
  ()

/// `single_record_insertion_below_floor`. Inserting any single secret row `secret_row` into a
/// group `g` with fewer than `floor - 1` contributors (or a `VNull` classified value at any count)
/// cannot alter the group's floored aggregate output.
let single_record_insertion_below_floor
  (floor: int)
  (c agg_col: string)
  (secret_row: row)
  (g: list row)
  : Lemma (requires floor > 1 /\
                    (contrib_count c g + 1 < floor \/
                     (not (is_non_null (lookup_col c secret_row)) /\
                      lookup_col agg_col secret_row == VNull)))
          (ensures group_agg_output floor [c] agg_col (secret_row :: g) ==
                   group_agg_output floor [c] agg_col g) =
  ()

let diff_row (sal: int) (without1: val_t) : row =
  [("salary", VInt sal); ("without_one", without1)]

let diff_attack_group : list row =
  [ diff_row 100 VNull
  ; diff_row 200 (VInt 200)
  ; diff_row 300 (VInt 300)
  ; diff_row 400 (VInt 400)
  ; diff_row 500 (VInt 500) ]

/// `differencing_closure_closes_two_agg_attack`. Concrete witness showing that without D29's
/// `check_differencing`, a single `GroupBy` over 5 vs 4 contributors passes D21 (`MinGroupSize = 3`)
/// and recovers the excluded row's exact value (`100`) by subtraction, while `check_differencing`
/// refuses it fail-closed (`false`).
let differencing_closure_closes_two_agg_attack ()
  : Lemma (ensures contrib_count "salary" diff_attack_group == 5 /\
                   contrib_count "without_one" diff_attack_group == 4 /\
                   floor_keeps_group 3 ["salary"; "without_one"] diff_attack_group = true /\
                   sum_col "salary" diff_attack_group - sum_col "without_one" diff_attack_group == 100 /\
                   check_differencing (OSome 3) 2 = false /\
                   check_differencing (OSome 3) 1 = true) =
  assert_norm (contrib_count "salary" diff_attack_group == 5);
  assert_norm (contrib_count "without_one" diff_attack_group == 4);
  assert_norm (floor_keeps_group 3 ["salary"; "without_one"] diff_attack_group = true);
  assert_norm (sum_col "salary" diff_attack_group - sum_col "without_one" diff_attack_group == 100)

#pop-options

(* ── T1b: Invariance under any bijection on Keyed column values ── *)

#push-options "--fuel 1 --ifuel 2"

/// A bijection `(fwd, inv)` on `val_t` preserving `VNull` and the D20 empty-string sentinel.
[@@ noextract_to "FSharp"]
let is_presence_preserving_bijection (fwd inv: val_t -> val_t) : prop =
  (forall (x: val_t). inv (fwd x) == x /\ fwd (inv x) == x) /\
  fwd VNull == VNull /\
  inv VNull == VNull /\
  fwd (VStr "") == VStr "" /\
  inv (VStr "") == VStr ""

/// Map `f` over every column in `r` whose name belongs to `key_cols`.
let rec map_row_cols (f: val_t -> val_t) (key_cols: list string) (r: row) : Tot row (decreases r) =
  match r with
  | [] -> []
  | (c, v) :: rest ->
      (c, (if mem_eq c key_cols then f v else v)) :: map_row_cols f key_cols rest

let map_table_cols (f: val_t -> val_t) (key_cols: list string) (t: list row) : list row =
  map_list (map_row_cols f key_cols) t

let rec lookup_map_row_cols (f: val_t -> val_t) (key_cols: list string) (col: string) (r: row)
  : Lemma (requires f VNull == VNull)
          (ensures lookup_col col (map_row_cols f key_cols r) ==
                   (if mem_eq col key_cols then f (lookup_col col r) else lookup_col col r))
          (decreases r) =
  match r with
  | [] -> ()
  | (c, _) :: rest ->
      if col = c then () else lookup_map_row_cols f key_cols col rest

let bijection_preserves_presence (fwd inv: val_t -> val_t) (v: val_t)
  : Lemma (requires is_presence_preserving_bijection fwd inv)
          (ensures is_present_val (fwd v) == is_present_val v /\
                   is_non_null (fwd v) == is_non_null v) =
  match v with
  | VNull -> ()
  | VStr "" -> ()
  | VInt _ ->
      (match fwd v with
       | VNull -> assert (inv (fwd v) == VNull)
       | VStr "" -> assert (inv (fwd v) == VStr "")
       | _ -> ())
  | VStr _ ->
      (match fwd v with
       | VNull -> assert (inv (fwd v) == VNull)
       | VStr "" -> assert (inv (fwd v) == VStr "")
       | _ -> ())

let filter_presence (col: string) (t: list row) : list row =
  filter_list (fun r -> is_present_val (lookup_col col r)) t

/// `filter_presence_bijection_commutes`. A D20 presence filter commutes with ANY
/// presence-preserving bijection on the keyed columns.
let rec filter_presence_bijection_commutes
  (fwd inv: val_t -> val_t)
  (key_cols: list string)
  (col: string)
  (t: list row)
  : Lemma (requires is_presence_preserving_bijection fwd inv)
          (ensures filter_presence col (map_table_cols fwd key_cols t) ==
                   map_table_cols fwd key_cols (filter_presence col t))
          (decreases t) =
  match t with
  | [] -> ()
  | r :: rest ->
      lookup_map_row_cols fwd key_cols col r;
      bijection_preserves_presence fwd inv (lookup_col col r);
      filter_presence_bijection_commutes fwd inv key_cols col rest

let equi_join_matches (lcol rcol: string) (lr rr: row) : bool =
  let lv = lookup_col lcol lr in
  is_non_null lv && lv = lookup_col rcol rr

let rec join_row_matches
  (lcol rcol: string)
  (lr: row)
  (right_tbl: list row)
  : Tot (list (row & row)) (decreases right_tbl) =
  match right_tbl with
  | [] -> []
  | rr :: rest ->
      if equi_join_matches lcol rcol lr rr then
        (lr, rr) :: join_row_matches lcol rcol lr rest
      else join_row_matches lcol rcol lr rest

let rec equi_join_pairs (lcol rcol: string) (left_tbl right_tbl: list row)
  : Tot (list (row & row)) (decreases left_tbl) =
  match left_tbl with
  | [] -> []
  | lr :: rest ->
      append_list (join_row_matches lcol rcol lr right_tbl)
                  (equi_join_pairs lcol rcol rest right_tbl)

let rec join_row_matches_comm
  (fwd inv: val_t -> val_t)
  (lkey_cols rkey_cols: list string)
  (lcol rcol: string)
  (lr: row)
  (right_tbl: list row)
  : Lemma (requires is_presence_preserving_bijection fwd inv /\
                    (mem_eq lcol lkey_cols <==> mem_eq rcol rkey_cols))
          (ensures join_row_matches lcol rcol (map_row_cols fwd lkey_cols lr)
                                              (map_table_cols fwd rkey_cols right_tbl) ==
                   map_list (fun (a, b) -> (map_row_cols fwd lkey_cols a, map_row_cols fwd rkey_cols b))
                            (join_row_matches lcol rcol lr right_tbl))
          (decreases right_tbl) =
  match right_tbl with
  | [] -> ()
  | rr :: rest ->
      lookup_map_row_cols fwd lkey_cols lcol lr;
      lookup_map_row_cols fwd rkey_cols rcol rr;
      bijection_preserves_presence fwd inv (lookup_col lcol lr);
      join_row_matches_comm fwd inv lkey_cols rkey_cols lcol rcol lr rest

let rec map_append (#a #b: Type0) (f: a -> b) (xs ys: list a)
  : Lemma (ensures map_list f (append_list xs ys) == append_list (map_list f xs) (map_list f ys))
          (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> map_append f rest ys

/// `equi_join_bijection_commutes`. Equi-join matching commutes with ANY presence-preserving
/// bijection applied to matching keyed join columns.
let rec equi_join_bijection_commutes
  (fwd inv: val_t -> val_t)
  (lkey_cols rkey_cols: list string)
  (lcol rcol: string)
  (left_tbl right_tbl: list row)
  : Lemma (requires is_presence_preserving_bijection fwd inv /\
                    (mem_eq lcol lkey_cols <==> mem_eq rcol rkey_cols))
          (ensures equi_join_pairs lcol rcol (map_table_cols fwd lkey_cols left_tbl)
                                             (map_table_cols fwd rkey_cols right_tbl) ==
                   map_list (fun (a, b) -> (map_row_cols fwd lkey_cols a, map_row_cols fwd rkey_cols b))
                            (equi_join_pairs lcol rcol left_tbl right_tbl))
          (decreases left_tbl) =
  match left_tbl with
  | [] -> ()
  | lr :: rest ->
      join_row_matches_comm fwd inv lkey_cols rkey_cols lcol rcol lr right_tbl;
      equi_join_bijection_commutes fwd inv lkey_cols rkey_cols lcol rcol rest right_tbl;
      map_append (fun (a, b) -> (map_row_cols fwd lkey_cols a, map_row_cols fwd rkey_cols b))
                 (join_row_matches lcol rcol lr right_tbl)
                 (equi_join_pairs lcol rcol rest right_tbl)

let rec count_distinct_vals (vs: list val_t) : Tot nat (decreases vs) =
  match vs with
  | [] -> 0
  | v :: rest ->
      (if mem_eq v rest then 0 else 1) + count_distinct_vals rest

/// `count_distinct_bijection_invariant`. `CountDistinct` is invariant under ANY bijection.
let rec count_distinct_bijection_invariant (fwd inv: val_t -> val_t) (vs: list val_t)
  : Lemma (requires forall (x: val_t). inv (fwd x) == x /\ fwd (inv x) == x)
          (ensures count_distinct_vals (map_list fwd vs) == count_distinct_vals vs)
          (decreases vs) =
  match vs with
  | [] -> ()
  | v :: rest ->
      (if mem_eq v rest then mem_map fwd v rest
       else begin
         let rec no_ghost (w: val_t) (rs: list val_t)
           : Lemma (requires not (mem_eq w rs) /\ (forall (x: val_t). inv (fwd x) == x))
                   (ensures not (mem_eq (fwd w) (map_list fwd rs)))
                   (decreases rs) =
           match rs with
           | [] -> ()
           | _ :: rrest -> no_ghost w rrest
         in
         no_ghost v rest
       end);
      count_distinct_bijection_invariant fwd inv rest

type keyed_group = {
  kg_pub: val_t;
  kg_key: val_t;
  kg_cnt: nat;
}

type pub_rollup = {
  pr_pub: val_t;
  pr_groups: nat;
  pr_total: nat;
}

let rec insert_keyed_group (p k: val_t) (gs: list keyed_group)
  : Tot (list keyed_group) (decreases gs) =
  match gs with
  | [] -> [{ kg_pub = p; kg_key = k; kg_cnt = 1 }]
  | g :: rest ->
      if g.kg_pub = p && g.kg_key = k then
        { g with kg_cnt = g.kg_cnt + 1 } :: rest
      else g :: insert_keyed_group p k rest

let rec group_by_pub_and_keyed (pub_col keyed_col: string) (t: list row)
  : Tot (list keyed_group) (decreases t) =
  match t with
  | [] -> []
  | r :: rest ->
      insert_keyed_group (lookup_col pub_col r) (lookup_col keyed_col r)
        (group_by_pub_and_keyed pub_col keyed_col rest)

let rec insert_pub_rollup (g: keyed_group) (rs: list pub_rollup)
  : Tot (list pub_rollup) (decreases rs) =
  match rs with
  | [] -> [{ pr_pub = g.kg_pub; pr_groups = 1; pr_total = g.kg_cnt }]
  | r :: rest ->
      if r.pr_pub = g.kg_pub then
        { r with pr_groups = r.pr_groups + 1; pr_total = r.pr_total + g.kg_cnt } :: rest
      else r :: insert_pub_rollup g rest

let rec rollup_groups_to_pub (gs: list keyed_group) : Tot (list pub_rollup) (decreases gs) =
  match gs with
  | [] -> []
  | g :: rest -> insert_pub_rollup g (rollup_groups_to_pub rest)

/// Two-stage Keyed rollup: group by `(pub_col, keyed_col)`, then re-aggregate to `pub_col`
/// (stripping the keyed grain as required by `KeyGrain` / `KeyInResult` in `Policy.fs`).
let rollup_by_public_after_keyed (keyed_col pub_col: string) (t: list row) : list pub_rollup =
  rollup_groups_to_pub (group_by_pub_and_keyed pub_col keyed_col t)

let map_keyed_group (fwd: val_t -> val_t) (g: keyed_group) : keyed_group =
  { g with kg_key = fwd g.kg_key }

let rec insert_keyed_group_comm
  (fwd inv: val_t -> val_t)
  (p k: val_t)
  (gs: list keyed_group)
  : Lemma (requires forall (x: val_t). inv (fwd x) == x /\ fwd (inv x) == x)
          (ensures insert_keyed_group p (fwd k) (map_list (map_keyed_group fwd) gs) ==
                   map_list (map_keyed_group fwd) (insert_keyed_group p k gs))
          (decreases gs) =
  match gs with
  | [] -> ()
  | g :: rest ->
      if g.kg_pub = p && g.kg_key = k then ()
      else insert_keyed_group_comm fwd inv p k rest

#push-options "--fuel 2 --ifuel 2"
let rec group_by_pub_and_keyed_comm
  (fwd inv: val_t -> val_t)
  (pub_col keyed_col: string)
  (t: list row)
  : Lemma (requires is_presence_preserving_bijection fwd inv /\ pub_col <> keyed_col)
          (ensures group_by_pub_and_keyed pub_col keyed_col (map_table_cols fwd [keyed_col] t) ==
                   map_list (map_keyed_group fwd) (group_by_pub_and_keyed pub_col keyed_col t))
          (decreases t) =
  match t with
  | [] -> ()
  | r :: rest ->
      assert (mem_eq pub_col [keyed_col] = false);
      assert (mem_eq keyed_col [keyed_col] = true);
      lookup_map_row_cols fwd [keyed_col] pub_col r;
      lookup_map_row_cols fwd [keyed_col] keyed_col r;
      group_by_pub_and_keyed_comm fwd inv pub_col keyed_col rest;
      insert_keyed_group_comm fwd inv (lookup_col pub_col r) (lookup_col keyed_col r)
        (group_by_pub_and_keyed pub_col keyed_col rest)
#pop-options

let rec insert_pub_rollup_map_keyed_group (fwd: val_t -> val_t) (g: keyed_group) (rs: list pub_rollup)
  : Lemma (ensures insert_pub_rollup (map_keyed_group fwd g) rs == insert_pub_rollup g rs)
          (decreases rs) =
  match rs with
  | [] -> ()
  | r :: rest ->
      if r.pr_pub = g.kg_pub then ()
      else insert_pub_rollup_map_keyed_group fwd g rest

let rec rollup_groups_map_invariant (fwd: val_t -> val_t) (gs: list keyed_group)
  : Lemma (ensures rollup_groups_to_pub (map_list (map_keyed_group fwd) gs) ==
                   rollup_groups_to_pub gs)
          (decreases gs) =
  match gs with
  | [] -> ()
  | g :: rest ->
      rollup_groups_map_invariant fwd rest;
      insert_pub_rollup_map_keyed_group fwd g (rollup_groups_to_pub rest)

/// `keyed_rollup_bijection_invariant`. Re-grouping a `Keyed`-grouped table onto a public
/// (non-keyed) grain produces identical outputs under ANY presence-preserving bijection
/// on the `Keyed` column.
let keyed_rollup_bijection_invariant
  (fwd inv: val_t -> val_t)
  (keyed_col pub_col: string)
  (t: list row)
  : Lemma (requires is_presence_preserving_bijection fwd inv /\ pub_col <> keyed_col)
          (ensures rollup_by_public_after_keyed keyed_col pub_col (map_table_cols fwd [keyed_col] t) ==
                   rollup_by_public_after_keyed keyed_col pub_col t) =
  group_by_pub_and_keyed_comm fwd inv pub_col keyed_col t;
  rollup_groups_map_invariant fwd (group_by_pub_and_keyed pub_col keyed_col t)

let swap_dept (v: val_t) : val_t =
  match v with
  | VStr "eng" -> VStr "ops"
  | VStr "ops" -> VStr "eng"
  | other -> other

let bijection_witness_nonvacuous ()
  : Lemma (ensures is_presence_preserving_bijection swap_dept swap_dept) =
  ()

let swap_int_10_99 (v: val_t) : val_t =
  match v with
  | VInt 10 -> VInt 99
  | VInt 99 -> VInt 10
  | other -> other

let sum_on_keyed_not_bijection_invariant ()
  : Lemma (ensures is_presence_preserving_bijection swap_int_10_99 swap_int_10_99 /\
                   sum_col "k" (map_table_cols swap_int_10_99 ["k"] [[("k", VInt 10)]]) <>
                   sum_col "k" [[("k", VInt 10)]]) =
  assert_norm (sum_col "k" (map_table_cols swap_int_10_99 ["k"] [[("k", VInt 10)]]) = 99);
  assert_norm (sum_col "k" [[("k", VInt 10)]] = 10)

#pop-options

(* ───────────────────────────────────────────────────────────────────
   Section 4 — T3: Join column renaming (DataFrame.joinRightNames),
               SafeAggregate normal form, and schema-lineage totality
   ─────────────────────────────────────────────────────────────────── *)

#push-options "--fuel 1 --ifuel 2"

let digit_str (d: nat{d < 10}) : string =
  match d with
  | 0 -> "0"
  | 1 -> "1"
  | 2 -> "2"
  | 3 -> "3"
  | 4 -> "4"
  | 5 -> "5"
  | 6 -> "6"
  | 7 -> "7"
  | 8 -> "8"
  | _ -> "9"

let digit_str_len (d: nat{d < 10})
  : Lemma (ensures FStar.String.length (digit_str d) == 1) =
  assert_norm (FStar.String.length "0" == 1);
  assert_norm (FStar.String.length "1" == 1);
  assert_norm (FStar.String.length "2" == 1);
  assert_norm (FStar.String.length "3" == 1);
  assert_norm (FStar.String.length "4" == 1);
  assert_norm (FStar.String.length "5" == 1);
  assert_norm (FStar.String.length "6" == 1);
  assert_norm (FStar.String.length "7" == 1);
  assert_norm (FStar.String.length "8" == 1);
  assert_norm (FStar.String.length "9" == 1)

let digit_str_inj (d1 d2: nat{d1 < 10 /\ d2 < 10})
  : Lemma (requires digit_str d1 == digit_str d2)
          (ensures d1 == d2) =
  ()

let rec nat_to_str (n: nat) : Tot string (decreases n) =
  if n < 10 then digit_str n
  else Prims.strcat (nat_to_str (n / 10)) (digit_str (n % 10))

let rec nat_to_str_len_ge_1 (n: nat)
  : Lemma (ensures (n < 10 ==> FStar.String.length (nat_to_str n) == 1) /\
                   (n >= 10 ==> FStar.String.length (nat_to_str n) >= 2))
          (decreases n) =
  if n < 10 then digit_str_len n
  else begin
    nat_to_str_len_ge_1 (n / 10);
    digit_str_len (n % 10);
    FStar.String.concat_length (nat_to_str (n / 10)) (digit_str (n % 10))
  end

let rec nat_to_str_inj (m n: nat)
  : Lemma (requires nat_to_str m == nat_to_str n)
          (ensures m == n)
          (decreases m) =
  nat_to_str_len_ge_1 m;
  nat_to_str_len_ge_1 n;
  if m < 10 && n < 10 then digit_str_inj m n
  else if m >= 10 && n >= 10 then begin
    digit_str_len (m % 10);
    digit_str_len (n % 10);
    FStar.String.concat_injective
      (nat_to_str (m / 10)) (nat_to_str (n / 10))
      (digit_str (m % 10)) (digit_str (n % 10));
    nat_to_str_inj (m / 10) (n / 10);
    digit_str_inj (m % 10) (n % 10)
  end

let suffix_for (name: string) (n: pos) : string =
  if n = 1 then Prims.strcat name "_right"
  else Prims.strcat (Prims.strcat name "_right_") (nat_to_str n)

let suffix_for_inj (name: string) (n1 n2: pos)
  : Lemma (requires suffix_for name n1 == suffix_for name n2)
          (ensures n1 == n2) =
  if n1 = 1 && n2 = 1 then ()
  else if n1 = 1 && n2 >= 2 then begin
    assert_norm (FStar.String.length "_right" == 6);
    assert_norm (FStar.String.length "_right_" == 7);
    nat_to_str_len_ge_1 n2;
    FStar.String.concat_length name "_right";
    FStar.String.concat_length name "_right_";
    FStar.String.concat_length (Prims.strcat name "_right_") (nat_to_str n2)
  end else if n2 = 1 && n1 >= 2 then begin
    assert_norm (FStar.String.length "_right" == 6);
    assert_norm (FStar.String.length "_right_" == 7);
    nat_to_str_len_ge_1 n1;
    FStar.String.concat_length name "_right";
    FStar.String.concat_length name "_right_";
    FStar.String.concat_length (Prims.strcat name "_right_") (nat_to_str n1)
  end else begin
    FStar.String.concat_injective
      (Prims.strcat name "_right_") (Prims.strcat name "_right_")
      (nat_to_str n1) (nat_to_str n2);
    nat_to_str_inj n1 n2
  end

let rec count_hits (name: string) (taken: list string) (lo: pos) (count: nat)
  : Tot nat (decreases count) =
  if count = 0 then 0
  else
    (if mem_eq (suffix_for name lo) taken then 1 else 0) +
    count_hits name taken (lo + 1) (count - 1)

#push-options "--fuel 2 --ifuel 1"
let rec count_hits_le_one (name: string) (x: string) (lo: pos) (count: nat)
  : Lemma (ensures count_hits name [x] lo count <= 1) (decreases count) =
  if count = 0 then ()
  else if mem_eq (suffix_for name lo) [x] then begin
    assert (suffix_for name lo = x);
    let rec none_above (k: pos) (c: nat)
      : Lemma (requires k > lo)
              (ensures count_hits name [x] k c == 0)
              (decreases c) =
      if c = 0 then ()
      else begin
        (if suffix_for name k = x then suffix_for_inj name k lo);
        assert (mem_eq (suffix_for name k) [x] = false);
        none_above (k + 1) (c - 1)
      end
    in
    none_above (lo + 1) (count - 1)
  end else count_hits_le_one name x (lo + 1) (count - 1)
#pop-options

let rec count_hits_cons_le (name: string) (x: string) (xs: list string) (lo: pos) (count: nat)
  : Lemma (ensures count_hits name (x :: xs) lo count <=
                   count_hits name [x] lo count + count_hits name xs lo count)
          (decreases count) =
  if count = 0 then ()
  else count_hits_cons_le name x xs (lo + 1) (count - 1)

let rec count_hits_bound (name: string) (taken: list string) (lo: pos) (count: nat)
  : Lemma (ensures count_hits name taken lo count <= length_list taken)
          (decreases taken) =
  match taken with
  | [] ->
      let rec zero_empty (l: pos) (c: nat)
        : Lemma (ensures count_hits name [] l c == 0) (decreases c) =
        if c = 0 then () else zero_empty (l + 1) (c - 1)
      in
      zero_empty lo count
  | x :: xs ->
      count_hits_cons_le name x xs lo count;
      count_hits_le_one name x lo count;
      count_hits_bound name xs lo count

let rec find_fresh_suffix
  (name: string)
  (taken: list string)
  (n: pos)
  (rem: nat{count_hits name taken n rem < rem})
  : Tot (s: string{not (mem_eq s taken)}) (decreases rem) =
  let cand = suffix_for name n in
  if not (mem_eq cand taken) then cand
  else find_fresh_suffix name taken (n + 1) (rem - 1)

let rec join_right_names_aux
  (left_names: list string)
  (taken: list string)
  (right_names: list string)
  : Tot (list string) (decreases right_names) =
  match right_names with
  | [] -> []
  | name :: rest ->
      if mem_eq name left_names then
        let rem = length_list taken + 1 in
        let () = count_hits_bound name taken 1 rem in
        let chosen = find_fresh_suffix name taken 1 rem in
        chosen :: join_right_names_aux left_names (chosen :: taken) rest
      else
        name :: join_right_names_aux left_names taken rest

/// Exact model of `DataFrame.joinRightNames` (`DataFrame.fs` L7920-7944, `Policy.fs` L717).
let join_right_names (left_names right_names: list string) : list string =
  join_right_names_aux left_names (append_list left_names right_names) right_names

let rec join_right_names_aux_inv
  (left_names taken right_names: list string)
  : Lemma (requires no_repeats right_names /\
                    (forall (x: string). mem_eq x left_names ==> mem_eq x taken) /\
                    (forall (x: string). mem_eq x right_names ==> mem_eq x taken))
          (ensures (let res = join_right_names_aux left_names taken right_names in
                    length_list res == length_list right_names /\
                    no_repeats res /\
                    (forall (z: string). mem_eq z res ==> not (mem_eq z left_names)) /\
                    (forall (z: string). mem_eq z res ==>
                      (mem_eq z right_names \/ not (mem_eq z taken)))))
          (decreases right_names) =
  match right_names with
  | [] -> ()
  | name :: rest ->
      if mem_eq name left_names then begin
        let rem = length_list taken + 1 in
        count_hits_bound name taken 1 rem;
        let chosen = find_fresh_suffix name taken 1 rem in
        join_right_names_aux_inv left_names (chosen :: taken) rest
      end else
        join_right_names_aux_inv left_names taken rest

/// `join_right_names_properties`. For any `left_names` and `right_names` without repeats:
///   1. Length matches `right_names`.
///   2. Output contains zero collisions with `left_names`.
///   3. Output contains zero collisions among renamed right columns (`_right`, `_right_2`, ...).
///   4. `append_list left_names (join_right_names left_names right_names)` has zero duplicates.
let join_right_names_properties (left_names right_names: list string)
  : Lemma (requires no_repeats left_names /\ no_repeats right_names)
          (ensures (let out_r = join_right_names left_names right_names in
                    length_list out_r == length_list right_names /\
                    no_repeats out_r /\
                    (forall (z: string). mem_eq z out_r ==> not (mem_eq z left_names)) /\
                    no_repeats (append_list left_names out_r))) =
  let taken = append_list left_names right_names in
  let aux_mem (x: string) : Lemma (mem_eq x taken <==> (mem_eq x left_names \/ mem_eq x right_names)) =
    mem_append x left_names right_names
  in
  FStar.Classical.forall_intro aux_mem;
  join_right_names_aux_inv left_names taken right_names;
  let out_r = join_right_names left_names right_names in
  let disjoint_mem (z: string)
    : Lemma (requires mem_eq z left_names)
            (ensures not (mem_eq z out_r)) =
    ()
  in
  FStar.Classical.forall_intro (FStar.Classical.move_requires disjoint_mem);
  no_repeats_append left_names out_r

(* ── Schema-Lineage Algebra, SafeAggregate, and Pipeline Totality ── *)

/// `Fuaran.DB.ColumnRef` (`Policy.fs` L64-72).
type col_ref = {
  c_table: string;
  c_col: string;
  c_class: string;
}

/// `Policy.Lin` (`Policy.fs` L433-438).
type lin = {
  l_raw: list col_ref;
  l_agg: list col_ref;
  l_picked: list col_ref;
  l_tested: list col_ref;
  l_exact: opt col_ref;
}

let no_lin : lin = {
  l_raw = [];
  l_agg = [];
  l_picked = [];
  l_tested = [];
  l_exact = ONone;
}

let raw_lin (c: col_ref) : lin = {
  no_lin with
  l_raw = [c];
  l_exact = OSome c;
}

let join_lin (a b: lin) : lin = {
  l_raw = append_list a.l_raw b.l_raw;
  l_agg = append_list a.l_agg b.l_agg;
  l_picked = append_list a.l_picked b.l_picked;
  l_tested = append_list a.l_tested b.l_tested;
  l_exact = if a.l_exact = b.l_exact then a.l_exact else ONone;
}

/// `Policy.Flow` (`Policy.fs` L463-466).
type flow = {
  f_cols: list (string & lin);
  f_rest: opt lin;
  f_keys: list col_ref;
}

/// Exact model of `Policy.linOf` (`Policy.fs` L477-483):
/// fails closed (`ONone` -> `UnresolvedColumnLineage`) when absent from both `f_cols` and `f_rest`.
let lin_of (fl: flow) (name: string) : opt lin =
  match assoc_find name fl.f_cols with
  | OSome l -> OSome l
  | ONone -> fl.f_rest

let has_lineage (fl: flow) (cols: list string) : bool =
  forall_list (fun c -> OSome? (lin_of fl c)) cols

let rec lin_of_all (fl: flow) (names: list string) : Tot (opt lin) (decreases names) =
  match names with
  | [] -> OSome no_lin
  | n :: rest ->
      (match lin_of fl n, lin_of_all fl rest with
       | OSome l, OSome acc -> OSome (join_lin l acc)
       | _, _ -> ONone)

/// `lin_of_fails_closed`. When `f_rest == ONone` and `name` is not in `f_cols`,
/// `lin_of` always returns `ONone` (`UnresolvedColumnLineage`).
let lin_of_fails_closed (fl: flow) (name: string)
  : Lemma (requires ONone? fl.f_rest /\ ONone? (assoc_find name fl.f_cols))
          (ensures ONone? (lin_of fl name)) =
  ()

/// `Policy.SafeStage` (`Policy.fs` L1780-1785).
type safe_stage =
  | PreGroup
  | PostGroup
  | Projected
  | Sorted
  | Limited

let stage_rank (s: safe_stage) : nat =
  match s with
  | PreGroup -> 0
  | PostGroup -> 1
  | Projected -> 2
  | Sorted -> 3
  | Limited -> 4

type join_kind =
  | JInner
  | JLeft
  | JRight
  | JOuter
  | JSemi
  | JAnti

type agg_kind =
  | ACount
  | ASum
  | AMean
  | AMin
  | AMax
  | AMedian
  | AFirst
  | ALast

type agg_spec = {
  a_name: string;
  a_fn: agg_kind;
  a_of: string;
}

/// Pipeline steps for lineage, SafeAggregate, and join renaming.
type pstep =
  | SFilter  : reads: list string -> pstep
  | SProject : pairs: list (string & string) -> pstep
  | SDerive  : out_name: string -> reads: list string -> pstep
  | SGroupBy : keys: list string -> aggs: list agg_spec -> pstep
  | SJoin    : kind: join_kind -> left_keys: list string -> right_keys: list string -> right_flow: flow -> pstep
  | SSort    : keys: list string -> pstep
  | SLimit   : n: int -> pstep
  | SUnion   : other: flow -> pstep
  | SOtherAnalyticOrSet : pstep

let is_restricted_level (lvl: grant_level) : bool =
  lvl = Aggregate || lvl = Keyed

let lin_has_restricted (grants: list grant) (l: lin) : bool =
  let restricted (c: col_ref) =
    match resolve_level grants c.c_class with
    | OSome lvl -> is_restricted_level lvl
    | ONone -> false
  in
  exists_list restricted l.l_raw ||
  exists_list restricted l.l_agg ||
  exists_list restricted l.l_picked ||
  exists_list restricted l.l_tested

/// Exact model of one step transition in `Policy.checkSafePipeline` (`Policy.fs` L1797-1892).
let check_safe_step
  (grants: list grant)
  (all_agg_operands: bool)
  (pre_flow: flow)
  (stage: safe_stage)
  (step: pstep)
  : opt safe_stage =
  match step with
  | SFilter _ ->
      (match stage with
       | PreGroup -> OSome PreGroup
       | PostGroup -> OSome PostGroup
       | Projected | Sorted | Limited -> ONone)
  | SJoin _ _ _ _ ->
      (match stage with
       | PreGroup -> OSome PreGroup
       | PostGroup | Projected | Sorted | Limited -> ONone)
  | SProject _ ->
      (match stage with
       | PreGroup -> OSome PreGroup
       | PostGroup -> OSome Projected
       | Projected -> OSome Projected
       | Sorted | Limited -> ONone)
  | SDerive _ reads ->
      (match stage with
       | PreGroup ->
           (match lin_of_all pre_flow reads with
            | OSome l -> if lin_has_restricted grants l then ONone else OSome PreGroup
            | ONone -> ONone)
       | PostGroup | Projected | Sorted | Limited -> ONone)
  | SGroupBy _ _ ->
      (match stage with
       | PreGroup -> OSome PostGroup
       | PostGroup | Projected | Sorted | Limited -> ONone)
  | SSort _ ->
      (match stage with
       | PreGroup -> if all_agg_operands then OSome Sorted else ONone
       | PostGroup | Projected -> OSome Sorted
       | Sorted | Limited -> ONone)
  | SLimit _ ->
      (match stage with
       | PreGroup -> if all_agg_operands then OSome Limited else ONone
       | PostGroup | Projected | Sorted -> OSome Limited
       | Limited -> ONone)
  | SUnion _ | SOtherAnalyticOrSet -> ONone

let rec check_safe_steps
  (grants: list grant)
  (all_agg_operands: bool)
  (stage: safe_stage)
  (steps: list (pstep & flow))
  : Tot bool (decreases steps) =
  match steps with
  | [] -> true
  | (step, pre_flow) :: rest ->
      (match check_safe_step grants all_agg_operands pre_flow stage step with
       | ONone -> false
       | OSome next_stage -> check_safe_steps grants all_agg_operands next_stage rest)

/// `safe_aggregate_stage_monotone`. Every admitted `SafeAggregate` transition monotonically
/// advances or preserves `stage_rank`; `GroupBy` occurs only from `PreGroup -> PostGroup`;
/// pre-`GroupBy` `Derive` over `Aggregate`/`Keyed` is refused; post-`GroupBy` `Derive` is refused;
/// analytical/set steps are refused.
let safe_aggregate_stage_monotone
  (grants: list grant)
  (all_agg_operands: bool)
  (pre_flow: flow)
  (stage: safe_stage)
  (step: pstep)
  : Lemma (ensures (match check_safe_step grants all_agg_operands pre_flow stage step with
                    | ONone -> True
                    | OSome next -> stage_rank next >= stage_rank stage) /\
                   (SGroupBy? step /\ OSome? (check_safe_step grants all_agg_operands pre_flow stage step) ==>
                      stage == PreGroup) /\
                   (SOtherAnalyticOrSet? step \/ SUnion? step ==>
                      ONone? (check_safe_step grants all_agg_operands pre_flow stage step)) /\
                   (SDerive? step /\ stage <> PreGroup ==>
                      ONone? (check_safe_step grants all_agg_operands pre_flow stage step))) =
  ()

let rec safe_steps_never_admit_second_groupby
  (grants: list grant)
  (all_agg_operands: bool)
  (stage: safe_stage)
  (steps: list (pstep & flow))
  : Lemma (requires stage_rank stage >= 1 /\ check_safe_steps grants all_agg_operands stage steps)
          (ensures forall_list (fun (s, _) -> not (SGroupBy? s)) steps)
          (decreases steps) =
  match steps with
  | [] -> ()
  | (step, pre_flow) :: rest ->
      (match check_safe_step grants all_agg_operands pre_flow stage step with
       | OSome next ->
           safe_aggregate_stage_monotone grants all_agg_operands pre_flow stage step;
           safe_steps_never_admit_second_groupby grants all_agg_operands next rest)

let safe_steps_no_post_groupby_derive
  (grants: list grant)
  (all_agg_operands: bool)
  (stage: safe_stage)
  (steps: list (pstep & flow))
  : Lemma (requires stage_rank stage >= 1 /\ check_safe_steps grants all_agg_operands stage steps)
          (ensures forall_list (fun (s, _) -> not (SDerive? s)) steps)
          (decreases steps) =
  let rec go (st: safe_stage) (xs: list (pstep & flow))
    : Lemma (requires stage_rank st >= 1 /\ check_safe_steps grants all_agg_operands st xs)
            (ensures forall_list (fun (s, _) -> not (SDerive? s)) xs)
            (decreases xs) =
    match xs with
    | [] -> ()
    | (step, pf) :: rest ->
        (match check_safe_step grants all_agg_operands pf st step with
         | OSome next ->
             safe_aggregate_stage_monotone grants all_agg_operands pf st step;
             go next rest)
  in
  go stage steps

let rec collect_lin_pairs (fl: flow) (pairs: list (string & string))
  : Tot (opt (list (string & lin))) (decreases pairs) =
  match pairs with
  | [] -> OSome []
  | (src, out_n) :: rest ->
      (match lin_of fl src, collect_lin_pairs fl rest with
       | OSome l, OSome rs -> OSome ((out_n, l) :: rs)
       | _, _ -> ONone)

let rec collect_key_cols (fl: flow) (keys: list string)
  : Tot (opt (list (string & lin))) (decreases keys) =
  match keys with
  | [] -> OSome []
  | k :: rest ->
      (match lin_of fl k, collect_key_cols fl rest with
       | OSome l, OSome rs -> OSome ((k, l) :: rs)
       | _, _ -> ONone)

let as_key_cols (l: lin) : list col_ref =
  append_list l.l_raw l.l_picked

let rec union_key_cols (cols: list (string & lin)) : Tot (list col_ref) (decreases cols) =
  match cols with
  | [] -> []
  | (_, l) :: rest -> append_list (as_key_cols l) (union_key_cols rest)

let rec collect_aggs (fl: flow) (group_keys: list col_ref) (aggs: list agg_spec)
  : Tot (opt (list (string & lin))) (decreases aggs) =
  match aggs with
  | [] -> OSome []
  | a :: rest ->
      (match lin_of fl a.a_of, collect_aggs fl group_keys rest with
       | OSome l, OSome rs ->
           let picked =
             match a.a_fn with
             | AMin | AMax | AMedian -> as_key_cols l
             | ASum | AMean -> filter_list (fun c -> mem_eq c group_keys) (as_key_cols l)
             | ACount | AFirst | ALast -> []
           in
           let out_l = {
             l_raw = [];
             l_agg = append_list l.l_raw (append_list l.l_agg l.l_tested);
             l_picked = picked;
             l_tested = [];
             l_exact = ONone;
           } in
           OSome ((a.a_name, out_l) :: rs)
       | _, _ -> ONone)

let rec collect_union_cols (cols: list (string & lin)) (other: flow)
  : Tot (opt (list (string & lin))) (decreases cols) =
  match cols with
  | [] -> OSome []
  | (n, l) :: rest ->
      (match lin_of other n, collect_union_cols rest other with
       | OSome r, OSome rs -> OSome ((n, join_lin l r) :: rs)
       | _, _ -> ONone)

let join_rest (a b: opt lin) : opt lin =
  match a, b with
  | OSome x, OSome y -> OSome (join_lin x y)
  | OSome _, ONone -> a
  | ONone, _ -> b

/// Exact model of `Policy.advance` (`Policy.fs` L636-740).
let advance_flow (fl: flow) (step: pstep) : opt flow =
  match step with
  | SFilter reads ->
      (match lin_of_all fl reads with
       | OSome _ -> OSome fl
       | ONone -> ONone)
  | SSort keys ->
      (match lin_of_all fl keys with
       | OSome _ -> OSome fl
       | ONone -> ONone)
  | SLimit _ -> OSome fl
  | SProject pairs ->
      (match collect_lin_pairs fl pairs with
       | OSome cols -> OSome { fl with f_cols = cols; f_rest = ONone }
       | ONone -> ONone)
  | SDerive out_name reads ->
      (match lin_of_all fl reads with
       | OSome l -> OSome { fl with f_cols = assoc_upsert out_name l fl.f_cols }
       | ONone -> ONone)
  | SGroupBy keys aggs ->
      (match collect_key_cols fl keys with
       | OSome key_cols ->
           let gk = union_key_cols key_cols in
           (match collect_aggs fl gk aggs with
            | OSome agg_cols ->
                OSome {
                  f_cols = append_list key_cols agg_cols;
                  f_rest = ONone;
                  f_keys = gk;
                }
            | ONone -> ONone)
       | ONone -> ONone)
  | SJoin kind lkeys rkeys other ->
      (match collect_key_cols fl lkeys, collect_key_cols other rkeys with
       | OSome lk, OSome rk ->
           let keyed = append_list (union_key_cols lk) (union_key_cols rk) in
           (match kind with
            | JSemi | JAnti -> OSome { fl with f_keys = append_list fl.f_keys keyed }
            | JInner | JLeft | JRight | JOuter ->
                let left_names = map_list fst fl.f_cols in
                let right_names = map_list fst other.f_cols in
                let renamed = join_right_names left_names right_names in
                let right_paired =
                  map_list (fun (named, (_, l)) -> (named, l)) (zip_lists renamed other.f_cols)
                in
                OSome {
                  f_cols = append_list fl.f_cols right_paired;
                  f_rest = join_rest fl.f_rest other.f_rest;
                  f_keys = append_list fl.f_keys (append_list other.f_keys keyed);
                })
       | _, _ -> ONone)
  | SUnion other ->
      (match collect_union_cols fl.f_cols other with
       | OSome cols -> OSome { fl with f_cols = cols; f_keys = append_list fl.f_keys other.f_keys }
       | ONone -> ONone)
  | SOtherAnalyticOrSet -> ONone

let rec upsert_col_name (n: string) (cols: list string) : Tot (list string) (decreases cols) =
  match cols with
  | [] -> [n]
  | c :: rest -> if c = n then c :: rest else c :: upsert_col_name n rest

let step_output_cols (in_cols: list string) (step: pstep) : list string =
  match step with
  | SFilter _ | SSort _ | SLimit _ | SUnion _ -> in_cols
  | SProject pairs -> map_list snd pairs
  | SDerive out_name _ -> upsert_col_name out_name in_cols
  | SGroupBy keys aggs -> append_list keys (map_list (fun a -> a.a_name) aggs)
  | SJoin kind _ _ other ->
      (match kind with
       | JSemi | JAnti -> in_cols
       | JInner | JLeft | JRight | JOuter ->
           append_list in_cols (join_right_names in_cols (map_list fst other.f_cols)))
  | SOtherAnalyticOrSet -> in_cols

let table_flow (tname cls: string) (col_names: list string) : flow =
  {
    f_cols = map_list (fun c -> (c, raw_lin { c_table = tname; c_col = c; c_class = cls })) col_names;
    f_rest = ONone;
    f_keys = [];
  }

let rec collect_lin_pairs_keys (fl: flow) (pairs: list (string & string))
  : Lemma (requires OSome? (collect_lin_pairs fl pairs))
          (ensures map_list fst (OSome?.item (collect_lin_pairs fl pairs)) == map_list snd pairs)
          (decreases pairs) =
  match pairs with
  | [] -> ()
  | (_, _) :: rest -> collect_lin_pairs_keys fl rest

let rec collect_key_cols_keys (fl: flow) (keys: list string)
  : Lemma (requires OSome? (collect_key_cols fl keys))
          (ensures map_list fst (OSome?.item (collect_key_cols fl keys)) == keys)
          (decreases keys) =
  match keys with
  | [] -> ()
  | _ :: rest -> collect_key_cols_keys fl rest

let rec collect_aggs_keys (fl: flow) (gk: list col_ref) (aggs: list agg_spec)
  : Lemma (requires OSome? (collect_aggs fl gk aggs))
          (ensures map_list fst (OSome?.item (collect_aggs fl gk aggs)) ==
                   map_list (fun a -> a.a_name) aggs)
          (decreases aggs) =
  match aggs with
  | [] -> ()
  | _ :: rest -> collect_aggs_keys fl gk rest

let rec collect_union_cols_keys (cols: list (string & lin)) (other: flow)
  : Lemma (requires OSome? (collect_union_cols cols other))
          (ensures map_list fst (OSome?.item (collect_union_cols cols other)) == map_list fst cols)
          (decreases cols) =
  match cols with
  | [] -> ()
  | _ :: rest -> collect_union_cols_keys rest other

let rec map_fst_append (#a #b: Type0) (xs ys: list (a & b))
  : Lemma (ensures map_list fst (append_list xs ys) ==
                   append_list (map_list fst xs) (map_list fst ys))
          (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> map_fst_append rest ys

let rec map_fst_zip_first (xs: list string) (ys: list (string & lin))
  : Lemma (requires length_list xs == length_list ys)
          (ensures map_list fst (map_list (fun (named, (_, l)) -> (named, l)) (zip_lists xs ys)) == xs)
          (decreases xs) =
  match xs, ys with
  | [], [] -> ()
  | _ :: xr, _ :: yr -> map_fst_zip_first xr yr

let assoc_find_upsert_mem (out_name: string) (l: lin) (cols: list (string & lin)) (c: string)
  : Lemma (requires c = out_name \/ OSome? (assoc_find c cols))
          (ensures OSome? (assoc_find c (assoc_upsert out_name l cols))) =
  if c = out_name then assoc_find_upsert_same out_name l cols
  else assoc_find_upsert_other out_name c l cols

let rec upsert_col_name_mem (out_name: string) (cols: list string) (c: string)
  : Lemma (requires mem_eq c (upsert_col_name out_name cols))
          (ensures c = out_name \/ mem_eq c cols)
          (decreases cols) =
  match cols with
  | [] -> ()
  | x :: rest -> if x = out_name || c = x then () else upsert_col_name_mem out_name rest c

let rec forall_list_equiv (#a: eqtype) (p: a -> bool) (xs: list a)
  : Lemma (ensures forall_list p xs <==> (forall (x: a). mem_eq x xs ==> p x))
          (decreases xs) =
  match xs with
  | [] -> ()
  | _ :: rest -> forall_list_equiv p rest

let rec flow_cols_cover_iff_keys (fl: flow) (cols: list string)
  : Lemma (requires ONone? fl.f_rest)
          (ensures has_lineage fl cols <==>
                   (forall (c: string). mem_eq c cols ==> mem_eq c (map_list fst fl.f_cols)))
          (decreases cols) =
  match cols with
  | [] -> ()
  | c :: rest ->
      assoc_find_some_iff_mem_keys c fl.f_cols;
      flow_cols_cover_iff_keys fl rest

/// `join_renaming_preserves_lineage`. An `Inner`/`Left`/`Right`/`Outer` join over `join_right_names`
/// creates no duplicate names, preserves every left column's lineage, and resolves every
/// renamed right column to its exact right lineage.
let join_renaming_preserves_lineage
  (fl other: flow)
  (kind: join_kind)
  (lkeys rkeys: list string)
  : Lemma (requires (JInner? kind \/ JLeft? kind \/ JRight? kind \/ JOuter? kind) /\
                    no_repeats (map_list fst fl.f_cols) /\
                    no_repeats (map_list fst other.f_cols) /\
                    OSome? (collect_key_cols fl lkeys) /\
                    OSome? (collect_key_cols other rkeys))
          (ensures (match advance_flow fl (SJoin kind lkeys rkeys other) with
                    | ONone -> False
                    | OSome next_fl ->
                        let left_names = map_list fst fl.f_cols in
                        let right_names = map_list fst other.f_cols in
                        let renamed = join_right_names left_names right_names in
                        no_repeats (map_list fst next_fl.f_cols) /\
                        map_list fst next_fl.f_cols == append_list left_names renamed /\
                        (forall (c: string). mem_eq c left_names ==>
                           assoc_find c next_fl.f_cols == assoc_find c fl.f_cols))) =
  let left_names = map_list fst fl.f_cols in
  let right_names = map_list fst other.f_cols in
  join_right_names_properties left_names right_names;
  let renamed = join_right_names left_names right_names in
  let right_paired =
    map_list (fun (named, (_, l)) -> (named, l)) (zip_lists renamed other.f_cols)
  in
  length_map fst other.f_cols;
  map_fst_zip_first renamed other.f_cols;
  map_fst_append fl.f_cols right_paired;
  let keep_left (c: string)
    : Lemma (requires mem_eq c left_names)
            (ensures assoc_find c (append_list fl.f_cols right_paired) == assoc_find c fl.f_cols) =
    assoc_find_some_iff_mem_keys c fl.f_cols;
    assoc_find_append_left c fl.f_cols right_paired
  in
  FStar.Classical.forall_intro (FStar.Classical.move_requires keep_left)

/// `advance_preserves_lineage_totality`. Whenever `fl` covers `in_cols` (with `map_list fst fl.f_cols == in_cols`
/// when `f_rest = ONone`, or generally `has_lineage fl in_cols`) and `advance_flow fl step` succeeds,
/// `next_fl` covers every column of `step_output_cols in_cols step`.
let advance_preserves_lineage_totality
  (fl: flow)
  (in_cols: list string)
  (step: pstep)
  : Lemma (requires has_lineage fl in_cols /\
                    (SJoin? step ==> map_list fst fl.f_cols == in_cols) /\
                    (SUnion? step ==> map_list fst fl.f_cols == in_cols) /\
                    OSome? (advance_flow fl step))
          (ensures has_lineage (OSome?.item (advance_flow fl step)) (step_output_cols in_cols step)) =
  let next_fl = OSome?.item (advance_flow fl step) in
  let out_cols = step_output_cols in_cols step in
  forall_list_equiv (fun c -> OSome? (lin_of fl c)) in_cols;
  forall_list_equiv (fun c -> OSome? (lin_of next_fl c)) out_cols;
  match step with
  | SFilter _ | SSort _ | SLimit _ -> ()
  | SProject pairs ->
      collect_lin_pairs_keys fl pairs;
      flow_cols_cover_iff_keys next_fl out_cols
  | SDerive out_name _ ->
      let check_col (c: string)
        : Lemma (requires mem_eq c out_cols)
                (ensures OSome? (lin_of next_fl c)) =
        upsert_col_name_mem out_name in_cols c;
        if c = out_name then assoc_find_upsert_same out_name (OSome?.item (lin_of_all fl (SDerive?.reads step))) fl.f_cols
        else begin
          match assoc_find c fl.f_cols with
          | OSome _ -> assoc_find_upsert_other out_name c (OSome?.item (lin_of_all fl (SDerive?.reads step))) fl.f_cols
          | ONone -> ()
        end
      in
      FStar.Classical.forall_intro (FStar.Classical.move_requires check_col)
  | SGroupBy keys aggs ->
      let OSome key_cols = collect_key_cols fl keys in
      let gk = union_key_cols key_cols in
      collect_key_cols_keys fl keys;
      collect_aggs_keys fl gk aggs;
      map_fst_append key_cols (OSome?.item (collect_aggs fl gk aggs));
      flow_cols_cover_iff_keys next_fl out_cols
  | SJoin kind _ _ other ->
      (match kind with
       | JSemi | JAnti -> ()
       | JInner | JLeft | JRight | JOuter ->
           let right_names = map_list fst other.f_cols in
           let renamed = join_right_names in_cols right_names in
           let right_paired =
             map_list (fun (named, (_, l)) -> (named, l)) (zip_lists renamed other.f_cols)
           in
           (* check_col via append *)
           let check_join_col (c: string)
             : Lemma (requires mem_eq c out_cols)
                     (ensures OSome? (lin_of next_fl c)) =
             mem_append c in_cols renamed;
             if mem_eq c in_cols then begin
               match assoc_find c fl.f_cols with
               | OSome _ -> assoc_find_append_left c fl.f_cols right_paired
               | ONone -> ()
             end else begin
               length_map fst other.f_cols;
               let rec right_names_len (l r: list string)
                 : Lemma (ensures length_list (join_right_names l r) == length_list r) =
                 let tk = append_list l r in
                 let rec go (t r': list string)
                   : Lemma (ensures length_list (join_right_names_aux l t r') == length_list r')
                           (decreases r') =
                   match r' with
                   | [] -> ()
                   | nm :: rst ->
                       if mem_eq nm l then begin
                         count_hits_bound nm t 1 (length_list t + 1);
                         let ch = find_fresh_suffix nm t 1 (length_list t + 1) in
                         go (ch :: t) rst
                       end else go t rst
                 in
                 go tk r
               in
               right_names_len in_cols right_names;
               map_fst_zip_first renamed other.f_cols;
               assoc_find_some_iff_mem_keys c right_paired;
               match assoc_find c fl.f_cols with
               | OSome _ -> assoc_find_append_left c fl.f_cols right_paired
               | ONone -> assoc_find_append_right c fl.f_cols right_paired
             end
           in
           FStar.Classical.forall_intro (FStar.Classical.move_requires check_join_col))
  | SUnion other ->
      collect_union_cols_keys fl.f_cols other;
      let check_u (c: string)
        : Lemma (requires mem_eq c out_cols)
                (ensures OSome? (lin_of next_fl c)) =
        assoc_find_some_iff_mem_keys c fl.f_cols;
        assoc_find_some_iff_mem_keys c next_fl.f_cols
      in
      FStar.Classical.forall_intro (FStar.Classical.move_requires check_u)
  | SOtherAnalyticOrSet -> ()

let rec run_lineage_pipeline (fl: flow) (in_cols: list string) (steps: list pstep)
  : Tot (opt (flow & list string)) (decreases steps) =
  match steps with
  | [] -> OSome (fl, in_cols)
  | step :: rest ->
      (match advance_flow fl step with
       | ONone -> ONone
       | OSome next_fl -> run_lineage_pipeline next_fl (step_output_cols in_cols step) rest)

let flow_cols_exact_in_cols (fl: flow) (in_cols: list string) (step: pstep)
  : Lemma (requires map_list fst fl.f_cols == in_cols /\ OSome? (advance_flow fl step))
          (ensures (let next_fl = OSome?.item (advance_flow fl step) in
                    let out_cols = step_output_cols in_cols step in
                    (SProject? step ==> map_list fst next_fl.f_cols == out_cols) /\
                    (SGroupBy? step ==> map_list fst next_fl.f_cols == out_cols) /\
                    (SUnion? step ==> map_list fst next_fl.f_cols == out_cols) /\
                    ((SFilter? step \/ SSort? step \/ SLimit? step) ==>
                       map_list fst next_fl.f_cols == out_cols))) =
  match step with
  | SProject pairs -> collect_lin_pairs_keys fl pairs
  | SGroupBy keys aggs ->
      let OSome key_cols = collect_key_cols fl keys in
      let gk = union_key_cols key_cols in
      collect_key_cols_keys fl keys;
      collect_aggs_keys fl gk aggs;
      map_fst_append key_cols (OSome?.item (collect_aggs fl gk aggs))
  | SUnion other -> collect_union_cols_keys fl.f_cols other
  | _ -> ()

/// Helper for `SDerive` preserving `map_list fst` up to `upsert`.
let rec map_fst_upsert (out_name: string) (l: lin) (cols: list (string & lin))
  : Lemma (ensures map_list fst (assoc_upsert out_name l cols) ==
                   upsert_col_name out_name (map_list fst cols))
          (decreases cols) =
  match cols with
  | [] -> ()
  | (c, _) :: rest ->
      if c = out_name then begin
        let rec map_fst_replace (rs: list (string & lin))
          : Lemma (ensures map_list fst (assoc_upsert_replace out_name l rs) == map_list fst rs)
                  (decreases rs) =
          match rs with
          | [] -> ()
          | _ :: rr -> map_fst_replace rr
        in
        map_fst_replace rest
      end else map_fst_upsert out_name l rest

let rec pipeline_lineage_total_aux (fl: flow) (in_cols: list string) (steps: list pstep)
  : Lemma (requires has_lineage fl in_cols /\
                    map_list fst fl.f_cols == in_cols /\
                    OSome? (run_lineage_pipeline fl in_cols steps))
          (ensures (let OSome (end_fl, end_cols) = run_lineage_pipeline fl in_cols steps in
                    has_lineage end_fl end_cols /\ map_list fst end_fl.f_cols == end_cols))
          (decreases steps) =
  match steps with
  | [] -> ()
  | step :: rest ->
      let OSome next_fl = advance_flow fl step in
      let next_cols = step_output_cols in_cols step in
      advance_preserves_lineage_totality fl in_cols step;
      (match step with
       | SFilter _ | SSort _ | SLimit _ -> ()
       | SProject pairs -> collect_lin_pairs_keys fl pairs
       | SDerive out_name _ -> map_fst_upsert out_name (OSome?.item (lin_of_all fl (SDerive?.reads step))) fl.f_cols
       | SGroupBy keys aggs ->
           let OSome key_cols = collect_key_cols fl keys in
           let gk = union_key_cols key_cols in
           collect_key_cols_keys fl keys;
           collect_aggs_keys fl gk aggs;
           map_fst_append key_cols (OSome?.item (collect_aggs fl gk aggs))
       | SUnion other -> collect_union_cols_keys fl.f_cols other
       | SJoin kind _ _ other ->
           (match kind with
            | JSemi | JAnti -> ()
            | JInner | JLeft | JRight | JOuter ->
                let right_names = map_list fst other.f_cols in
                let renamed = join_right_names in_cols right_names in
                let right_paired =
                  map_list (fun (named, (_, l)) -> (named, l)) (zip_lists renamed other.f_cols)
                in
                let tk = append_list in_cols right_names in
                let rec rlen (t r': list string)
                  : Lemma (ensures length_list (join_right_names_aux in_cols t r') == length_list r')
                          (decreases r') =
                  match r' with
                  | [] -> ()
                  | nm :: rst ->
                      if mem_eq nm in_cols then begin
                        count_hits_bound nm t 1 (length_list t + 1);
                        rlen (find_fresh_suffix nm t 1 (length_list t + 1) :: t) rst
                      end else rlen t rst
                in
                rlen tk right_names;
                length_map fst other.f_cols;
                map_fst_zip_first renamed other.f_cols;
                map_fst_append fl.f_cols right_paired)
       | SOtherAnalyticOrSet -> ());
      pipeline_lineage_total_aux next_fl next_cols rest

/// `pipeline_lineage_total`. Starting from `table_flow tname cls cols`, every admitted
/// pipeline guarantees that EVERY column in the final output schema has a defined lineage
/// entry via `lin_of` (`has_lineage end_fl end_cols = true`).
let pipeline_lineage_total (tname cls: string) (cols: list string) (steps: list pstep)
  : Lemma (requires OSome? (run_lineage_pipeline (table_flow tname cls cols) cols steps))
          (ensures (let OSome (end_fl, end_cols) =
                      run_lineage_pipeline (table_flow tname cls cols) cols steps in
                    has_lineage end_fl end_cols = true /\
                    map_list fst end_fl.f_cols == end_cols)) =
  let start_fl = table_flow tname cls cols in
  let rec start_map_fst (xs: list string)
    : Lemma (ensures map_list fst (map_list (fun c -> (c, raw_lin { c_table = tname; c_col = c; c_class = cls })) xs) == xs)
            (decreases xs) =
    match xs with
    | [] -> ()
    | _ :: rest -> start_map_fst rest
  in
  start_map_fst cols;
  let rec start_has_lin (all_xs xs: list string)
    : Lemma (requires forall (c: string). mem_eq c xs ==> mem_eq c all_xs)
            (ensures has_lineage (table_flow tname cls all_xs) xs)
            (decreases xs) =
    match xs with
    | [] -> ()
    | c :: rest ->
        let fl = table_flow tname cls all_xs in
        start_map_fst all_xs;
        assoc_find_some_iff_mem_keys c fl.f_cols;
        start_has_lin all_xs rest
  in
  start_has_lin cols cols;
  pipeline_lineage_total_aux start_fl cols steps

#pop-options
