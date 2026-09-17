# Non-test command exit-evidence admission

Round757 local evidence, 2026-09-17 UTC.

**repository/local contract passed; live production acceptance pending**

## Reproduced defect

Before this repair, DotnetTool admitted restore/build results and required format/lint
results by the status-only CommandResult.IsSuccess property. An adapter returning
Succeeded with a missing or nonzero exit could therefore pass ValidationSummary.
For format, it also allowed the later lint command to run instead of stopping at the
first unconfirmed gate. TestAsync already has its separate, stricter test admission;
this round does not modify that parser, test discovery or accumulator contract.

The frozen fixture exercises the actual public direct and durable DotnetTool APIs,
then places their returned observations in ValidationSummary. It reproduces this
boundary defect using deterministic adapter responses, not a claim that the standard
production shell is currently emitting contradictory results. No physical dotnet
process, external provider or SQL action journal runs inside the new fixture.

## Repair and evidence preservation

One private AdmitNonTestResult helper is applied to default/configured restore and
build, and to each configured format/lint result before storing it or deciding whether
to dispatch the next gate. It rejects only status Succeeded without an observed zero
exit. Existing non-success statuses are never promoted, regardless of exit code.

Rejected observations are new CommandResult objects with Failed status and a fixed,
construction-time-bounded diagnostic. The backend-owned receipt is not modified.
The original nullable exit, file name, arguments, stdout, duration and optional test
counters remain diagnostic evidence; no successful process exit is invented. Existing
stderr is appended through BoundedTextBuffer, avoiding a full concatenated copy and
limiting the additional diagnostic even at a one-character configured budget. At tiny
budgets the diagnostic text can truncate; failed status remains authoritative.

Ordinary confirmed-zero success and existing non-success observations retain their
previous evidence. Required gates still execute in order, once per admitted call, and
stop at the first non-success. Exceptions and cancellation from dispatch propagate
unchanged. The recording fixture checks exact arguments, working directory, dispatch
counts, workspace fingerprint/context/action keys and handler/replay classifications.
Restore/build remain VerifyThenRetry; format/lint remain Never. Repeated public calls
check stable requests and idempotent admission; they are not a live durable replay or
physical exactly-once test.

No public API, retry, configuration, dependency, workflow, parser, test-summary,
project discovery, aggregation, process execution or shared IsSuccess change is made.
Handler identity remains dotnet-tool-command/v3. This is not a global immutability
change: accepted success and pre-existing non-success results still have the existing
return-ownership behavior. Concurrent mutation during property reads, arbitrary custom
IDotnetTool implementations, authenticated process receipts, post-return mutation and
live provider correctness are outside this repair. Test summaries remain unauthenticated.

Replay is unchanged:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Frozen regression

The same 17050-byte fixture was used for RED and GREEN:

- 36 contradictions: six routes x direct/durable x missing, positive, negative exit.
- 12 healthy confirmed-zero controls, including both named gates in order.
- 60 pre-existing failure controls across Failed, TimedOut, Cancelled, Rejected and
  Skipped, including missing, zero and nonzero exit evidence.
- 24 diagnostic-budget cases: six routes x direct/durable x 1/128-character limits,
  with later options mutation proving the construction-time limit is retained.
- 12 repeat-admission cases proving raw receipts and diagnostics are not rewritten
  or accumulated, with stable durable request identities.
- 24 unchanged dispatch-exception/cancellation controls.

Total168. The fixture reuses the existing coding-agent-dotnet-durability-tests TEMP
parent; each case creates only its owned generated leaf and optional codingagent.json.
Cleanup checks its resolved direct-child path and reparse-point status, then deletes
only that known file and the empty directory non-recursively. It does not touch user
projects. No new helper, raw-log, TRX, archive, cache, toolchain or output root was added.

The initial fixture-authoring build failed CS1503 because WorkspaceGeneration was
supplied as an int rather than Guid?. This was corrected before any test executed,
while production source was still pristine. Its stdout was 2705 bytes, stderr0,
SHA256 beabe0436159d827c62cef38103d3a40a863a6db3c9d241f29e22bc1aeae8129,
13:11:32.587990-13:11:55.877300 UTC. It is not counted as a behavioral RED run.
After the correction the fixture compiled without warnings/errors and was unchanged
through RED, repair, GREEN and expanded regression. RED was96 passed/72 failed;
GREEN was168 passed/0 failed/0 skipped. There was no test weakening after RED.

## Baseline and content identities

Branch: codex/sql-fixture-cleanup-reliability.
Baseline HEAD: 3dc00b9796a42b0f6c975b795ff1d7c66bf102c6.
The inherited156-entry manifest matched at entry. Only the expected DotnetTool source
entry changes; the remaining155 entries matched after repair. The three inherited
protected untracked files were not edited, staged, published, moved or deleted.

- Production: F:\kakou\src\CodingAgent.Infrastructure\Tools\DotnetTool.cs
  - Before: d5850a6dc99a040d84f0c7c25b5d5bffeb1f74023c11d365a6373723c8ab3b3f
  - After: 396e6b4a516aa2beada95a01557bd176ba723681e62b0f08bedf7c0c58a30e20
