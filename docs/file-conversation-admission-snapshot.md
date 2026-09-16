# File conversation admission snapshot (round 730)

## Scope and acceptance

Round 730 scoped result: **repository/local contract passed; live production acceptance pending**.
Overall goal: **repository/local contract NOT passed; live production acceptance pending**.

This repairs the file-backed conversation provider used by local/default testing hosts. It does **not** authorize File storage in Production: the existing requirement for SQL Server remains unchanged. The SQL provider already uses a clone-and-validate admission pattern; its source was not edited. No live SQL, multi-process file writer, deployment or disaster-recovery acceptance is claimed.

Baseline: `7a0eb9e7bb5b48aa8736d8390e2828d0ef252871` on `codex/sql-fixture-cleanup-reliability`. All observations below use UTC on **2026-09-16** (local Asia/Shanghai: September 17). The previous round's search repair, selected validation and terminal CI observation were read before this work; they were not rerun merely for metadata.

## Reproduced failure and repair

`F:\kakou\src\CodingAgent.Infrastructure\Memory\FileConversationMemory.cs` validated a caller-owned mutable `ConversationEntry`, then continued reading and mutating that same object after lock waits and asynchronous JSON file operations. A caller changing the object after the write yielded could redirect the conversation identity, change content/recipient/run/type after admission, corrupt history, or disagree with an already-created idempotency ledger. A replay could also write an authoritative entry ID back onto the caller's object.

Both public owner-aware write entry points now synchronously copy all nine message fields **before validation or any await**. Validation and ConversationId-from-RunId normalization operate on that copy. Assigned Sequence/Timestamp and replay EntryId likewise belong to the private copy. Strings are immutable and the other fields are values; no mutable nested collection is shared. Nested public calls may copy an already-owned message again. The returned message, not side effects on the input DTO, supplies normalized identity and assigned metadata. This is an intentional caller-ownership contract change; repository call sites consume the returned value or pass a newly constructed message and do not rely on the former side effect.

No writer options, JSON history/ledger schema, filename layout, lock identity/reclamation, replay comparison, read validation, diagnostics, ordering/pagination, sequence-exhaustion check or cancellation behavior was weakened. In particular, malformed/duplicate/ambiguous persisted evidence still fails closed. Input validity and exception parameter names are unchanged. The repair is **not** an atomic snapshot against another thread racing the synchronous copy itself, not a payload-size or total-history memory limit, not a deadline guarantee and not multi-process synchronization. Cancellation is not rollback: a write-ahead ledger may already exist before a cancelled history write.

The Replay tuple remains:

`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`

## Frozen public-boundary regression

`F:\kakou\tests\CodingAgent.UnitTests\FileConversationAdmissionSnapshotTests.cs` was frozen before the production edit:

- **70** after-yield mutation scenarios: seven logical authority fields, local and tenant owner layouts; direct write, null-key write, new-key write and replay behind a history gate, plus replay behind an idempotency gate.
- **8** normalization/metadata ownership cases, including empty ConversationId fallback, null recipient, preset sequence/timestamp and mutation of the returned object followed by a restarted read.
- **6** cancelled waiters: original token preserved, history bytes unchanged, all lock references retired. No assertion that cancellation removes an already-written ledger.
- **30** invalid-admission controls: empty IDs, invalid type, blank role and null content rejected before evidence creation.

The controlled holder is a real public history read or idempotent write reading fixture-owned corrupt JSON. Its injected logger signals the parse failure and holds the existing operation gate; the test restores only that exact owned evidence file, invokes the public writer, proves it has not completed, mutates the caller object and releases the holder. No sleeps, production hooks, fabricated provider results or semaphore-internal waiter manipulation. New-key paths can first yield during write-ahead ledger I/O while the history gate is held; the tests do not claim every operation was already waiting on the same semaphore. The standalone ledger cases explicitly exercise the first idempotency gate.

