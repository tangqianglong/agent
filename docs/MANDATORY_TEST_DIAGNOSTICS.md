# Mandatory solution-test diagnostics

The mandatory SQL-enabled solution test step must remain unfiltered and fail the
job when tests fail. Console totals alone cannot establish individual new-case
results. The step now also records default-named TRX files; no fixed LogFileName
is shared between test projects. The locked Microsoft.NET.Test.Sdk 17.14.1 logger
reserves default result names with CreateNew and selects another name on a clash.
This is not a claim about the latest VSTest version.

## Recording and payload-minimized export

- The two current test assemblies produce raw files in the dedicated ephemeral
  `artifacts/mandatory-sql-tests/raw` directory on the hosted runner. Raw TRX is
  **not uploaded**. Existing protected, separately scoped artifact flows are unchanged.
- After either success or failure of the mandatory test step, the standard-library
  exporter reads exactly one result file per expected assembly and projects only
  source run coordinates, raw-input SHA256/length, assembly, run outcome, computed
  counts, test/execution GUIDs, namespace/class/method identifiers and outcomes.
- Theory display names/arguments, storage/codeBase paths, machine names, timestamps,
  exception messages, output, attachments and arbitrary XML fields are not projected.
  This minimizes known private fixture channels; it is not a secret scanner or a
  boundary against malicious repository code placing secrets in identifier fields.
- Every result is retained, including repeated test IDs with distinct executions.
  Skips remain NotExecuted. They are counted from results because the current
  xUnit/VSTest logger does not increment its notExecuted summary counter for skips.
  Raw counters for total/executed/passed/failed must agree with actual results.
- Missing/extra assemblies, unresolved/duplicate definitions, duplicate execution
  IDs, unknown outcomes, inconsistent counts, zero cases, malformed XML, declarations,
  non-UTF8 encoding, links/reparse points and exceeded input bounds fail export.
  Aborted/unsupported TRX shapes do not generate a misleading success report.
- The limits are two files, 64 MiB per file, 100,000 results/definitions per file,
  one million XML elements and 32 nesting levels. Reads use runner-owned directories;
  the checks do not promise hostile concurrent filesystem or immutable custody safety.
- Report creation is exclusive. Only successful export authorizes upload of the
  single `report.json`, with a source-SHA/run-ID/attempt artifact name, pinned upload
  action, missing-file error, no hidden files, no overwrite and 14-day retention.

## Interpretation and boundaries

Exporter exit zero means diagnostics were projected, **not** that tests passed.
A failing test step stays failed; no retry, filter, continue-on-error or alternative
acceptance route was introduced. The report explicitly says diagnostic-only.
Run coordinates are supplied by the workflow, not a signature; the raw-input digest
is not proof of source authenticity or production acceptance. Method identifiers
and opaque test IDs allow per-case outcome tracking without rendering argument values.

A local run with a SQL-free filter checks recording/projection mechanics only.
Actual hosted mandatory SQL, Linux and other live acceptance must still be observed
for the exact commit/run/attempt. This report is not an attestation, checkpoint
checker, release authority or substitute for the existing production Gates.
Replay, runtime, SQL, security permissions, dependency locks and audits are unchanged.

repository/local contract NOT passed; live production acceptance pending
