# Provider credential binding lifetime

## Boundary

`OpenAIModelCatalogService` and `AgentKernelFactory` already capture canonical
provider endpoint and transport descriptors. Each now also captures its API key
at construction. Catalog requests and all lazily created SDK chat clients use the
captured key, never a subsequently assigned key from the shared options object.

Previously, changing Endpoint and ApiKey after construction could send the new
provider's credential to the old, frozen provider endpoint. A factory could also
mix credentials between already-created and later-created model clients. This is
a locally reproduced configuration-mutation hazard, not evidence of a live leak.

Initially missing/null/whitespace credentials remain fail closed before HTTP
sending (and before handler construction for the chat factory), even if the
options object later becomes valid. Clearing a shared options object is not a
revocation mechanism for an existing instance: it neither retargets nor changes
that instance's captured credential. For intentional rotation, construct a new
coherent endpoint/credential/transport instance and drain/dispose the old one;
use the provider's revocation mechanism when immediate credential revocation is
needed. There is no automatic rotation or hot-reload coordinator in this change.

## Preserved contracts and limits

- Canonical endpoint/transport fingerprints, retries, deadlines, cancellation,
  request/response payload formats and transport ownership are unchanged.
- The key is not added to hashes, fingerprints, logs, telemetry or durable records.
  This is not a full secret-memory erasure or process-wide privacy audit.
- Other mutable options are not frozen here. In particular, catalog selection and
  cache settings retain their existing behavior; the orchestration client's
  separate missing-key check is untouched. No atomic snapshot of concurrently
  mutated construction inputs or cross-service generation synchronization is
  promised. Compose each new instance from coherent, validated configuration.
- Native/default and compatible-provider routes are covered without calling a
  real provider. Descriptor/credential correctness at initial construction is
  still the composition root's responsibility.
- Exact Replay tuple remains `openai-transport/v8 | semantic-kernel-json/v10 |
  bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

## Verification

`ProviderCredentialBindingTests` uses terminal in-memory handlers with synthetic
credential canaries. Tests inspect authorization and destination on actual model
catalog HTTP requests and installed SDK/Semantic Kernel chat dispatches. Coverage
includes changed/cleared keys, absent initial keys, independent old/new instances,
concurrent lazy model clients, cached results and already-in-flight requests.
The frozen 27-case regression has RED 2 passed / 25 failed on baseline production;
all 27 identical tests then passed. Selected unit tests passed 214/214 and
integration tests 10/10, with no skips. Release build (zero warnings/errors),
verify-only format, nine static Gates and the direct/transitive NuGet audit passed.
The audit used 23 unchanged cached assets for 23 projects and reported zero
vulnerable records/problems; cache freshness is not independently attested.
Exact commands and evidence are recorded in the classified Round584 report. Initial test data used model IDs rejected by the existing autonomous
policy; that setup attempt is separately retained and is not the final RED proof.

Repository-local verification does not attest live provider credentials, egress
proxy/TLS, rollout/revocation, CI execution or real production acceptance.
Overall: repository/local contract NOT passed; live production acceptance pending.
