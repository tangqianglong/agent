# Dotnet quality-configuration duplicate-member admission

Round758 local evidence, 2026-09-18 UTC.

**repository/local contract passed; live production acceptance pending**

## Confirmed boundary defect and repair

The public DotnetTool APIs previously deserialized codingagent.json with the Web
serializer defaults, accepting repeated mapped properties by their final value. A
later requiredGates=[] could erase previously declared format/lint requirements.
Repeated restore/build/test/format/lint properties could replace earlier commands.
The frozen public-path fixture demonstrates this on the untouched production source;
this is configuration ambiguity, not evidence of an observed production intrusion.

The repair sets AllowDuplicateProperties=false only on the existing typed quality
configuration deserializer. It rejects duplicate mapped members even if values are
identical, including case-insensitive and JSON-escaped aliases. The existing
JsonException boundary translates rejection into the fixed InvalidOperationException
message without parser values, a workspace path, an inner exception or exception
Data. No shell call, durable request or workspace fingerprint is admitted first.

No second parser, regex JSON scanner, global serializer setting or dependency is
introduced. The existing bounded/no-follow file reader, byte budget, required-gate
allowlist, command argument policy and cancellation checks remain intact. Single
case/escaped declarations work; absent configuration and an empty object retain their
default/optional behavior. Existing ignored extension fields remain ignored, including
repeated unknown names and nested known-name lookalikes. This is not a blanket strict
JSON policy for unknown extension objects. It does not authenticate configuration
files or prevent someone authorized to edit a file from directly removing gates.

Restore/build remain VerifyThenRetry; test/format/lint remain Never. Ordered required
gates, action keys and handler identity dotnet-tool-command/v3 are unchanged. The
recording durable adapter verifies requests, not SQL persistence or exactly-once
execution. No physical dotnet process is launched by the new fixture. Replay remains:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

## Frozen public-path fixture

F:\kakou\tests\CodingAgent.UnitTests\DotnetQualityDuplicatePropertyTests.cs
contains 228 cases:

- 144: six known members x exact/case/escaped aliases x four public routes x direct/durable.
- 12: identical-value duplicate declarations, all six members in both execution modes.
- 24: healthy single declarations with all three name forms and exact dispatch checks.
- 24: ignored top-level duplicate extensions, nested known names and JSON-looking strings.
- 8: pre-cancelled operations retain cancellation and admit no dispatch/fingerprint work.
- 16: absent configuration and empty-object defaults/optional gates across all routes.

The first fixture build failed CS0029 because the test assigned an argument list to
CommandResult.Arguments, a string. It was corrected before the first test execution,
with production unchanged. The resulting 14136-byte fixture was then frozen and used
unchanged for RED and GREEN. RED:72 passed/156 failed/0 skipped; GREEN:228 passed.
The failures belong only to the two duplicate-rejection methods, not healthy controls.

Each case reuses the existing coding-agent-dotnet-durability-tests TEMP parent, creates
an owned generated leaf and optional known codingagent.json, and checks direct-child
containment/reparse attributes before deleting that file and the empty leaf without
recursion. There are no new helper scripts, raw logs, TRX reports, backups, source
snapshots, toolchains, output roots or archive roots.

## Integrity and local execution

The 1747 tracked files matched their Git index blobs before production editing; the
three inherited protected untracked files also matched their recorded hashes. The
sorted tracked path/NUL/SHA256 snapshot was
217f43bb98f6d16f79b1753007288d88b165b0b9e46fec5288cadf331085b5c2.
An attempted in-memory sequential rehash timed out and reset its Node kernel. The
successful independent index comparison then reconstructed this state; the timed-out
attempt is not counted as verification. No failed check was silently treated as passed.

Source SHA256 before:
396e6b4a516aa2beada95a01557bd176ba723681e62b0f08bedf7c0c58a30e20
Source SHA256 after:
1c21e2e6943fa223ca01889c7f36d6cb38739efbb02dbfa8a9fbaf3fb3a7c425
Frozen fixture SHA256:
8164d229885b8ea964b4efc7bd6b5818d03e7cb5cdb2c26fe6f3acffd4086069

