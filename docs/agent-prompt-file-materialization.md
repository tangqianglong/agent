# Agent prompt file-block materialization bounds

## Status and scope

Round 721, 2026-09-16. Baseline: ad027f4419dbdad95f2a2cda663eaf9cc9ab1889.
Branch: codex/sql-fixture-cleanup-reliability. Full goal remains ACTIVE.
Scoped result: **repository/local contract passed; live production acceptance pending**.
Overall result: **repository/local contract NOT passed; live production acceptance pending**.
This follows 720's invocation-context isolation and does not replace its ownership guards.

## Reproduced production-path gap

Planner and Reviewer built a complete interpolated file block before checking whether it
fit the remaining prompt budget. Legacy Developer did the same before enforcing its
cumulative file-context budget. Planner file-list rows also concatenated potentially large
index metadata before rejection. Thus even an omitted optional file or a fail-closed
required target could cause a large transient allocation not represented by retained
prompt characters. This involves real agent implementations and ordinary indexed input,
not a malicious in-process collaborator or a demonstrated authorization bypass.

For each of three agents, tests supplied a pre-owned 4,194,304-character body or hash with
small prompt/context caps. Twelve optional rejection probes and four required Developer
rejection probes failed on pristine source: sampled incremental allocations were about
8.4 MB per invocation despite rejection. After repair, all sixteen probes are within their
unchanged 524,288-byte ceiling. That is an assertion ceiling, not an exact new allocation
measurement, process RSS limit, throughput benchmark or total application-memory bound.

## Repair and preserved behavior

AgentPromptBudget adds fragment preflight: sum existing UTF-16 string lengths using long
arithmetic, including every delimiter/newline, before copying any fragment to StringBuilder.
A rejected append leaves the builder and section counter unchanged. Accepted blocks append
existing immutable strings directly rather than first allocating a concatenated block.
Null string fragments retain interpolation's empty-string behavior. Existing min-one limit
clamps remain unchanged; accepted section sums fit their int-valued cap.

- Planner file-list rows use the whole-prompt budget and keep break-on-first-rejection.
  Size formatting remains current-culture numeric formatting. Selected README/project
  file blocks use the same budget and retain skip-and-continue, permitting a later small
  file after an oversized one. Literal LF versus Environment.NewLine choices are retained.
- Reviewer current-target blocks keep their original remaining whole-prompt budget and
  break-on-first-rejection. No partial file header/content is appended on a failed check.
- Legacy Developer uses a separate cumulative file-section counter, as before. Required
  target overflow still throws before any model call; optional overflow still skips.
  Only admitted files reach the included-file semantic selection. The independent final
  whole-prompt Build gate remains present and is NOT replaced by the section check.
- All existing prompt text, normal operation identity, fan-out reservation weight, model
  exception propagation and lease disposal behavior remain covered by controls.

Only four production files change: AgentPromptBudget.cs, PlannerAgent.cs, ReviewerAgent.cs
and the legacy file-block loop in DeveloperAgent.cs. Tool-loop admission, independent tool
execution authority, normalized snapshots, 705 Judge/Reviewer Failed escalation, command
and patch verification, cancellation/cleanup contracts and Replay identities are unchanged.

Replay tuple:

openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

### Limits not solved here

The existing index and input strings already occupy memory. This patch does not bound
index construction, LINQ/ranking metadata, scanning time, concurrent execution, allocator
retention, native memory or all prompt sections. Large metadata joins, JSON serialization,
other role inputs and legacy's independently bounded whole-prompt assembly are separate
boundaries. File selection, optional-file omission policy and prompt-memory admission
weights are not redesigned. There is no new truncation, configuration/schema change,
package upgrade, exactly-once claim or live production acceptance.

## Frozen tests and evidence

New fixture: AgentPromptFileMaterializationTests.cs, 306 newline-terminated lines,
50 distinct cases. SHA256:
e1d12adf47498cca51e75d934ce23deaa6b7a92db83d3e37632bd9c95f75680c.
A first compile failed because the test called an unavailable three-argument DeveloperAgent
constructor. Only that wiring was corrected to the existing five-argument overload, before
pristine RED; no oracle was weakened and no fixture edit followed the retained RED.

