# Aggregate source-byte admission for automatic test discovery

Round759 local evidence, 2026-09-18 UTC.

**repository/local contract passed; live production acceptance pending**

## Confirmed gap and scope

F:\kakou\src\CodingAgent.Infrastructure\Tools\DotnetTool.cs previously bounded
individual project files and observed directory entries, but did not apply a
cumulative source-byte quota during one automatic test-project discovery call.
Two individually admissible project files could exceed MaxWorkspaceBytes and
still reach shell dispatch or durable fingerprint/submission. The public-path
fixture reproduces this with small real files on pristine production source.
Non-test project files also consume discovery work; ignoring their bytes would
allow the no-tests fallback to bypass this admission boundary.

This was a finite, multiplicative existing limit, not literally unbounded I/O.
Prior workspace admission, fingerprints, cancellation and per-file/tree limits
can already reduce exposure. The fixture does not prove an unauthenticated live
attack, bypass of all upstream workspace limits, or a measured production DoS.
It establishes a missing per-invocation bound at this component boundary.

## Minimal repair

Capture the existing AgentOptions.MaxWorkspaceBytes at construction and reject
nonpositive values. No new option or public API is introduced. Start a local
remaining-byte balance on every discovery call. For every .csproj, including
non-test projects, pass min(MaxIndexFileBytes, remainingBytes) to the existing
SafeFileAccess.ReadAllBytesAsync. Reject an exhausted balance or oversize return
before XML parsing, project/fallback dispatch or fingerprint computation. Debit
the actual returned byte-array length, including encoding preambles, rather
than XML character count or an earlier path-length observation.

Subtraction from a nonnegative admitted balance avoids aggregate-add overflow.
The existing reader already bounds materialization to its supplied limit and
may use one excess detection byte for growing input. This is a logical source
admission bound, not a measurement of OS buffering, physical disk reads, peak
XML object memory, or a native-I/O deadline. No new atomic filesystem snapshot
or cancellation guarantee is claimed.

The existing sanitized IOException message remains exactly:

    Test project discovery could not safely inspect every project file.

It contains no path, content, inner exception or exception Data. Existing
no-follow/reparse checks, tree-entry limit, per-file cap, XML encoding/DTD
handling and cancellation remain intact. Exact-budget trees are accepted;
non-.csproj content is not read/charged by discovery; existing bin/obj exclusion
is unchanged. An explicitly configured test command remains a separate branch,
with its existing bounded quality-configuration admission. A successfully
admitted tree containing no tests retains the existing fallback.

Commands, sorting/deduplication, stable action keys, handler
dotnet-tool-command/v3, and Never test replay class are unchanged. Restore/build
VerifyThenRetry is unchanged. No dependency, workflow or replay identity change:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Frozen public-path regression

F:\kakou\tests\CodingAgent.UnitTests\DotnetTestDiscoveryByteBudgetTests.cs has78
cases across direct and recording durable dispatch:

- 20 aggregate rejections: one-byte-short/exhausted budgets; test-only, mixed,
  non-test-only, UTF16/BOM and UTF32/BOM project inputs.
- 30 healthy exact/spare/large-budget cases, asserting commands, counters,
  workspace context, replay/handler contract and separate durable action keys.
- 6 nonpositive-budget constructor rejections.
- 4 construction-snapshot cases: later mutation cannot widen or narrow the cap.
- 2 repeated-call controls: the budget is per discovery, not lifetime consumption.
- 10 pre-cancellation controls, preserving the caller token and zero dispatch.
- 2 explicit configured-command controls.
- 2 controls retaining the per-file cap despite a generous cumulative cap.
- 2 non-project-content controls.

The long.MaxValue and tiny explicit-configuration budgets are direct-constructor
boundary controls, not claims that full production option validation accepts
those deployment configurations. No physical dotnet command, SQL journal or
external durable worker is started by these recording adapters.

The initial fixture assumed the shared TEMP parent already existed. Although
its RED50/28 and GREEN78/focus1000 ran, review found that assumption could make a
clean CI worker order-dependent. Only parent setup was changed to create the
same shared parent if absent and still reject a reparse point. Assertions and
all78 test identities were unchanged. The revised15469-byte fixture was then
frozen anew; production was restored to the exact parent hash and rebuilt for
RED50 passed/28 failed/0 skipped. The same revised fixture subsequently passed
all78 after the identical production repair. Both RED attempts failed only the
aggregate rejection, construction-snapshot widening and nonpositive-budget tests.
The initial runs are not counted as extra coverage or substituted for the final
revised RED/GREEN pair.

Owned leaves reuse the existing coding-agent-dotnet-durability-tests TEMP
parent. Cleanup checks resolved direct-child paths and reparse attributes,
deletes only known generated files, then removes the empty leaf nonrecursively.
No raw logs, TRX, helpers, backups, new output/archive roots or toolchains are
retained.

## Integrity and reproducibility

Before editing, all1752 baseline entries (1749 tracked plus3 protected inherited
untracked files) matched the previous final manifest. Only the production source,
new fixture and this document belong to this round's scoped source publication.

Source before SHA256:
1c21e2e6943fa223ca01889c7f36d6cb38739efbb02dbfa8a9fbaf3fb3a7c425
Source after SHA256:
5c87034c28587395215e3bd7d41fc10bc22582db2bb7a6c235afffe74e3dd537
Initial fixture SHA256 (superseded setup):
70287e4a2905937b03a15f8d612b1fcc82791b03378b4cc474631bc97b165a7b
Final frozen fixture SHA256:
9c757bc32f182559b24c8439c5b34ed7e502e5f349834e0bdb4e23519dc3218b

