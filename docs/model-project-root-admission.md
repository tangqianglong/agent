# Model project-root ancestry admission

Round762 local evidence, 2026-09-18 UTC.

**repository/local contract passed; live production acceptance pending**

## Confirmed gap and caller ownership

Baseline: adebc5f8e63bb87139fcc7bebb7adf25787220ac.

Relative file-name rules lost a reserved ancestor when a caller selected that
ancestor, or one of its descendants, as the project root. In particular, an
allowlisted workspace could admit .git itself, nested/.GIT/modules/child, or
.aws/profiles as a project. A plain notes.md below that root then appeared to be
an ordinary project file. Existing parent-project traversal exclusions did not
prevent this different entry point. This is a project-root admission repair,
not a repeat of Round760's project-relative Git-file classification repair.

The frozen fixtures use the actual ProjectPathValidator, FileTool, ProjectIndexer
and DeveloperToolExecutor. Four cases build a fresh actual index and pass it to
a real Developer read/range action, with no fabricated stale index. All four
completed without the required denial on the pristine implementation. The other
negative cases demonstrate successful admission by read/hash/list/search/index
or the actual configured-root validator where rejection is required. Test content
is a synthetic non-credential canary, not real Git or cloud-account material.

Production registration in
F:/kakou/src/CodingAgent.Infrastructure/DependencyInjection/ServiceCollectionExtensions.cs
binds these implementations to IProjectPathValidator, IFileTool, IProjectIndexer
and IDeveloperToolExecutor. AgentOrchestrator.RunCoreAsync validates the submitted
project path before project-lock acquisition, workspace creation and indexing;
see F:/kakou/src/CodingAgent.Application/Orchestration/AgentOrchestrator.cs.
That orchestrator ordering is source-traced, not a new full-run/API/live test.
The directly callable index entry also gets its own check rather than assuming
all callers previously used the validator.

## Minimal repair and compatibility

Only fourteen production lines are added across:

- F:/kakou/src/CodingAgent.Infrastructure/Projects/SensitiveFilePolicy.cs
- F:/kakou/src/CodingAgent.Infrastructure/Projects/ProjectPathValidator.cs
- F:/kakou/src/CodingAgent.Infrastructure/Projects/ProjectIndexer.cs

The shared check walks normalized lexical directory ancestry, including the root
itself and ancestors above the configured workspace allowlist. An exact directory
name in the existing case-insensitive reserved set rejects the project. Narrowing
AllowedWorkspaceRoots to a descendant cannot erase that deny. The set is unchanged:
.git, .aws, .azure, .gcloud, .kube, .docker, .oci, .secrets, .credentials, secrets,
and credentials. The fixed UnauthorizedAccessException contains no project path,
file payload, inner exception or exception Data.

ProjectPathValidator performs this after configured-root containment admission
and before filesystem traversal. ProjectIndexer checks its validated root before
file enumeration, reads or Roslyn enrichment. Ordinary parent projects are still
allowed and retain their existing reserved-descendant omission. Exact matching
preserves .github, .git-project, my.git, credentials-project and .aws.example.
A project intentionally hosted under a reserved directory must be relocated;
there is no permissive override. This also intentionally constrains other users
of the shared project-root validator, rather than allowing commands to use a root
that model/file admission must reject.

This is not arbitrary Git-directory discovery. Bare repositories with other names,
external gitdir mappings, filesystem aliases, volume/share names and platform-
specific canonical-name behavior are not newly classified or proven here.
Existing link/containment/handle checks remain unchanged. This does not redesign
root filesystem custody, durable session restoration, cached-index authorization,
credentials/content heuristics or cancellation precedence. No package, option,
restore, workflow, command execution, Replay, or denied scope is changed.

## Failure-first proof

Fixture: F:/kakou/tests/CodingAgent.UnitTests/ModelProjectRootAdmissionTests.cs.

The final frozen fixture has 38 cases:

- 15 negative real FileTool/direct-index calls across three rebased root shapes.
- 11 configured-root cases, one for each existing reserved directory name. Each
  tests both validation and contained-path resolution with the allowlist narrowed
  below that reserved ancestor.
