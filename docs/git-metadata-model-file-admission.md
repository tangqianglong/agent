# Git metadata admission at the model file boundary

Round760 local evidence, 2026-09-18 UTC.

**repository/local contract passed; live production acceptance pending**

## Confirmed gap and minimal repair

At baseline 9d99c1374f87b32c7af2b0992fd8ceebdf108053,
F:\kakou\src\CodingAgent.Infrastructure\Tools\FileTool.cs skipped .git
DIRECTORIES during listing, but its explicit read/hash entry points did not
apply that exclusion. The shared sensitive-file classifier also admitted the
regular .git pointer-file form. Synthetic config/header and pointer-file inputs
were consequently admitted by public FileTool methods on pristine production
source; pointer-file names were additionally returned by listing.

The repair adds exact, case-insensitive .git matches to BOTH existing sensitive
filename and directory-name sets in:

F:\kakou\src\CodingAgent.Infrastructure\Projects\SensitiveFilePolicy.cs

This reuses existing denial BEFORE SafeFileAccess read/hash materialization.
No new parser, option, content-marker rule, dependency or execution privilege is
introduced. Any .git directory segment beneath the admitted project root is
denied, as is a .git leaf file. The existing generic UnauthorizedAccessException
has no payload, absolute project path, inner exception or exception Data.
.gitignore, .gitattributes, .gitmodules, .github and other near names do not match
this exact-segment rule. Content checks and other explicit sensitive denials
continue to apply to those otherwise eligible names.

This aligns explicit FileTool operations with an existing Developer policy,
not a newly discovered bypass of DeveloperToolExecutor. Developer read/range
already rejected these paths, including broad allowlists and stale readable
index entries. ProjectIndexer already excluded the tested metadata directory
and omitted pointer files through extension selection. Those are preservation
controls, NOT additional previously vulnerable entry points. Source inspection
shows FileTool's IFileTool singleton registration; this fixture proves a public
component boundary, not a live model invocation or unauthenticated endpoint.

## Primary-source cross-check

Git's own http.extraHeader documentation describes sending additional configured
HTTP headers. The fixture uses that configuration syntax with an unusable
Authorization canary and an example.invalid host; no real credential is read.