Successful paths are checked by a new file-provider instance, including history pagination/order, no write to the mutated conversation ID, same-key replay and conflicting-content rejection. Post-settlement registry counts are inspected only to confirm reclamation. Each fixture creates one unique child of the inherited TEMP root, tracks the exact possible history/ledger/temp paths, and removes only those files plus known empty directories **nonrecursively**. There is no archive enumeration/cleanup.

Frozen test SHA256: `20f766e1a589ef2b0301d856c4a40cbab007d88eb68df86393f35da14e4611d3`.
Pristine production SHA256: `54ee026b6f1ad120c54409d3eda5baf98772f3f1753c8baf1b1ab1ae6080be2c`.
Repaired production SHA256: `e1e9462851291449c7c8a72085b10106debaa9a96e85a456f2938fb9eb9423df`.

| Validation | UTC start - end | Result | stdout SHA256 |
|---|---|---|---|
| pristine-build | 19:45:23.081314 - 19:45:50.864799 | exit 0, 0 warnings/errors | `d8410512ba807299d9ace3929a66b21c3600daf248b8fbd665600f2a5e705267` |
| frozen-red | 19:45:50.864799 - 19:45:55.029179 | 36 Passed, 78 Failed, 0 Skipped | `db752620bf4309bbcf4ce7f44d84c943a421167839b026dc3a4e20ae939908fb` |
| repaired-build | 19:46:47.497939 - 19:46:50.454305 | exit 0, 0 warnings/errors | `9390111ba708d4bbffacb9bd9c808adb22dd33c392968ae2aa033edd270c02b7` |
| frozen-green | 19:46:50.455309 - 19:46:54.065876 | 114 Passed, 0 Failed, 0 Skipped | `508dbef913a7062e37feea3da32281252a8ebdf46b17eabba0f03a15db9e7014` |
| selected-unit | 19:48:02.678475 - 19:48:23.532813 | 6622 Passed, 0 Failed, 0 Skipped | `b04f3811fa31d228a5673a1f474b1fa140e553ba529710b796f4b4f8daa59f3c` |
| local-integration | 19:48:23.565566 - 19:48:28.466268 | 20 Passed, 0 Failed, 0 Skipped | `bb342d405ea79d06b2af5cbfb28754be6239ac4d5fee0550270ed33e0bfdc3e0` |

The same **114 displayed test identities** ran RED and GREEN. Pristine result: **36 pass / 78 fail**. Repaired result: **114 pass / 0 fail / 0 skip**. Fixture/scenarios/assertions were not modified between RED and GREEN. RED failures included changed validated fields, replay/ledger inconsistency, and mutation of the caller's metadata/identity. Displayed-name SHA256 for both: `5cf168c791d3edcb93d0e54c753b6db6b1445ae45f7bf813f03ef91a74692fc4`.

## Expanded selected regression (not the full suite)

**6,622 selected unit tests + 20 local integration tests = 6,642 passes**, with no failures/skips. The standalone 114 are already included and must not be added again. The 68-clause unit filter retains all 60 inherited clauses and adds the eight file-conversation/recent-window/context classes listed below. `DurableCommandExecutorTests` remains **ReceiptStructure_-only**, not the entire class.

Exact unit filter (SHA256 `d44dd7be043ec0c76e072c2789639e67161b5bd093ae6b4d716cb111367dad28`):

