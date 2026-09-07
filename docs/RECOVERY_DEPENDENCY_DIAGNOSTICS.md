# Recovery dependency rejection diagnostics

Updated: 2026-09-07 (round471).

The round470 account below is historical. Round471 subsequently reviews the exact
Linux producer graph using the actual hosted fingerprints; see
`RECOVERY_DEPENDENCY_PRODUCER_CONTRACT.md`. The diagnostic behavior, schema and
bounds remain unchanged. Its expected graph digest follows that single reviewed
profile; successful manifest hashes/byte counts reflect the new fixture bytes.

## Actual failure and bounded scope

Hosted production-ci run 34109279294, validation job 101701490726, passed
whole-solution formatting, Release build and event-archive restore isolation.
The isolated LLM token reservation recovery publish then failed the reviewed
target-graph hash check. The retained run artifact did not contain its dependency
manifest. The actual local Windows build manifest still equals the reviewed
fixture as parsed JSON. This does not establish the Linux graph or its cause.

Do not replace the reviewed fixture/hash to admit an unobserved graph, discard
metadata checks, or treat successful dotnet publish as artifact acceptance.
This revision improves the existing rejection diagnostic only. It does not fix
or accept the hosted recovery artifact, create a new acceptance checker, upload
binaries, authorize apply, change permissions, or dispatch a release.

## Diagnostic contract

After all existing graph closure, metadata shape, edge reachability, asset path,
collision and exact published-file mapping checks, an unexpected graph SHA256
still raises the original ValidationError. Its original error prefix is retained;
` diagnostic=` introduces deterministic, single-line JSON:

- Schema `coding-agent-recovery-dependency-drift/v1`.
- `expectedGraphSha256` and `observedGraphSha256` use the existing canonical
  JSON SHA256 function; the reviewed expected digest is unchanged.
- `detail=assets` lists sorted reviewed library identities with whole-node hashes,
  and sorted reviewed output DLL paths with whole-asset metadata hashes.
- `fields` includes hashes only for present known fields: `assemblyVersion`,
  `fileVersion`, `locale`, `rid`, `assetType`. Unknown keys and raw values are not
  output, including nested/non-string data, URLs and control characters.
- Labels come from reviewed constants, not raw input paths or metadata keys.
  A changed input TFM segment is reflected in its node hash, not logged.
- The JSON byte budget is 32 KiB. Excess detailed output falls back to
  `detail=summary`, schema and the two graph digests; rejection is unchanged.

These fingerprints are diagnostic evidence, not signatures or proof of origin.
A digest is not encryption; avoid putting secrets in dependency manifests.
Earlier structural rejection remains earlier. Valid inputs do not invoke the
helper and produce the unchanged report. Rejected inputs create no success report
and neither input files nor the existing exclusive report writer are changed.
Library metadata hashes, dependency locks, package audit and Replay are unchanged.

## Regression evidence and next action

The 27 added cases initially had 22 missing-diagnostic failures and 5 passes.
All 27 now pass. They exercise exact fingerprints, order independence, unknown
keys, hostile/non-string and 300 KB values, reviewed-only labels, a 512-byte test
budget fallback, edge drift, earlier rejections and unchanged valid reports.
The successful fixture report hash is identical before and after the change.

Combined recovery artifact/publication regression: 79 cases, 78 passed and one
existing symbolic-link skip (not a pass). Python workflow contracts: 188 cases,
184 passed and four existing symbolic-link skips. The existing workflow discovery
includes the new test module; no workflow change or CI skip was introduced.
See REPOSITORY_STATUS.md for overall test failures and acceptance limitations.

After source push, inspect the actual hosted error and compare node/asset/field
fingerprints with the reviewed graph before choosing a root-cause repair. Do not
infer missing metadata values from hashes alone or replace a digest blindly.
Code scanning remains disabled for this private repository and CodeQL acceptance
is independently unresolved; no feature, visibility or scanning bypass is added.

**repository/local contract NOT passed; live production acceptance pending**