- 4 fresh-index-to-Developer read/range flows; rejection now occurs at index admission.
- 5 ordinary near-name controls exercising reads, hashes, listing, search, indexing
  and both Developer read forms.
- 1 ordinary-parent omission control and 2 precancelled ordinary index/search controls.

Pristine RED: 8 passed / 30 failed / 0 skipped. Every negative case failed because
no UnauthorizedAccessException was thrown. Identical GREEN: 38 passed / 0 failed /
0 skipped. No source, assertion or selector changes occurred between frozen RED
and GREEN apart from the three intended production edits.

Before that freeze, an initial fixture setup run had 7 passes / 31 failures. One
healthy search control incorrectly assumed token-OR search could not return an
ordinary near match. While all production sources were still pristine, that
control was corrected to assert absence of the canary instead of empty search
results. The initial run is not counted as frozen defect evidence. The corrected
fixture was rebuilt and rerun before the production repair.

The fixture owns only GUID-named synthetic children under the existing configured
TEMP/coding-agent-file-tool test parent. It records created file bytes, verifies
plain ancestors and ownership, and deletes only its known synthetic files and
nonrecursive empty directories. No Git process, real credential, network request,
SQL operation or destructive traversal is used by these tests.

SHA256, raw UTF-8/LF/no-BOM bytes:

| File | Before | Repaired/frozen |
| --- | --- | --- |
| SensitiveFilePolicy.cs | 7df59ebfc532dee351fe63d30fc974d0c552c6e1017a4df09edcb332e4358197 | a36539ff1d311d3cea8a9d7dd59fe5b5ece3181a314614b255ef60d504a154bf |
| ProjectPathValidator.cs | fc8e74844d2989fdb82762e3c34bd391adec5c5a531eaef14d4ddbf6f6e0d2a3 | 9dc4e27a1214d9525de456c7f185b3bac5449c40af8d124f5af6ba8a77d88bbf |
| ProjectIndexer.cs | 7303c531a13505e59538f06c4a8e47ca39f16f276f79dbd9f08e5540503baf17 | f5c3ab9b8f360ba0fc5245dd21542982c6c6a48be20ce4d3e909c9c6f29b766f |
| ModelProjectRootAdmissionTests.cs | new | 79b17d27ed8c79f3c8d4ec59d07e8ca19b418626e98f73862e608db68f5ce800 |

## Verification receipts

All times are 2026-09-18 UTC. Tests use Release --no-build --no-restore and
console;verbosity=normal. Builds use Release --no-restore -m:1 and
-p:UseSharedCompilation=false, with the existing installed SDK/cache/artifact roots.

| Run | Start - end UTC | Result |
| --- | --- | --- |
| Frozen pristine Unit build | 03:32:43.501015 - 03:32:52.505278 | exit0 |
| Frozen RED38 | 03:32:52.505278 - 03:32:56.005687 | 8 pass / 30 fail |
| Repaired Unit build | 03:33:55.730139 - 03:34:08.267762 | exit0 |
| Repaired Integration build | 03:34:08.267762 - 03:34:34.536268 | exit0 |
| Identical GREEN38 | 03:34:34.537287 - 03:34:38.128320 | 38 pass |
| Focus134 | 03:34:38.129737 - 03:34:42.505672 | 134 pass |
| Selected Unit10017 | 03:34:42.506731 - 03:35:27.866219 | 10017 pass |
| Selected Integration1091 | 03:35:27.899570 - 03:36:11.556784 | 1091 pass |

Selected union11108: zero failures/skips. This is selected regression evidence,
not a full-suite claim. All prior11070 test identities remain, not just their count.
Sorted unique fully qualified displayed names, UTF-8/LF/no-final-LF SHA256:

| Selection | SHA256 |
| --- | --- |
| RED/GREEN38 | dadafd48deb8cdc1a9fb933931a4355acd451532967fd69b6ac1c4f902fc3f50 |
| Focus134 | 64a107f55254475dbd895a2249b6af24a82e4001be5b94162e37547b5cd31a43 |
| Unit10017 | 9bdb8e7df67012f4ba5e46009c7248f398f98ae4269b21eac72dd82451e6ab6f |
| Integration1091 | 2368a73256f594962137789c629b01a95471207237e71d657729bb23fd6e9099 |
| Union11108 | f735e3d059c32f71f57f5ba150a34cfc6958a14599344628834d0f47a5e37427 |

