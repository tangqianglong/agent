# Model catalog UTF-8 wire admission

Round761 local evidence, 2026-09-18 UTC.

**repository/local contract passed; live production acceptance pending**

## Confirmed production-path gap

At baseline 1bd4b066692af5c313bbaae3f8109ad95359e5a8, the model catalog's
bounded character reader used the default StreamReader decoder and BOM detection.
Malformed UTF-8 could become replacement characters before JSON parsing; BOMs
could also switch the decoder to UTF-16/UTF-32. The actual catalog service then
accepted the tested otherwise-valid JSON as model discovery evidence. Malformed
bytes in ignored metadata were accepted too, not only bytes in model IDs.

The production registration binds IOpenAIModelCatalog to OpenAIModelCatalogService.
Both ModelsController and AgentChatCompletionProvider consume this service.
Frozen tests exercise those real callers with raw-byte, in-memory HTTP responses,
not a standalone decoder assertion. Pristine MVC returned 200 for three invalid
wire scenarios where dependency rejection was required. One incomplete-EOF
scenario already returned 503 through JsonException; its public status is a
preservation control, not a newly repaired public-status defect.

## Minimal repair and compatibility

Only F:\kakou\src\CodingAgent.Infrastructure\Agents\OpenAIModelCatalogService.cs
changes in production code:

- Use a private strict UTF8Encoding with exception fallback.
- Recognize its optional UTF-8 preamble, but disable BOM-based codec switching.
- Translate DecoderFallbackException into a fixed InvalidDataException without
  raw bytes, inner exception or exception Data. Decode the entire bounded payload
  before JSON normalization, model selection or cache publication.

The existing API dependency boundary therefore returns the same 503 ProblemDetails,
correlation and no-cache/security headers. No controller catch list is widened.
The existing provider may still use an explicitly configured fallback when the
catalog is unavailable; this patch neither invents a fallback nor bypasses the
excluded-model rule. An unconfigured fallback remains denied, and the corrupt
payload never becomes availability/routing evidence. The endpoint itself does
not manufacture a successful catalog from a provider fallback.

ASCII, multibyte Unicode, supplementary scalars and an intentionally encoded
U+FFFD all retain their exact decoded values. This is byte validation, not a
blacklist of the replacement character. UTF-8 with and without its preamble is
accepted, including one-byte reads that split the preamble or a scalar. UTF-16
and UTF-32 BOM payloads are now rejected intentionally. Providers must send UTF-8;
there is no permissive compatibility switch. Content-Type handling and JSON
escape/schema semantics are otherwise unchanged. This is not a redesign of
HTTP decompression, all Unicode/JSON validation or model-ID authorization.

The character budget and exact boundary, stream disposal, existing single-flight
ownership, caller cancellation, configured fallback, routing snapshot, credential
binding and cache-expiry policy are unchanged. No monotonic-clock work, transport
rewrite, option, dependency, restore, workflow or Replay change is included.

## Frozen failure-first proof

Files:

- F:\kakou\tests\CodingAgent.UnitTests\OpenAIModelCatalogUtf8AdmissionTests.cs
- F:\kakou\tests\CodingAgent.IntegrationTests\ModelCatalogUtf8AdmissionEndpointTests.cs

The 66 Unit cases cover:

- 32 invalid-byte cases: lone continuation, overlong forms, encoded surrogate,
  out-of-range scalar, invalid lead and incomplete sequence; with/without UTF-8
  BOM and one-byte/whole-payload chunks.
- 2 corrupt ignored-metadata cases beyond the reader's initial buffer, including
  an incomplete sequence at physical EOF.
- 8 alternate UTF-16/UTF-32 BOM cases with split/whole reads.
- 16 exact healthy-scalar/BOM/chunk controls, 2 exact character-budget controls.
- Recovery after failed admission, 12 concurrent waiters on one physical response,
  3 actual provider fallback/exclusion/unconfigured cases and caller precancellation.

The 6 Integration cases use real MVC, the actual catalog, exception handling and
production correlation/security components in TestServer. They cover 4 negative
wire scenarios and 2 healthy Unicode/BOM controls. This is not full-Program
production authentication, live provider/network traffic or an LLM completion.