The 16 allocation tests create input before measurement, warm the same synchronous agent
path, verify the returned task is already complete and use the current-thread managed
allocation counter around a second invocation. No pending collaborator/worker thread or
sleep is used. They do not measure input creation, another thread, native allocations or
surviving heap size. Body/hash and ASCII/CJK inputs are covered; other controls include
UTF-16 surrogate pairs, null hashes, empty content and exact delimiter/newline accounting.

The 34 behavior controls cover accepted file bytes and operation identities (12), exact
Developer section boundaries (6), Planner all-or-nothing remaining-budget behavior (4),
Reviewer no-partial-header rejection (2), Reviewer final whole-prompt hard limit (4),
existing skip/break and later-file semantics (3), and client exception/reservation disposal
(3). These all passed before repair and remain passing. No frozen control was rewritten to
accommodate a changed outcome.

All intervals below are UTC on 2026-09-16. Output SHA256 hashes stdout bytes followed by
stderr bytes. No rawlog, TRX, copied checkout, backup or new archive/tool root was created.

| Run | UTC interval | Result | Output SHA256 |
| --- | --- | --- | --- |
| fixture compile failure | 15:09:38.010711-15:09:59.296174 | exit 1, CS1729, no test run | 3c0e7f9300a94005175093999f800eed7fb87c30de23a274189b9d64be3d644b |
| pristine build | 15:10:43.692109-15:10:49.343249 | exit 0, 0 warnings/errors | 62217a73760de646ebc0cabf0bb913c3294024b4feaafa7c67c4865b149cbf18 |
| pristine RED | 15:10:49.343249-15:10:52.947057 | 34 passed, 16 failed | d288c6e9284209ab1915777a0c9a7b33b5a3074478b9f75771b99875a92fecf0 |
| repaired build | 15:11:45.833481-15:11:53.954841 | exit 0, 0 warnings/errors | ca9739a8a9c5ab1d33f06455600dbf8c815a607eb2d78e89f265b368917e77a8 |
| frozen GREEN | 15:11:53.954841-15:11:56.646267 | 50 passed, 0 failed/skipped | 2bcaa7fde43afc42d5467ad7e27c5cd067857e248127a3b2b68f289897350acc |
| selected units | 15:13:15.745830-15:13:30.868681 | 4766 passed, 0 failed/skipped | fa4673a4e6e6c8085d4359e2c0af3ee6faddb7366be34f6e23ff0bcb7f585de7 |
| local integration | 15:13:30.880135-15:13:35.839748 | 11 passed, 0 failed/skipped | d65fb7d680a1b66874e44246aa309da74ca12212013e4d3af7b34d9b5f22b65b |

Selected total: **4777 distinct displayed passes**, not a full-suite pass. The 50 standalone
GREEN cases are included in 4766, not added again. The inherited 44-class selection is
extended to 49 classes: new file-materialization 50, existing prompt-budget 9, semantic
assembly 42, semantic index 62 and semantic source 46. Existing runner 2018, executor 545,
orchestrator 395 and ReceiptStructure-only durable executor 214 remain included.
Integration is ApprovalGitOperationContractTests 7, AgentCommandApprovalSuspensionFactoryTests
2 and DeveloperSessionCheckpointWiringTests 2; host wiring does not attest live SQL.

Sorted newline-joined UTF8 displayed-name SHA256:
- 50 RED/GREEN: c4ec6daaa832b3b7809ae23b9371a927516d9aafdccb4dd9299a5dd299b7538f
- 4766 units: 54f25182593a30b818b4770507c6bbc0072d72c958a1cfdbfeab04d89a79b039
- 11 integration: 1ce1173403ac7b3237df32454396102e6e5be688c2829ef9b4189fae92b1f6f2
- Exact 49-class filter: c49472a62809e46c54b17af04faccff42a027b2eda83a4c3f82c2fc05ac063e1

All 35 protected paths matched their inherited hashes at 15:20:25.495 UTC, including the
three protected untracked files and 720's frozen ContextOwnership fixture. Repaired source
hashes are retained in the in-memory round evidence; baseline source is the named Git commit.

## Gates, supply chain and publication