- Fixture: F:\kakou\tests\CodingAgent.UnitTests\DotnetNonTestExitAdmissionTests.cs
  - SHA256: cbb589b690844cec46c78b58e4ab594338098ecafcf519a6db17df5ff20be4d4
- This evidence: F:\kakou\docs\dotnet-non-test-exit-admission.md

## Local execution receipts

All times below are UTC on 2026-09-17. These are selected local runs, not a full-suite
or live production acceptance claim. Expanded runs preserve every prior selected test
identity, not merely the total test count.

| Run | Start UTC | End UTC | Exit | Passed/failed/skipped or build result |
|---|---|---|---:|---|
| Pristine Unit build | 13:14:36.217917 | 13:14:44.737762 | 0 | 0 warnings/errors |
| Frozen RED168 | 13:14:44.737762 | 13:14:48.894985 | 1 | 96/72/0 |
| Repaired Unit build | 13:16:05.497017 | 13:16:18.104498 | 0 | 0 warnings/errors |
| Repaired Integration build | 13:16:18.104498 | 13:16:43.736059 | 0 | 0 warnings/errors |
| Same GREEN168 | 13:16:43.736059 | 13:16:47.211540 | 0 | 168/0/0 |
| Focused Dotnet694 | 13:16:47.211540 | 13:16:51.253107 | 0 | 694/0/0 |
| Selected Unit9563 | 13:17:47.912930 | 13:18:29.289211 | 0 | 9563/0/0 |
| Selected Integration1085 | 13:18:29.296778 | 13:19:15.535010 | 0 | 1085/0/0 |

| Run | stdout bytes | stderr bytes | stdout SHA256 |
|---|---:|---:|---|
| Pristine Unit build | 2437 | 0 | ac415791549c48d733f9dca3f26d476bf0b35835d520cb3716f5db23233b70b3 |
| Frozen RED168 | 100289 | 14658 | 663ed56293602b7305b4f4e2246e3846e1e9a8ea03715eec936e84aa98aa7732 |
| Repaired Unit build | 2437 | 0 | 98af9b25d6afd37d34d31a8ea6571230bca7dc8e9ed27f66e282fa467056cae2 |
| Repaired Integration build | 3734 | 0 | 1419cf0d0e8efd2b999e48a5316ee2ca87ca2e13ca3980ab1c917777c847008b |
| Same GREEN168 | 31590 | 0 | 4cf5bb104240d0b03980cd893e19a3385b33af6b540656e69c447e17b544a962 |
| Focused Dotnet694 | 124971 | 0 | c3e73c8f1c4fa3ca6dba84523d9af5c820212318be3d58769c25fee73c4b524b |
| Selected Unit9563 | 1706627 | 0 | 2c836d5026876d9e4d1654ff83d0d453fdae8d84827ba5f216960ad8cb726764 |
| Selected Integration1085 | 291715 | 0 | 8e03435894b3b4a7320fa2a86d4905df940c5b55d4fdca00f659772ed4db9051 |

RED stderr SHA256: f6d6c066319252cbe1aa2c21687b3f0f43d939b6bdf4fc37f162beb89881cbc1.
All other runs in this table had empty stderr.

Sorted unique console case names are UTF8/LF with no final LF before hashing:

| Identity set | Count | SHA256 |
|---|---:|---|
| RED/GREEN fixture | 168 | 9a042eda0f08aaa540f507eb5358eb4ff5b3127c9cb7dbd0247b2a52c43efef1 |
| Focused Dotnet | 694 | fc2ab0f147f2bb80222de3c9110a09b8c9c40679854444dc19cd39705046fc0e |
| Expanded selected Unit | 9563 | 7e485dd5fc9ab6f9e1a611a539e925ba6a161bc49213b0ff408a826ad28ffc65 |
| Preserved previous Unit | 9395 | 177c155461d94bce0b5a9a93436c83d5b2ae31dadd58574a57061c47a6122f34 |
| Selected/preserved Integration | 1085 | 90d2e4ea6a2447e946e4a6be8658b8a2fafaa3b1a7a881e79bc473b26aad7ebf |
| Selected union | 10648 | b2b72c8231a91c156da393a1ebab5b88632fcee59038cf7ed282c1c05517756e |

The selected union is10480 preserved prior cases plus168 newly authored cases.
RED/GREEN and focused runs overlap that union and are not added again. No additional
existing cases were newly selected. For Unit, exclude only the new
CodingAgent.UnitTests.DotnetNonTestExitAdmissionTests. prefix from observed names and
verify the remaining9395-name hash against Round756. Integration preserves all1085
identities. Counts, zero failures/skips, uniqueness and hashes were checked in memory.

### Reproduction without expanding local retention

Use inline Python launched through PowerShell, not dotnet from a Node child environment.
Read the existing data-only metadata at:
F:\kakou-agent-generated-archive-20260902\organization-reports\round700-process-environment-bounds-20260915

