# Tabular trace case

One DAX measure on Analysis Services Tabular, traced on the real engine, rewritten, and checked.
Everything runs in GitHub Actions on a hosted Windows runner, on public data, and the run commits what it
found to `evidence/<commit sha>/`.

## The case

The model is written for this case: a subset of Contoso V2 (Sales, Customer, Product, Store, Date),
restored from SQLBI's ready-to-use backup and processed from SQL Server. The rule is ours too: on any
order line of five units or more, one unit is free.

| Measure | DAX |
|---|---|
| `Promo Sales (original)` | `SUMX ( Sales, Sales[Net Price] * IF ( Sales[Quantity] >= 5, Sales[Quantity] - 1, Sales[Quantity] ) )` |
| `Promo Sales (rewritten)` | `[Sales Amount] - CALCULATE ( SUM ( Sales[Net Price] ), KEEPFILTERS ( Sales[Quantity] >= 5 ) )` |
| `Promo Sales (rejected)` | the rewrite without `KEEPFILTERS`, kept on purpose to prove the gate |

The IF inside the iterator cannot be evaluated by the storage engine: the server trace shows a
`CallbackDataID` in the xmSQL of the scan. The rewrite asks for two plain aggregations instead.

A second, smaller finding sits in the model itself: `model/before.tmsl.json` carries a text line
identifier and an order key with its attribute hierarchy; `model/after.tmsl.json` drops the first and
sets `isAvailableInMdx: false` on the second. The VPAX files show the difference.

## What the workflow does

`.github/workflows/case.yml`, on `windows-2022`:

1. Installs SQL Server 2022 Developer (database engine and Analysis Services in Tabular mode, instance
   `QIS`) with Chocolatey, the way `DbDataSync/DbDataKit` installs Analysis Services in its CI.
2. Downloads `bak-ContosoV2-10M.7z` (or `1M`) from the `ready-to-use-data` release of
   `sql-bi/Contoso-Data-Generator-V2-Data`, checks its SHA-256 against `data/sources.json`, restores it.
3. Deploys `model/before.tmsl.json`, processes it, extracts a VPAX with DAX Studio `dscmd`; then the same
   for `model/after.tmsl.json`. Counts the rows of each table in the engine and in SQL Server.
4. Runs each version of the measure in four filter contexts (`queries/contexts/`) and computes the
   expected values in SQL Server from the source rows (`sql/expected/`), without DAX.
5. Runs DAX Studio 3.6.2 `dscmd benchmark` (5 cold, 5 warm, order of the versions alternated) and keeps
   only its counts: storage engine queries, cache matches, rows. See "No timings" below.
6. Traces the query of each version on the server (Extended Events: `QueryEnd`, `VertiPaqSEQueryEnd`,
   `VertiPaqSEQueryCacheMatch`, `DAXQueryPlan`) and writes the xmSQL, the logical and physical plans and
   the counts. A trace without storage engine events or without plans fails the run as an invalid
   collection; it never produces zeros.
7. Applies the gate (`gate/rules.json`, written before the run) and commits the evidence.

`tool/TraceCase` is the small .NET Framework program the workflow uses for TMSL, DAX, SQL and the trace.

## The gate

A version passes only if its traced query has no `CallbackDataID`, stays within the storage engine query
and materialization budgets of `gate/rules.json`, and returns the same values as SQL Server in every
context, compared exactly (currency on both sides, four decimals), row by row on a sorted key. The
workflow expects the original and the rejected version to be refused and the rewrite to be accepted, and
fails otherwise. The rejected version's unfiltered trace has the same two storage engine queries and no
`CallbackDataID`, and it equals SQL Server everywhere except where a report filters Quantity: that is what
the combination context is for. A context folder missing from the evidence counts as a mismatch.

These rules are written for this measure. A general gate would compare plans rather than ban every
callback. The materialization figure (`se_rows_materialized`) is the sum of the engine's own estimates,
the first number of `Estimated size` in each xmSQL; the physical plan holds the actual record counts.

## Evidence

The evidence of the reference run (10M backup, run 47707729712) is in
[`evidence/3962bb5d1494b83306cdeb5f873592f71331e156/`](evidence/3962bb5d1494b83306cdeb5f873592f71331e156/). Each run that commits writes its own folder:

`evidence/<sha>/`:

- `manifest.json`: commit, run, runner image, Analysis Services version read from the server, DAX Studio
  version, data archive and SHA-256, rows counted on both sides, context parameters
- `results/<context>/`: `original.csv`, `rewritten.csv`, `rejected.csv`, `expected.csv`
- `trace/<version>/`: `xmsql.txt`, `plan_logical.txt`, `plan_physical.txt`, `summary.json`
- `benchmark/`: `dscmd benchmark` counts, one file per pass and version
- `vpax/`: `before.vpax`, `after.vpax` and their column sizes as CSV
- `checks/`: `equivalence.json`, `gate.json`

## No timings

The license of SQL Server Developer edition asks for Microsoft's written approval before the results of a
benchmark of the software are disclosed. This repository publishes no duration in the evidence
and makes no claim about speed. What it records is how this engine behaved on this run: the xmSQL, the
plans, the storage engine query and cache counts, the VPAX sizes and the results. The workflow deletes the
raw benchmark files on the runner, so a fork does not show times either; to read them, run the queries of
`queries/contexts/` in DAX Studio against your own server.

## Run it

Fork, then Actions, "Tabular case", "Run workflow". `dataset` picks the 10M or the 1M backup;
`commit_evidence` commits `evidence/<sha>/` to your fork.

## Scope

This establishes how this model, these queries and this engine behave on a hosted runner. It says nothing
about another model or about capacity; that needs a test on a representative load.

The callback mechanism is documented by SQLBI (docs.sqlbi.com, "xmSQL code in VertiPaq", Callbacks).
This repository adds one run, its checks and its reading.

Code under the MIT license. Contoso V2 data: MIT, SQLBI. SQL Server, Analysis Services and DAX Studio are
installed at run time under their own licenses and are not distributed here.