All nine unchanged source-and-document-inclusive Gates passed at
15:33:59.733123-15:34:01.958303 UTC (Python -B -W error -X utf8). The four
production hashes and frozen fixture hash matched before and after these Gates.
Text hygiene covered 1662 files. Every Gate returned exit 0 with empty stderr.
These are local static contracts, not live deployment or GitHub execution.

| Gate | Output SHA256 |
| --- | --- |
| validate_repository_text_hygiene.py | 9cca31cd135cb05cf93dbb93f25960604c00d07ee89fbcf2ed85c559254e5913 |
| validate_dotnet_sdk_identity.py | 66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3 |
| validate_nuget_restore_boundary.py | f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e |
| validate_production_validation_job_shell_contract.py | 79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef |
| validate_release_workflow_shell_contract.py | 4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18 |
| validate_replay_contract_preflight.py | 90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45 |
| validate_release_production_gate.py | 3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7 |
| validate_kubernetes_production_contract.py | 384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a |
| validate_azure_key_vault_verifier_runtime_contract.py | ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566 |

Cached NuGet direct/transitive vulnerability audit ran at
15:20:40.346250-15:20:42.384650 UTC: exit 0, 23 projects, zero reported vulnerabilities,
zero problem logs, empty stderr. All 23 asset hashes matched the inherited baseline and
were unchanged after audit. Stdout SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Advisory freshness remains **UNATTESTED**. NuGetAudit=true/all/low and warnings-as-errors
remain unchanged. The inherited SDK/environment and no-restore build/test paths are reused.

Parent 720 commit ad027f4419dbdad95f2a2cda663eaf9cc9ab1889 was pushed successfully at
14:57:38.637445-14:57:43.181709 UTC. New-SHA inspection at
14:58:45.106336-14:58:47.297016 UTC used three bounded API requests and listed two terminal
production-ci runs: 35112086289 completed/failure, 35112085413 completed/cancelled.
The failed run had nine jobs, three failed, six skipped and zero steps. Sampled CodeQL job
104848149180 had one billing/payment/spending annotation; exact account condition remains
UNATTESTED. Do not repoll either terminal run. These are parent facts, not this patch's CI.

Only seven own paths may be staged: the four production files, the new fixture, this
document and a successor note in 720's document. This document precedes its commit and does
not claim its own SHA or new-SHA CI acceptance. Nonforce publication uses the existing
branch. New-SHA inspection is limited to four bounded API requests; no credential storage,
TLS/backend/configuration changes, extra task/subagent or external checkout is introduced.

## Primary references and remaining acceptance

Official .NET documentation and runtime source were identified as candidate primary
references. Browser retrieval did not return inspectable content in this round, so their
review is UNATTESTED and they are not evidence for the repair or its measurements. The
repository evidence above is local test evidence, not an externally validated performance
claim. No external project was cloned or runtime/package upgrade proposed.

Candidate reference locations (not verified in this round):

- https://learn.microsoft.com/en-us/dotnet/api/system.gc.getallocatedbytesforcurrentthread?view=net-9.0
- https://source.dot.net/System.Private.CoreLib/src/runtime/src/libraries/System.Private.CoreLib/src/System/Text/StringBuilder.cs.html

Historical full .NET/TLS failures, operator-disposal/catalog-freshness failures, unadopted
lease/worker work, fresh feed attestation, remaining mutable-state/resource boundaries,
rotation/live KMS, fault recovery and all live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR
acceptance remain. This local improvement does not erase them or attest production.

User/CRM files remain untouched. No archive scan, cleanup or deletion was attempted; prior
denials are not retried. The 10,000,000,000-byte cleanup threshold is not attested satisfied,
and inherited archive size is stale. The working checkout remains, so GitHub-only retention
is incomplete. Full goal stays ACTIVE with meaningful progress, not overall complete/blocked.

## Successor: mandatory plain-text materialization (722)

Round 722 is documented in agent-prompt-mandatory-text.md. It bounds mandatory metadata
and feedback copies plus incremental list joins across all four ordinary roles. The file
fragment behavior here and Replay tuple are unchanged. Its 143 frozen cases and expanded
4909-unit plus 11-local-integration selection passed; whole-process resource bounds, JSON
materialization, the full suite and live production acceptance remain separate work.
