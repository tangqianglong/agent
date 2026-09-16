# Mandatory plain-text prompt materialization bounds

## Status and scope

Round 722, 2026-09-16. Baseline: 52d31ee7367d3b7a30d8788feecd3d4aab792a21.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.
The previous turn made verified progress by publishing the file-fragment fix. This round
extends resource checks to ordinary agents' mandatory plain-text metadata and feedback;
it does not replace 720's ownership snapshots or 721's optional-file contracts.

## Reproduced production-path gap

Planner requirement/index summary, Reviewer task metadata, legacy Developer task metadata
and validation feedback, and PatchJudge task metadata/feedback were copied into a prompt
before the final whole-prompt check. List fields also used string.Join before checking the
result. Thus rejecting a large required field could still allocate a large builder chunk
or joined temporary. This uses real public agent entry points with pre-owned ordinary
input, not an authorization bypass or a malicious trusted callback.

The frozen fixture covers 26 role/field combinations with ASCII and CJK inputs, producing
52 oversized-field probes. Each input has 4,194,304 characters. Eight joined-field paths
are additionally tested with both character sets: 4096 references to a pre-owned
1024-character value, where an individual value fits but the aggregate does not. All 68
allocation probes failed on pristine source; retained output samples include 8,412,096 and
25,201,744 incremental managed bytes. All now satisfy the unchanged 524,288-byte ceiling.
This is a tested ceiling, NOT an exact new allocation measurement, process RSS bound,
throughput benchmark or bound on input/index creation and other threads.

## Repair and preserved behavior

AgentPromptBudget adds two required-text append operations:

- AppendRequiredLine measures immutable fragments plus Environment.NewLine against the
  captured whole-prompt cap before copying anything. Lengths are UTF-16 code units, with
  long arithmetic for cumulative checks and the existing min-one cap interpretation.
  Null string fragments remain empty, matching prior interpolation/AppendLine behavior.
- AppendRequiredJoinedLine consumes a list once, checks prefix/separator/value additions
  before each copy, and appends the newline through the same required-line check. It does
  not create a joined temporary or perform a second enumeration. A late join failure may
  leave a partial line within the cap; the exception aborts the invocation and that prompt
  is never dispatched. This is not the all-or-nothing optional-block API from 721.

Call sites are Planner's requirement/summary prefix, Reviewer's task prefix, legacy
Developer's task prefix and nonblank validation feedback, and PatchJudge's task prefix
and nonblank validation feedback. Required text is not omitted, truncated or converted
into a success/fallback result. Overflow still throws InvalidOperationException, now
potentially earlier with a bounded role/cap diagnostic. Exact overflow message bytes are
not claimed unchanged. Normal prefix text, separators, null/empty behavior, LF versus
Environment.NewLine, candidate defaults, feedback presence and operation identities are
covered by retained controls. Nonblank feedback still selects Developer's repair identity.

The same captured limits govern prompt-memory admission and the new append checks. Model
failures/cancellation and reservation disposal remain covered. Reviewer fan-out still
uses the captured clamped count and corresponding reservation weight. The final Build
hard limit, PatchJudge candidate-input check, 705 Judge/Reviewer Failed escalation, 720
invocation ownership, 721 file-fragment checks and legacy's independent cumulative
file-section budget are unchanged. Tool-loop execution and its separate authority and
budgets are not changed.

Only five production files change: AgentPromptBudget.cs, PlannerAgent.cs, ReviewerAgent.cs,
DeveloperAgent.cs and PatchJudgeAgent.cs (70 insertions, 23 deletions). No schema, package,
configuration, cancellation, cleanup, receipt or Replay change is introduced.

Replay tuple remains:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

### Limits not solved here

This does not bound already-owned inputs, mutable-graph snapshot/list allocation, native
memory, allocator retention, process-wide concurrency, index construction, all scans or
all prompt sections. JSON serialization of patches, candidates, previous reviews and
other work items, and operation-identity hashing, remain separate materialization paths.
Semantic context still has its existing independent bounds. The legacy file-section cap
is not replaced by a remaining-whole-prompt cap. The patch is not a general bounded
StringBuilder wrapper or an atomic snapshot of concurrent caller/configuration changes.