Pristine RED: Unit20 pass/46 fail; Integration3 pass/3 fail; zero skips.
One Unit failure at physical EOF was JsonException instead of the required bounded
InvalidDataException; it was not successful malformed-data admission. Other RED
failures demonstrate accepted corrupt/alternate-encoded evidence and its caller
consequences. The same frozen fixtures passed66+6 after the repair, with no changed
assertion, scenario, selector or platform skip. Healthy/exclusion/precancellation
controls already passed before the repair. Tests create no filesystem fixture,
real credential, socket, provider transport, Git checkout or SQL state.

Frozen fixture SHA256:

- Unit:44c913f8090c482024e8f74426ae2f693f151996448dab09c9ae4d3676fe71dc
- Integration:2e43425f4498b3bc7540eea2ce4b0d72e0f0f05f06494f80220da3e2c2253fd3

Production source before/after SHA256:

- Before:e9e44e4e9f4bffdbe69ebc3e73194523e51287cec155469e912df93ad181283b
- After:e5f3a8142b11056a866d1462f999bd16d0c9bf18e3e5c3576409ca7875b19de6

## Local execution receipts

All times UTC on 2026-09-18. Existing SDK, environment, artifact/cache/TEMP roots
were reused; no restore, TRX, raw-log file, helper, backup or output root was added.

| Run | Start - end UTC | Result |
| --- | --- | --- |
| Pristine Unit build |03:15:17.661443 - 03:15:42.927192 |exit0 |
| Pristine Integration build |03:15:42.928189 - 03:16:09.198345 |exit0 |
| RED Unit66 |03:16:09.198345 - 03:16:13.252533 |20 pass/46 fail |
| RED Integration6 |03:16:13.252533 - 03:16:16.999673 |3 pass/3 fail |
| Repaired Unit build |03:17:19.491742 - 03:17:32.230362 |exit0 |
| Repaired Integration build |03:17:32.230362 - 03:17:51.625671 |exit0 |
| GREEN Unit66 |03:17:51.625671 - 03:17:54.971244 |66 pass |
| GREEN Integration6 |03:17:54.971244 - 03:17:57.683780 |6 pass |
| Catalog/provider focus132 |03:17:57.683780 - 03:18:00.751454 |132 pass |
| Selected Unit9979 |03:18:00.751454 - 03:18:47.974596 |9979 pass |
| Selected Integration1091 |03:18:48.004217 - 03:19:30.120208 |1091 pass |

Selected union11070 has zero failures/skips and preserves every inherited10998
identity. This is selected-suite evidence, NOT a full-suite success claim.
Sorted unique fully qualified displayed test names, UTF8/LF/no final LF SHA256:

| Set | SHA256 |
| --- | --- |
| RED/GREEN Unit66 |1d6cefcd565b5c52c11653433e02d2ac41b6de38bb3da08a607add7460eef1b2 |
| RED/GREEN Integration6 |46323e71c568ddaf69a13d5e66994f7a87ac0caee27e3bec3fd01956a0e2b3f8 |
| Focus132 |e699e73c29469123115f27b8f96e3ec26d6e38d951e6b312693da3b91c772427 |
| Selected Unit9979 |a6006cfc2aa59499841c288d66d8ec50acfc652673f0c5e4b364c1d9db188be7 |
| Selected Integration1091 |2368a73256f594962137789c629b01a95471207237e71d657729bb23fd6e9099 |
| Selected union11070 |ff73ca66d393c575185a48ab857b7966b005437e47f07160df0005ac88da0ecb |

Subtracting ONLY the new fixture identities yields prior Unit9913 SHA256
c4157ab7ddf63a032db53928615b90d08110fe5f84b5f00d5f89921e5ad39de9,
prior Integration1085 SHA256
90d2e4ea6a2447e946e4a6be8658b8a2fafaa3b1a7a881e79bc473b26aad7ebf,
and prior union10998 SHA256
01b214222570baedaf2fac7ff516afef9a293944803cd9e209a0101bc9eec6f5.

## Reproduction selectors

Read the three FullyQualifiedName text fences in
F:\kakou\docs\dotnet-test-failure-ownership.md as prior focus, U and I. Let
G be the Round760 FileToolGitMetadataAdmissionTests selector in
F:\kakou\docs\git-metadata-model-file-admission.md. This round uses ((U)|G)|F
for Unit and (I)|E for Integration, with F/E below. Retain the existing
DurableCommandExecutorTests ReceiptStructure-only selection and closed scopes.