All builds use Release --no-restore -m:1 -p:UseSharedCompilation=false and complete
with zero warnings/errors. Test commands use --no-build --no-restore and the normal
console logger. The first failed fixture-authoring build is excluded from passing builds.

All execution times below are UTC on 2026-09-18.

| Execution | Start | End | Result |
|---|---|---|---|
| Pristine Unit build (after fixture correction) | 01:59:36.161670 | 01:59:47.938847 | exit0, zero warnings/errors |
| Frozen RED228 | 01:59:47.938847 | 01:59:55.955384 | exit1,72 passed/156 failed/0 skipped |
| Repaired Unit build | 02:00:47.671198 | 02:00:51.785150 | exit0, zero warnings/errors |
| Repaired Integration build | 02:00:51.785150 | 02:01:31.168913 | exit0, zero warnings/errors |
| Unchanged GREEN228 | 02:01:31.168913 | 02:01:35.243852 | all passed |
| Focused Dotnet922 | 02:01:35.243852 | 02:01:39.912977 | all passed |
| Selected Unit9791 | 02:04:21.715992 | 02:06:38.248660 | all passed |
| Selected Integration1085 | 02:06:38.252590 | 02:07:41.259795 | all passed |

| Observed unique identities | Count | SHA256 |
|---|---:|---|
| Frozen RED/GREEN | 228 | 061c5db59d262e69a0faef41957cbe789c761c7403c6f5dcd771a35af6e44dc5 |
| Focused Dotnet | 922 | 7f64b7a4b4fa3493cb1730a2229fae6481e6a6c92afc31cd55703a61837d2993 |
| Preserved previous focused | 694 | fc2ab0f147f2bb80222de3c9110a09b8c9c40679854444dc19cd39705046fc0e |
| Selected Unit | 9791 | 830241ef51fa9c9e9c02a46c23465d0bf5a6aa322acc10dd5ff7fd7e514843a6 |
| Preserved previous Unit | 9563 | 7e485dd5fc9ab6f9e1a611a539e925ba6a161bc49213b0ff408a826ad28ffc65 |
| Selected/preserved Integration | 1085 | 90d2e4ea6a2447e946e4a6be8658b8a2fafaa3b1a7a881e79bc473b26aad7ebf |
| Selected union | 10876 | 000be97f5b9f948e33beae857a76fe2b02cc976afa663e2863bb41249ad5d504 |
| Preserved previous union | 10648 | b2b72c8231a91c156da393a1ebab5b88632fcee59038cf7ed282c1c05517756e |

The selected union contains all 10648 prior identities plus 228 newly authored cases,
with zero failures/skips. No existing regression identities were removed or substituted.

Names are sorted uniquely and hashed as UTF8/LF with no final LF. Console parsing
removes CR then matches ^  (Passed|Failed|Skipped) (.+?) \[[^\n]*\]$ in multiline mode.
Exclude only the new DotnetQualityDuplicatePropertyTests. class when comparing the
previous selected identities. Focused/RED/GREEN cases overlap the selected union and
must not be added again. This is selected regression evidence, NOT a full-suite result;
historical Windows TLS/OTLP failures and other unselected scopes are not declared fixed.

Reproduction uses inline Python from PowerShell, never dotnet from a Node environment.
Read only the existing data-only metadata at:
F:\kakou-agent-generated-archive-20260902\organization-reports\round700-process-environment-bounds-20260915
Overlay NUGET-AUDIT-CACHED-ASSETS-FINAL.json explicitEnvironment onto os.environ;
reuse its existing SDK/cache/TEMP/artifact locations. Do not execute sealed helpers.
Use the three text selector fences containing FullyQualifiedName~ in
F:\kakou\docs\dotnet-test-failure-ownership.md, unchanged from Round757:

- Focus filter SHA256: 2e9f3b4aa1baff09f5a27fadfc25c4d93ba31e55c98963690131fe4dac056f8a
- Unit filter SHA256: 0484b31f95bbb65109823ac1cc0e29ca59a901e0a56a33ed44f8928dcda76b1e
- Integration filter SHA256: 4b917b1e1485f65d07a39615c8354103287817f9649d53276dcd0a3226a6166c

The new-only filter is FullyQualifiedName~CodingAgent.UnitTests.DotnetQualityDuplicatePropertyTests.
DurableCommandExecutorTests stays ReceiptStructure_-only. All inherited denied scopes
remain closed; no archive scan/cleanup or earlier closed CI observation was retried.

## Supply-chain audit and Gates

The cached direct AND transitive NuGet audit ran02:01:17.510166-02:01:21.218640 UTC,
exit0,23 projects,0 reported vulnerable entries. All23 cached assets matched the
metadata baseline and were unchanged afterward. stdout5609 bytes, stderr0; SHA256
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Feed freshness is not independently attested. NuGetAudit=true/all/low, warnings as
errors, locked restore, trusted signers and existing fail-closed policy are unchanged.

Nine source Gates passed02:01:21.219879-02:01:26.247738 UTC:

1. Repository text hygiene (1746 files at source-only stage).
2. Deterministic SDK/frontend/base-image identity.
3. NuGet restore boundary (23 projects/23 lockfiles).
4. Production-validation shell contract.
5. Release shell contract.
6. Replay preflight production contract.
7. Release pushed-digest production gate.
8. Kubernetes security/deployment contract.
9. Protected Azure verifier runtime contract.

Execute the existing STATIC-GATES-FINAL.json commands as Python -B -W error -X utf8
plus their unchanged script/arguments. Completed-document Gates must also pass before
staging; their receipts remain in the turn evidence. These are local source contracts,
not live Kubernetes/Azure, registry, signing, OIDC or SQL acceptance.

## Official implementation reference

The official dotnet/runtime v10.0.0 source documents AllowDuplicateProperties and
tracks assigned mapped properties by property metadata index. This supports the
narrow option rather than a custom global strict-JSON pass. Compatibility assertions
above were actually run using this repository's installed SDK; the upstream tag is
not represented as the exact installed servicing-source revision or the latest version.
The web tool returned no usable content; the following source was then read over
verified HTTPS into memory, with 20-second request timeouts and 200000-byte read caps:

- https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/JsonSerializerOptions.cs
  HTTPS200,51030 bytes,SHA256 3816fc86352aa4fe5acde50be61c939dbc356a28ae5503daafbc6b941529aa25.
- https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Serialization/ReadStackFrame.cs
  HTTPS200,7370 bytes,SHA256 112e88e8c92466a4692a130647d1ec0d05b1329a8f0ce224eba96d6f25c2d285.

No upstream source copy, package, credential or network response log is stored locally.

## Publication, retention and acceptance boundary

This document records pre-publication evidence from base
4cb3c19daa0f58bfbbc2589be0c18ada97b91108. Only the production source, new test and this
document belong in the scoped normal commit/push. An independent remote-ref check and
bounded observation of the new exact SHA follow. Round757 and earlier CI are CLOSED;
an older billing annotation cannot establish the status of this new commit.

The three protected inherited untracked files and all user/CRM files are untouched.
No account/billing settings, release tags, image publishing, force push or deployment
are authorized by source synchronization. The archive threshold remains10,000,000,000
decimal bytes; scan/cleanup remains denied and size/compliance UNATTESTED. No retry or
workaround was attempted. GitHub-only local-retention completion remains incomplete;
this task does not delete the active checkout/.git or create additional source copies.

The overarching production goal remains ACTIVE. Real GitHub/Azure/Kubernetes/SQL/OIDC/
Sigstore/GHCR acceptance is pending, regardless of selected local test success.

**repository/local contract passed; live production acceptance pending**