## Frozen tests and local evidence

New fixture: AgentPromptMandatoryTextTests.cs, 331 newline-terminated lines,
143 distinct cases. SHA256:
c00f4ac52f1d4010272d3d52d2b3e5a190e95c07f171aa4b68646106d5d17ed9.
It compiled without correction on pristine source. No test was edited after the retained
RED; all 68 failing cases were allocation-ceiling failures and 75 behavior controls were
already passing. Input is created before measurement; the same synchronous agent path is
warmed first. The fixture asserts returned tasks are completed and measures the second
invocation with GC.GetAllocatedBytesForCurrentThread. No sleeps or worker measurements are
used. Allocations in the small synchronous fixture wrapper are included, not subtracted.

The 75 behavior controls cover accepted prefix bytes/operation identity (16), whole-prompt
UTF-16/newline boundaries at minus-one/exact/plus-one (24), min-one rejection semantics
(12), admission/cancellation/model failure and lease disposal (12), optional feedback
presence and Developer repair identity (8), and Reviewer fan-out/weight controls (3).

All intervals below are UTC on 2026-09-16. Output SHA256 hashes stdout bytes followed by
stderr bytes. No rawlog, TRX, copied checkout, backup or new archive/tool root was created.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| pristine-build | 15:44:45.790895-15:45:07.251202 | exit 0, 0 warnings/errors | d70f7dbfc97956b3892c48449a4d1ff9885c82936465f7ce74e4b362db69ee10 |
| pristine-RED | 15:45:07.251202-15:45:11.665556 | 75 passed, 68 failed, 0 skipped | 2b90ee5dc38200319b5b92a4b95698c292801e8ddb838281aa77925f4c662c0c |
| repaired-build | 15:46:58.910064-15:47:09.255268 | exit 0, 0 warnings/errors | 31d5ee0db116f408741f7bde46b12d78e26d0f871f8c44585cc59d8c1ea81eb6 |
| frozen-GREEN | 15:47:09.255268-15:47:12.120533 | 143 passed, 0 failed, 0 skipped | fa1940bd13490c947c592f46e14d9a91f39d5c9dc9c31588026041761ca0d216 |
| selected-units | 15:48:52.331558-15:49:07.782757 | 4909 passed, 0 failed, 0 skipped | f7c111581a4bba6c6112ec5b0dc975cb74b44f0415f8773754de13d4c2a7ba13 |
| local-integration | 15:49:07.798880-15:49:12.496154 | 11 passed, 0 failed, 0 skipped | a1b719f8fd2d60bdeef8b72c8ba7775f5ccaf6f62fa7a0f8306d9741f6336fe7 |

Selected total: **4920 distinct displayed passes**, NOT a full-suite pass. The 143 standalone
GREEN cases are included in 4909 unit passes, not added again. The inherited 49-class filter
is extended only by this new class. Existing file materialization 50, prompt-policy 52,
prompt-budget 9, prompt-memory gate 18, runner 2018, executor 545 and orchestrator 395 remain
included. DurableCommandExecutor selection remains ReceiptStructure-only (214), not its
full class. Integration comprises ApprovalGitOperationContractTests 7,
AgentCommandApprovalSuspensionFactoryTests 2 and DeveloperSessionCheckpointWiringTests 2;
host wiring does not attest live SQL.

Sorted newline-joined UTF8 displayed-name SHA256:
- 143 RED/GREEN: c65e96ef9924458cb11e7e3a3674cd91e8442105439a8070b48ddbd0a63e68a6
- 4909 units: 8b08f9fe9ed0c5704d8314d128ff090caed62eaa2e189ece09f51dfca2a01e3f
- 11 integration: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2
- Exact 50-class filter: a155885adba71d5e87262a44d9739d8120b9f28aaca6e799fe65735fa1c1808f