Use the existing pinned SDK and process environment from
F:\kakou-agent-generated-archive-20260902\organization-reports\round700-process-environment-bounds-20260915\NUGET-AUDIT-CACHED-ASSETS-FINAL.json
as data only. Inline Python copies its approved shell environment then applies
explicitEnvironment. Do not launch dotnet from the Node child environment.
No restore is performed. Build UnitTests and IntegrationTests with -c Release
--no-restore -m:1 -p:UseSharedCompilation=false. Test with -c Release --no-build
--no-restore --logger console;verbosity=normal and the unchanged three selectors
in F:\kakou\docs\dotnet-test-failure-ownership.md (text fences containing
FullyQualifiedName~; exclude Replay). Fixture-only selector:
FullyQualifiedName~CodingAgent.UnitTests.DotnetTestDiscoveryByteBudgetTests.

UTC execution receipts, 2026-09-18:

| Run | Start-end UTC | Result |
| --- | --- | --- |
| Revised pristine Unit build | 02:26:01.856743-02:26:22.840204 | exit0, no warnings/errors |
| Revised RED78 | 02:26:22.841464-02:26:27.831745 |50 pass/28 fail/0 skip |
| Repaired Unit build | 02:26:59.218794-02:27:12.843947 | exit0, no warnings/errors |
| Repaired Integration build | 02:27:12.843947-02:27:32.520703 | exit0, no warnings/errors |
| Revised GREEN78 | 02:27:32.520703-02:27:36.025607 |78 passed |
| Focus1000 | 02:27:36.025607-02:27:40.234400 |1000 passed |
| Selected Unit9869 | 02:27:40.238463-02:28:30.432800 |9869 passed |
| Selected Integration1085 | 02:28:30.471791-02:29:14.411201 |1085 passed |

All final selected runs have zero failures/skips. Unique union10954 preserves
all10876 prior identities plus78 new cases; RED/GREEN/focus are not extra unique
coverage. Sorted unique fully qualified names are UTF8/LF/no final LF before
SHA256. Subtracting only the new fixture identities independently reproduced
the prior focus922, Unit9791, Integration1085 and union10876 name hashes. This
is identity preservation, not merely equal test counts.

- Revised RED/GREEN78:
  3af764adb092d7125cc9a53cd26f3242aa0f6ee0d12591efaf90241e10af8fd0
- Focus1000:
  1fc4112a89c2076215e1bbc8ac42667eea9a4a15a90fec95628a8cd90820e5bd
- Unit9869:
  dcf6a07ec5d2512fda43fa8a8ab02089eb6b1044e76076200459406be7c1a44d
- Integration1085:
  90d2e4ea6a2447e946e4a6be8658b8a2fafaa3b1a7a881e79bc473b26aad7ebf
- Union10954:
  60e14fab3826c7ba7e9c593c524e2a7d5df906a4e472b5dbf2f25f4835b1e16c
- Prior union10876, independently reproduced:
  000be97f5b9f948e33beae857a76fe2b02cc976afa663e2863bb41249ad5d504

This is selected local Windows .NET verification, NOT full-suite or live
production evidence. In particular, it does not resolve historical Windows
OTLP failures or establish live SQL/provider/worker acceptance.
DurableCommandExecutorTests selection remains ReceiptStructure-only.

## Supply chain and local Gates

Cached NuGet direct AND transitive vulnerability audit:
02:24:40.577608-02:24:44.130130 UTC, exit0;23 projects, zero reported vulnerable
entries. All23 cached assets matched their metadata baseline and remained
unchanged. stdout5609 bytes, stderr0; SHA256:
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Feed freshness was not independently attested. NuGetAudit=true/all/low, locked
restore, warnings-as-errors and trusted signers were not weakened.

Nine source Gates passed02:24:44.136603-02:24:47.499924 UTC: repository text
hygiene, SDK identity, NuGet restore boundary, production-validation shell,
release shell, Replay preflight, release production gate, Kubernetes contract,
and Azure verifier runtime contract. Read STATIC-GATES-FINAL.json beside the
audit metadata as data; run its script/arguments with Python -B -W error -X utf8.
All nine must also pass against the completed document and final frozen fixture
before staging; final receipts are recorded in the turn evidence.

## Publication, retention and acceptance

Base commit0c3120870a986d0768b813a64026aa1cba77264d on the existing
codex/sql-fixture-cleanup-reliability branch. Publication is a scoped normal
commit/push of exactly the three source/test/document paths above, followed by
independent remote-ref verification and bounded new-SHA-only CI observation.
Old CI observations are CLOSED; previous billing annotations do not establish
CI results for this new commit. No release, signing, deployment, account change,
force push or settings modification is part of source synchronization.

The three inherited protected untracked files and user/CRM files are untouched.
No additional source copy or archival root is created. The archive threshold
remains10,000,000,000 decimal bytes, distinct from the Agent workspace quota.
Archive scan/cleanup remains denied: no retry/workaround; size/compliance is
UNATTESTED. GitHub-only local-retention completion remains incomplete; the
active checkout and .git are not deleted.

The overall production goal remains ACTIVE until real GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR acceptance is established.

**repository/local contract passed; live production acceptance pending**