~~~text
FullyQualifiedName~CodingAgent.UnitTests.OpenAIModelCatalogUtf8AdmissionTests.
~~~

~~~text
FullyQualifiedName~CodingAgent.IntegrationTests.ModelCatalogUtf8AdmissionEndpointTests.
~~~

Focus selector:

~~~text
FullyQualifiedName~CodingAgent.UnitTests.OpenAIModelCatalogServiceTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIModelCatalogShapeAdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.OpenAIModelCatalogUtf8AdmissionTests.|FullyQualifiedName~CodingAgent.UnitTests.AgentChatCompletionProviderTests.
~~~

Exact selector SHA256 (no surrounding whitespace):

- Unit:2f4182e9e66c87ee84ff718404bef8a1a17e158b91622fb8abad9954a619ad11
- Integration:c784f68e1a026e9748461be1c2c8283dc331df9a93c4f78a4f12c0b6a8bd4ae3
- Focus:ba914af35c4d19e94ebac03c14894c88a847ad09922afeb7b6a0ba2526d4ef28

Builds use Release --no-restore -m:1 -p:UseSharedCompilation=false. Tests use
Release --no-build --no-restore and console;verbosity=normal with these filters.

## Supply chain and Gates

Cached NuGet direct/transitive vulnerability audit03:17:42.687306-03:17:45.003298:
exit0,23 projects,0 reported vulnerable entries. All23 cached asset hashes match
the metadata baseline and remain unchanged. stdout5609 bytes/stderr0; stdout SHA256
65c46f3d83598c75c893bf85423c063f39ac4ec258777eb661265bbc8356771a.
Feed freshness is NOT independently attested. NuGet true/all/low, warning-as-error,
locked restore and trusted signers remain enabled and unchanged.

Nine source Gates passed03:17:45.005808-03:17:49.356710: text hygiene1753 files,
SDK identity, NuGet restore boundary, production-validation shell, release shell,
Replay preflight, release production gate, Kubernetes contract and Azure verifier
runtime contract. Python uses -B -W error -X utf8. Final-document Gates and
publication receipts follow this evidence capture; source-Gate results do not
claim to validate a document written afterward.

Exact unchanged Replay tuple:

~~~text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
~~~

## Primary-source cross-check and limits

TLS-verified, no-redirect, bounded, memory-only primary reads on 2026-09-18:

- [.NET StreamReader v10.0.0 source](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/IO/StreamReader.cs):
  preamble checking is distinct from codec detection; fetched raw source61606 bytes,
  SHA2569e570db6c4ca8cbdf8065bacb8212ece0cb5a4216738217eb99c3e8018e488b9.
- [RFC8259 section8.1](https://www.rfc-editor.org/rfc/rfc8259): interoperable JSON
  wire encoding is UTF-8 and parsers may tolerate its leading BOM; fetched text28360
  bytes, SHA25661a5378f4255c720beb2a4b4a63b29540147c140f36988bf086291989b4cd2d7.

The runtime reference is a version tag, not a claimed latest upstream release.
The local failure-first tests are the evidence for this installed SDK's behavior.
No third-party checkout or source artifact was retained.

All1756 inherited tracked/protected entries matched the previous final manifest
before this round. Only one production source, two new fixtures and this document
are owned publication candidates. No CRM/user file, inherited untracked file,
lockfile, workflow or denied scope was changed. Archive scan/cleanup was not
retried; the10,000,000,000-byte cap remains UNATTESTED under the existing denial.
No new archive/tool/output root exists from this round. The active checkout/.git
remain: publication does not complete the user's GitHub-only local-retention goal.

Round760 hosted observation is CLOSED4/4 with current-SHA account-payment/spending-
limit evidence and is not repolled. Only a newly published SHA receives a new
bounded observation. No billing/settings change or hosted success is implied.
Historical Windows OTLP failures and all real GitHub/Azure/Kubernetes/SQL/OIDC/
Sigstore/GHCR/provider acceptance remain separate. The overall goal stays ACTIVE.