All 36 protected paths matched inherited hashes at 15:51:17.061 UTC,
including the three protected untracked files and 721's frozen file-materialization fixture.
Repaired source hashes are retained in in-memory evidence; baseline sources are in the
named Git commit.

## Gates, supply chain and publication

All nine unchanged source-and-document-inclusive Gates passed at
15:51:51.324584-15:51:53.570107 UTC (Python -B -W error -X utf8). All five
production hashes and the frozen fixture hash matched before and after these Gates.
Text hygiene covered 1664 files. Every Gate returned exit 0 with empty stderr. These
are local static contracts, not live deployment or GitHub execution.

| Gate | Output SHA256 |
| --- | --- |
| validate_repository_text_hygiene.py | 1883f4b48880ad1097f4da903bf406b79e400a63ba4df64d4314ea286bba7722 |
| validate_dotnet_sdk_identity.py | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

Cached NuGet direct/transitive vulnerability audit ran at
15:49:12.498148-15:49:15.990632 UTC: exit 0, 23 projects, zero reported vulnerabilities,
zero problem logs, empty stderr. All 23 asset hashes matched the inherited baseline and
were unchanged after audit. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Advisory freshness remains **UNATTESTED**. NuGetAudit=true/all/low and warnings-as-errors
remain unchanged. Existing SDK/environment and no-restore build/test paths are reused.

Parent 721 commit 52d31ee7367d3b7a30d8788feecd3d4aab792a21 was pushed successfully at
15:36:08.219635-15:36:11.030190 UTC. Its bounded new-SHA inspection at
15:36:47.407810-15:36:49.784692 UTC used three API requests and found one terminal
production-ci run, 35116454454 completed/failure. The run listed nine jobs, three failed,
six skipped and zero steps. Sampled CodeQL job 104862986852 had one annotation with
billing/payment/spending markers; exact account condition remains UNATTESTED. That
terminal run is not repolled. These are parent facts, not this patch's CI acceptance.

Only eight own paths may be staged: five production files, the new fixture, this document
and a successor note in 721's document. This document precedes its commit and does not
claim its own SHA or new-SHA CI acceptance. Nonforce publication uses the existing branch.
New-SHA inspection is limited to four bounded API requests; no credential storage,
TLS/backend/configuration changes, extra task/subagent or external checkout is introduced.

## Reference attempts and remaining acceptance

Official .NET API references were identified, but search/open attempts returned no
inspectable content. Their review is UNATTESTED and they are not evidence for this repair
or its measurements. No external project was cloned or runtime/package upgrade proposed.
Candidate reference locations, not verified this round:

- https://learn.microsoft.com/en-us/dotnet/api/system.text.stringbuilder.appendline?view=net-10.0
- https://learn.microsoft.com/en-us/dotnet/api/system.gc.getallocatedbytesforcurrentthread?view=net-10.0

Historical full .NET/TLS failures, operator-disposal/catalog-freshness failures, unadopted
lease/worker work, fresh feed attestation, remaining mutable-state/resource boundaries,
rotation/live KMS, fault recovery and all live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR
acceptance remain. This local improvement neither erases those failures nor proves that
the full agent is ready for production.

User/CRM files remain untouched. No archive scan, cleanup or deletion was attempted; prior
denials are not retried. The 10,000,000,000-byte cleanup threshold is not attested satisfied,
and inherited archive size is stale. The working checkout remains, so GitHub-only retention
is incomplete. Full goal stays ACTIVE with meaningful progress, not overall complete/blocked.

## Successor: bounded ordinary-agent JSON materialization

Round 723 extends the resource boundary to five ordinary-agent JSON sections, with a frozen
public-entry fixture and unchanged default JSON/identity controls. See
agent-prompt-json-materialization.md for the repair, retained RED/GREEN and limits.
This does not replace the required-text/file-section contracts above, change Replay,
or establish full repository or live production acceptance.