Primary reference: [Git http configuration source](https://github.com/git/git/blob/master/Documentation/config/http.adoc).

The TLS-verified, no-redirect, bounded, memory-only source read on 2026-09-18
returned 19095 bytes with SHA256:

    79fda56e679ba98d2d5036886e390530b10a577f8486130881fc225ce8ade818

This records the fetched master bytes, not an immutable upstream commit. The
separate repository-layout source request failed and is not cited as verified
evidence. No upstream repository or third-party source was cloned or installed.

## Frozen public-path regression

F:\kakou\tests\CodingAgent.UnitTests\FileToolGitMetadataAdmissionTests.cs
contains44 cases:

- 18 FileTool cases: read/hash/list across two pointer-file paths and four
  config paths, including nested module/worktree-shaped paths and casing.
- 12 existing Developer read/range denial controls with a broad allowlist AND
  a stale IsSensitive=false index entry; no read bookkeeping or mutation granted.
- 6 existing index/search omission controls with a positive public document.
- 6 public near-name read/hash/list controls.
- 2 ordinary-file pre-cancellation controls preserving the caller token.

Pristine RED:30 pass /14 fail /0 skip. The14 failures are12 admitted explicit
read/hash operations and2 listed pointer-file names. Identical fixture GREEN:
44 pass /0 fail /0 skip. No fixture, assertion or scenario changed between RED
and GREEN. Source literal escaping was corrected BEFORE the first build/freeze;
there is no superseded test run. Tests use real bounded fixture files, not a
mock sensitive classifier. They use no actual Git repository, Git process,
provider, model request, SQL store, cloned workspace or usable credential.

Fixtures reuse the existing coding-agent-file-tool TEMP parent, creating the
parent if absent after ancestor checks. Each invocation creates an owned GUID
leaf. Teardown verifies the owner marker, containment, non-reparse ancestors and
all known file bytes, then deletes only known files and empty directories
nonrecursively. It does not enumerate or delete an actual repository's metadata.

Hashes of raw UTF8/LF/noBOM source:

| Artifact | SHA256 |
| --- | --- |
| Pristine policy | 1ea15a439a802ee0a251e053c3dfeec7c1eb34fc24e151f40e273ba33e3da97a |
| Repaired policy | 7df59ebfc532dee351fe63d30fc974d0c552c6e1017a4df09edcb332e4358197 |
| Frozen fixture | b517efad5bb94708281dc7c818f483a35ce0ec3cf2cf18ed4167238194098f38 |

## Execution evidence

All timestamps below are UTC on2026-09-18. Builds used Release, --no-restore,
-m:1 and -p:UseSharedCompilation=false. Tests used Release, --no-build,
--no-restore and console;verbosity=normal. Existing SDK/cache/TEMP/artifact paths
were read as data from the Round700 metadata, not executed as sealed helpers:

F:\kakou-agent-generated-archive-20260902\organization-reports\round700-process-environment-bounds-20260915

| Run | Start-end UTC | Result |
| --- | --- | --- |
| Pristine Unit build | 02:48:44.127104-02:49:26.287744 | exit0 |
| Frozen RED44 | 02:49:26.287744-02:49:30.860195 |30 pass /14 fail |
| Repaired Unit build | 02:52:14.944649-02:52:19.404376 | exit0 |
| Repaired Integration build | 02:52:19.404376-02:53:01.734066 | exit0 |
| GREEN44 | 02:53:01.734066-02:53:05.173579 |44 pass |
| File-boundary focus938 | 02:53:05.173579-02:53:16.594396 |938 pass |
| Selected Unit9913 | 02:53:16.595393-02:54:26.971182 |9913 pass |
| Selected Integration1085 | 02:54:26.991224-02:55:17.737616 |1085 pass |

Selected union10998 passed with no failures/skips. This is NOT full-suite
validation. GREEN/focus overlap is not counted as additional unique coverage.
Sorted unique displayed fully qualified names, joined with LF and no final LF,
are hashed as UTF8:

| Set | SHA256 |
| --- | --- |
| RED/GREEN44 |545a98b5f1e37157ebdc96582e7d7a9a48ad19f79e31c524f85642541879bb55 |
| Focus938 |b68f02fac1050696956ef28f281ec71b2870cb582039b269f85c221e478cf267 |
| Unit9913 |c4157ab7ddf63a032db53928615b90d08110fe5f84b5f00d5f89921e5ad39de9 |
| Integration1085 |90d2e4ea6a2447e946e4a6be8658b8a2fafaa3b1a7a881e79bc473b26aad7ebf |
| Union10998 |01b214222570baedaf2fac7ff516afef9a293944803cd9e209a0101bc9eec6f5 |

Subtracting ONLY the new fixture's44 identities preserves all prior9869 Unit
identities (dcf6a07ec5d2512fda43fa8a8ab02089eb6b1044e76076200459406be7c1a44d)
and prior union10954 identities
(60e14fab3826c7ba7e9c593c524e2a7d5df906a4e472b5dbf2f25f4835b1e16c).
This comparison checks identity sets, not just equal counts.

## Selectors and reproduction

Read the three FullyQualifiedName text fences in:
F:\kakou\docs\dotnet-test-failure-ownership.md

They contain the prior Dotnet focus, Unit selector U and Integration selector I.
Use (U)|F for this round's selected Unit run, and unchanged I for Integration;
F is the frozen-fixture selector below. Do not widen DurableCommandExecutorTests
beyond its existing ReceiptStructure-only selection or run closed/denied scopes.

~~~text
FullyQualifiedName~CodingAgent.UnitTests.FileToolGitMetadataAdmissionTests.
~~~

File-boundary focus:

~~~text
FullyQualifiedName~CodingAgent.UnitTests.FileTool|FullyQualifiedName~CodingAgent.UnitTests.DeveloperToolExecutorTests.|FullyQualifiedName~CodingAgent.UnitTests.PostgreSqlPasswordFileAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.ProjectIndexerTests.
~~~

Selector SHA256 values (no surrounding whitespace):

- Prior U:0484b31f95bbb65109823ac1cc0e29ca59a901e0a56a33ed44f8928dcda76b1e
- Current (U)|F:00a4bf03da6981b29fa2d1ec02709d2899727d1a07eee1760e7e55e3c3e61acf
- I:4b917b1e1485f65d07a39615c8354103287817f9649d53276dcd0a3226a6166c
- Focus:55aaac5b5b0e313db750a4836966897ee002f43f8e8e7c12465a8ebb6be40adb

## Supply chain and static Gates

Cached NuGet direct/transitive audit ran02:52:39.422118-02:52:43.361583:
exit0,23 projects,0 reported vulnerable entries. All23 cached asset-file hashes
matched the baseline and were unchanged. stdout5609 bytes, stderr0; stdout SHA256:

    65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a

Feed freshness was NOT independently attested. No restore was performed. NuGet
true/all/low audit settings, warnings-as-errors, locked restore and trusted
signers are unchanged.

Nine source Gates passed02:52:43.374743-02:52:46.394709: text hygiene1750 files,
SDK identity, NuGet restore boundary, production-validation shell, release shell,
Replay preflight, release production gate, Kubernetes production contract and
Azure verifier runtime contract. All run with Python -B -W error -X utf8.
Final-document Gates are recorded in the continuation receipt after this file
is written; source-Gate results are not mislabelled as final-document evidence.

Exact unchanged Replay tuple:

~~~text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
~~~

## Scope and remaining acceptance

This is exact relative-path admission beneath an already admitted project root,
not general secret detection or repository-root authentication. Renamed metadata,
arbitrary GIT_DIR locations, an incorrectly selected metadata directory as the
project root, copied headers in ordinary files, external Git include paths and
other execution tools are not comprehensively covered. Keep credentials outside
Agent-readable workspaces; existing privileged Git operations are unchanged.
No live exfiltration, unauthenticated exploit or complete DLP guarantee is claimed.

Before editing, all1754 inherited tracked/protected entries matched the previous
round's final manifest. Only this policy, the new fixture and this document are
owned publication candidates. No CRM/user file, inherited untracked file,
workflow, lockfile, Replay identity or denied scope was changed.

No archive scan/cleanup was retried, and no new archive/output/cache/tool root,
helper, backup or checkout was created. The10,000,000,000-byte archive threshold
remains UNATTESTED under the existing denial. Active checkout/.git are retained;
pushing code does not satisfy GitHub-only local-retention completion.

Round759 hosted observation is CLOSED3/4 after a job-display-name observer error;
it is not repolled and its unverified failure reason is not inferred from older
SHAs. Only a newly published SHA may receive a fresh bounded observation, using
the actual Repository production validation display name. Publication/live-CI
receipts follow this local evidence capture; hosted success is not implied.
Historical Windows OTLP failures and all real GitHub/Azure/Kubernetes/SQL/OIDC/
Sigstore/GHCR production acceptance remain separate. The overall goal stays ACTIVE.