```text
(FullyQualifiedName~CodingAgent.UnitTests.ValidationFeedbackAssemblyTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperPatchVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCompletionArtifactProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.BoundedTextTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineReadBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionCopyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableAgentLlmIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationFingerprintProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineTraversalAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionStepStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionExecutionFingerprintTests.|FullyQualifiedName~CodingAgent.UnitTests.LocalDeveloperSessionCheckpointStoreTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandVerificationReceiptProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationJournalTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolDependencyInjectionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorContractTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolSessionContractProtocolTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationCoordinatorTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationSnapshotOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperSessionRunnerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectLockProviderTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentExecutionBudgetLifecycleTests.|FullyQualifiedName~CodingAgent.UnitTests.InMemoryConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperBaselineBytePolicyTests.|FullyQualifiedName~CodingAgent.UnitTests.PatchApplierTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerAgentTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionCycleDetectorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPayloadSerializationTests.|FullyQualifiedName~CodingAgent.UnitTests.SourceIntegrationRecoveryCompositionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectMemoryLifetimeTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperFileMutationDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperActionPathAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.DeveloperCommandDurabilityTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentOrchestratorTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerBudgetSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.DurableCommandExecutorTests.ReceiptStructure_|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolReceiptRequirementCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMemoryGateTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptPolicySnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptFileMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticContextAssemblyBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticIndexAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticSourceBudgetTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptMandatoryTextTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentPromptJsonMaterializationTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerResultOwnershipTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerDispatchIdentityTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerTargetPathLookupTests.|FullyQualifiedName~CodingAgent.UnitTests.ReviewerIssueMergeMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.SemanticCallGraphDeduplicationTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchSelectionMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectSearchAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolPolicyCustodyTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolSecurityTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationAdmissionSnapshotTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationMemoryTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationLockReclamationTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationEvidenceAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationIdempotencyEvidenceTests.|FullyQualifiedName~CodingAgent.UnitTests.FileConversationDiagnosticIsolationTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationRecentWindowTests.|FullyQualifiedName~CodingAgent.UnitTests.ConversationContextFormatterTests.)
```

Selected unit displayed-name SHA256: `0b25ec5ee2b85f0c4ff3bbf002a121bb84d736f44e588132e376fba10888e9c8`.

Exact integration filter (SHA256 `1f1bdf3b3919d99ef2d0bff9a7a53b4e20bc4931bf209b604600ca4534593337`):

```text
(FullyQualifiedName~CodingAgent.IntegrationTests.ApprovalGitOperationContractTests.|FullyQualifiedName~CodingAgent.IntegrationTests.AgentCommandApprovalSuspensionFactoryTests.|FullyQualifiedName~CodingAgent.IntegrationTests.DeveloperSessionCheckpointWiringTests.|FullyQualifiedName~CodingAgent.IntegrationTests.ConversationsEndpointTests.)
```

Integration includes the inherited 7 + 2 + 2 tests and **9 ConversationsEndpointTests** through the existing file-backed TestWebApplicationFactory. This is real local API/provider wiring, not a live SQL or production deployment. Integration displayed-name SHA256: `2c84c242946c402c5d4b9c2f05795a8d18e9ee5b2a5898cd00115c817bf5b65a`.

## NuGet, unchanged Gates and execution boundary

Build used the inherited .NET 10.0.400 executable and existing output/cache/TEMP roots, with the parent process environment copied then the exact round700 explicit environment overlaid. No sealed helper was executed. Commands:

```text
dotnet build CodingAgent.slnx --no-restore -c Release --nologo -m:1 /nr:false
dotnet test <project> --no-build --no-restore -c Release --filter <above> --logger "console;verbosity=normal"
dotnet list F:\kakou\CodingAgent.slnx package --vulnerable --include-transitive --format json --no-restore
```

Cached direct/transitive audit: **19:48:28.469548 - 19:48:30.563741 UTC**, exit0, 23 projects, zero reported vulnerabilities/problem logs, empty stderr. All **23** assets hashes matched the inherited baseline and were unchanged afterward. stdout SHA256: `65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a`. `NuGetAudit=true/all/low`, warnings-as-errors, package/lock files and the restore boundary remain unchanged. **Fresh advisory attestation remains UNATTESTED**; cached success is not evidence that the latest feed was fetched.

All nine unchanged Gates passed, using Python `-B -W error -X utf8`, **19:48:41.011628 - 19:48:43.272962 UTC**:

- `F:\kakou\tools\ci\validate_repository_text_hygiene.py` - exit0; stdout SHA256 `39d8b89c03c8e1c2d8d08117f8f1e60be07aeff1923ba6d4a9d914e5693bac22`.
- `F:\kakou\tools\ci\validate_dotnet_sdk_identity.py` - exit0; stdout SHA256 `66eb8b32b1ef9fad9d6dccf3fbc08b2477fb4e1f7ab79e5255703a0dd9041bf3`.
- `F:\kakou\tools\ci\validate_nuget_restore_boundary.py` - exit0; stdout SHA256 `f6669d94259cb780af7269de89864ba9a404fd1767fb24a57a90d2d021fa850e`.
- `F:\kakou\tools\ci\validate_production_validation_job_shell_contract.py` - exit0; stdout SHA256 `79cc622ba074dc96457b44d3223553965577f084bbadc527d51ed381688c1bef`.
- `F:\kakou\tools\ci\validate_release_workflow_shell_contract.py` - exit0; stdout SHA256 `4269ce387bb473c0b31c71687cbb44b42a55a33a0566efccf00d0305550c3a18`.
- `F:\kakou\tools\ci\validate_replay_contract_preflight.py` - exit0; stdout SHA256 `90cebdb5243ddae521a4c34dcb6232341e1ff1bda6817ac84abe59694393bd45`.
- `F:\kakou\tools\ci\validate_release_production_gate.py` - exit0; stdout SHA256 `3ec5eba95ed60c3f421e74e30d5b494c5df02da56096bc934975aa1da80550a7`.
- `F:\kakou\tools\ci\validate_kubernetes_production_contract.py` - exit0; stdout SHA256 `384199e2516168ef7eb08f057fa94964af903426ea0c047a143031509ceae86a`.
- `F:\kakou\tools\ci\validate_azure_key_vault_verifier_runtime_contract.py` - exit0; stdout SHA256 `ca859a7234857cc365546b7f22c51983130b74607df640dba64ec0aa0c8cd566`.

The initial text hygiene pass covered 1,684 files; final hygiene is rerun after this document. Gate scripts, workflows, deployment policy and SDK/package identities are unchanged. No raw log/TRX/archive/tool root, checkout, backup, task or subagent was created.

## Primary reference and custody

Official .NET language source inspected read-only with verified TLS, redirects disabled, a 15-second timeout and a 65,536-byte response bound:

`https://raw.githubusercontent.com/dotnet/docs/main/docs/csharp/language-reference/keywords/async.md`

Observed **2026-09-16T19:46:09.021Z**, 6335 bytes, SHA256 `226d1308cce25b03f6820bc641c45f639a7899937496f650461554df80fb8dfd`. Its explanation of execution before an incomplete await supports the placement of capture before yielding; it is not servicing-runtime attestation, an automatic object-snapshot guarantee or live acceptance. Web search/open returned no inspectable text, so no citation or unseen result is claimed. No external checkout, install or saved source copy.

Before publication, **65/65** inherited protected hashes matched, including the four published round729 paths and the three inherited untracked files. Only this implementation, its new test and this document are intended for explicit staging/nonforce publication. The previous SHA's terminal billing-marked CI run **35141258584** is closed and must not be repolled. A newly published SHA may receive at most four bounded API requests; its later result does not justify amending this document just for CI status.

User/CRM files are untouched. The archive threshold remains **10,000,000,000 decimal bytes**; the earlier archive size is stale, current size/compliance is **UNATTESTED**, and the denied archive scan/cleanup is not retried. The existing checkout remains; GitHub-only local-retention removal is not complete. No checkout or .git deletion is authorized by publication.

## Remaining goal

Production SQL and external GitHub/Azure/Kubernetes/OIDC/Sigstore/GHCR acceptance remain pending. Historical full-suite/TLS failures, other ownership/resource boundaries, fresh advisory attestation, live rotation/KMS/recovery and unadopted denied-scope work remain unresolved. This is one completed scoped repair, not production acceptance and not completion of the active goal. Resume with a new independently reproducible permitted gap, preferably in a configured production path; do not repeat this completed repair or terminal CI polling.