Subtracting only the new fixture identities restores prior Unit9979 SHA256
a6006cfc2aa59499841c288d66d8ec50acfc652673f0c5e4b364c1d9db188be7 and
prior union11070 SHA256
ff73ca66d393c575185a48ab857b7966b005437e47f07160df0005ac88da0ecb.
Integration selection and identities are unchanged from Round761.

Use Round761 selectors from F:/kakou/docs/model-catalog-utf8-admission.md as U/I.
This round uses (U)|F for Unit and unchanged I for Integration, with F:

~~~text
FullyQualifiedName~CodingAgent.UnitTests.ModelProjectRootAdmissionTests.
~~~

Focus:

~~~text
FullyQualifiedName~CodingAgent.UnitTests.ModelProjectRootAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectPathValidatorTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolGitMetadataAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.FileToolTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.
~~~

Exact selector SHA256: Unit 81dbc74bb7d930dad866724ff224472032703a657cd2fded8fdfe4afecdf8d35,
Integration c784f68e1a026e9748461be1c2c8283dc331df9a93c4f78a4f12c0b6a8bd4ae3,
Focus f87a25a9517fddfcea1209fa7ec4f22a7385cb97113e32dfccbcdc6b7d382cc9.
DurableCommandExecutorTests remains ReceiptStructure-only; closed scopes stay closed.

## Supply chain, Gates and limits

Cached NuGet direct/transitive vulnerability audit03:34:20.828968-03:34:24.148791:
exit0,23 projects,0 reported vulnerable entries; all23 asset hashes match the
existing metadata baseline and remain unchanged. stdout5609 bytes/stderr0,
SHA25665c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Feed freshness is NOT independently attested. NuGet true/all/low, warnings-as-errors,
locked restore and trusted signers remain enabled and unchanged.

Nine source Gates passed03:34:24.151800-03:34:26.612864: text hygiene1755 files,
SDK identity, NuGet restore boundary, production-validation shell, release shell,
Replay preflight, release production gate, Kubernetes and Azure verifier runtime
contracts. Python uses -B -W error -X utf8. Final-document Gates and publication
follow this evidence capture; these source-Gate times do not validate a later document.

Exact unchanged Replay tuple:

~~~text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
~~~

Primary-source context was fetched TLS-verified, no redirects, memory-only on
2026-09-18: [Git v2.51.0 repository-layout documentation](https://github.com/git/git/blob/v2.51.0/Documentation/gitrepository-layout.adoc).
It distinguishes worktree metadata and repository-specific configuration, providing
context for retaining metadata identity across a changed project boundary. This
version tag is not claimed to be latest. Retrieved11890 bytes, SHA256
39ce8d137a30e1fd80eeae146b1c424e56f688f4ddd001259eb98543d3209439.
The local actual-caller RED/GREEN tests, not an upstream assertion, prove this repair.

All1759 previous tracked/protected entries matched the prior final manifest before
this round. Only three production files, one fixture and this document are owned
publication candidates. No CRM/user file or inherited protected untracked file is
changed, staged, moved or removed. No new archive/tool/output root or raw log is
created. Archive scan/cleanup remains closed under its prior denial; compliance
with the10,000,000,000-byte cap is UNATTESTED. Existing build roots are reused.
The active checkout/.git remain, so GitHub-only local-retention is still incomplete.

Round761 hosted observation remains CLOSED4/4 with its exact-SHA payment/spending-
limit annotation; it is not repolled. The externally added F:/kakou/AGENTS.md was
read at the next safe checkpoint and is preserved unstaged outside this patch.
Its delivery workflow supersedes repeated new-SHA polling: a new commit alone is
not a reason to recheck the same account blocker. This publication's workflow
status remains unobserved/unverified unless remediation or another observable
external state change justifies a bounded check. No billing/settings or credential
changes. A finite delivery plan, rather than another broad defect search, is next.
Historical Windows OTLP failures, Linux/other-platform execution and real GitHub/
Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR/provider production acceptance remain separate.
The overall goal stays ACTIVE, not production accepted.