Copy os.environ and overlay the explicitEnvironment in
NUGET-AUDIT-CACHED-ASSETS-FINAL.json. Reuse its dotnet executable and existing
SDK/cache/TEMP/artifact paths. Never execute a sealed helper. Build the UnitTests and
IntegrationTests project files in Release with --no-restore -m:1
-p:UseSharedCompilation=false. Test with -c Release --no-build --no-restore
--logger console;verbosity=normal and the following frozen selector:

```text
FullyQualifiedName~CodingAgent.UnitTests.DotnetNonTestExitAdmissionTests
```

Frozen selector SHA256: cd3d3d2d293feb9a819fd1b85a41996562d8c7c3e6f05822337382dde851ffa2.
Focused selector: FullyQualifiedName~CodingAgent.UnitTests.Dotnet
Focused selector SHA256: 2e9f3b4aa1baff09f5a27fadfc25c4d93ba31e55c98963690131fe4dac056f8a.

The expanded Unit and Integration selectors are EXACTLY unchanged from the three
text selector fences in F:\kakou\docs\dotnet-test-failure-ownership.md:
select its second and third fences containing FullyQualifiedName~, respectively.
Do not use the Replay fence as a test filter. Verify these UTF8 hashes before running:

- Unit filter: 0484b31f95bbb65109823ac1cc0e29ca59a901e0a56a33ed44f8928dcda76b1e
- Integration filter: 4b917b1e1485f65d07a39615c8354103287817f9649d53276dcd0a3226a6166c

That committed document is included in the unchanged manifest. Console case parsing
removes CR, then matches ^  (Passed|Failed|Skipped) (.+?) \[[^\n]*\]$ in multiline
mode. The total/identity checks above prevent silently replacing these regressions
with an easier subset. DurableCommandExecutorTests remains ReceiptStructure_-only;
all inherited denied work scopes remain closed. Historical Windows TLS/OTLP or other
unselected issues are not declared resolved by these selected green runs.

## NuGet audit and source Gates

The existing direct AND transitive vulnerability audit was run with --no-restore:
13:16:59.825441-13:17:04.700710 UTC, exit0,23 projects,0 reported vulnerable entries.
All23 cached project.assets.json hashes matched the baseline before and after.
stdout5609 bytes, stderr0, SHA256
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Feed freshness was not independently attested; this is cached vulnerability evidence.
NuGetAudit=true, mode=all, level=low, warnings-as-errors, locked restore, trusted
signers and all existing fail-closed supply-chain policy remain unchanged.

Nine source Gates ran13:17:04.700710-13:17:07.020994 UTC, all exit0:

1. Repository text hygiene (1744 files at the source-only stage).
2. Deterministic SDK/frontend/base-image identity.
3. NuGet restore boundary (23 projects/23 lock files).
4. Production-validation Bash shell contract.
5. Release Bash shell contract.
6. Replay preflight production contract.
7. Release pushed-digest production gate.
8. Kubernetes production security/deployment contract.
9. Protected Azure verifier runtime contract.

Commands come from existing STATIC-GATES-FINAL.json data, with Python -B -W error
-X utf8 followed by each unchanged script/arguments. Completed-document Gates are also required
before staging; their exact execution receipts remain in the turn evidence. These source contract checks are not live
Kubernetes/Azure, registry, signing or OIDC acceptance.

## Primary-source scope

The official dotnet/docs dotnet-format documentation states that --verify-no-changes
returns nonzero when formatting would be required. This is upstream exit semantics,
not proof of adapter correctness; the local fail-closed evidence rule is established
by the frozen public-path regression above.

Source retrieval: https://raw.githubusercontent.com/dotnet/docs/main/docs/core/tools/dotnet-format.md
Read13:07:06.723548-13:07:07.244310 UTC, HTTPS200,7198 bytes,
SHA256 1e765213655856127afbd95595a4967e4369888b4f41fed54c409e39a9c51421.
Verified TLS, redirects refused,25-second timeout,2MiB maximum, memory-only. This is
an observed moving-main snapshot, not a latest-version or installed-runtime assertion.
The web tool returned no useful body; the primary document was then read with bounded
verified HTTPS. No source copy or package was added to the repository.

## Acceptance and retention boundary

This document records local pre-publication evidence. A normal scoped commit/push and
independent remote-ref check follow; only a bounded observation of the resulting exact
SHA is allowed. Prior Round756 and older CI observations are CLOSED and not repolled.
Do not carry an earlier billing annotation forward as proof about a new commit.

No GitHub account setting, runner payment, OIDC identity, SQL fixture environment,
Sigstore/GHCR provider or live Kubernetes/Azure deployment was accepted by these tests.
The broader goal stays ACTIVE; selected local success is not completion of production
acceptance. The user's archive limit remains10,000,000,000 decimal bytes. Archive
scan/cleanup is still denied, no workaround or retry was attempted, and actual archive
size/compliance remains UNATTESTED. GitHub-only local-retention completion is not
claimed; neither the active checkout nor .git was removed. User/CRM files are untouched.

**repository/local contract passed; live production acceptance pending**
