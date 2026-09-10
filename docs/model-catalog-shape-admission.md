# Model catalog shape admission

The provider model catalog is untrusted dependency input, not a typed C# object
just because JSON deserialization completed. Admission now explicitly checks the
catalog envelope and each entry before model selection or cache publication.

## Required shape and failure behavior

- Missing `data` and explicit `data: null` throw a fixed `InvalidDataException`.
  Missing data is no longer silently initialized as an empty list.
- A null element anywhere in `data` throws a fixed `InvalidDataException` rather
  than a `NullReferenceException`. Valid entries before it do not publish a partial
  catalog or supply routing evidence to the model-client factory.
- Both diagnostics are bounded constants. They do not embed provider JSON, model
  IDs, endpoint credentials or inner parser exceptions.
- A null root retains its existing `InvalidDataException`. Invalid JSON types,
  duplicate properties and depth violations retain serializer rejection. The
  existing response-size and 1,024-entry limits are unchanged and the entry-count
  limit still runs before entry normalization.

The existing ModelsController dependency boundary maps these shape failures to
503 ProblemDetails, not a generic 500. It retains its correlation ID, non-cacheable
response and security headers. This is not a blanket exception catch or a logging
redaction redesign. Other dependency errors retain their existing behavior.

AgentChatCompletionProvider already allows an explicitly configured model fallback
for InvalidDataException. Malformed catalogs now reach that existing path instead
of failing with an unexpected null-reference/no-models exception. This does not
create a new fallback model, allow an excluded model, skip command authorization,
claim model availability, or make the catalog endpoint return 200 on bad input.

## Compatibility and ownership

An explicit empty array is structurally valid, but the existing model router
**still rejects a catalog with no usable models**. Likewise, blank-only IDs still
fail routing. That fail-closed behavior must not be loosened to satisfy tests.
Individual non-null entry objects with missing/null/blank IDs retain the existing
normalization (ignored). A mix with usable IDs still normalizes and de-duplicates
as before. Property-name case handling and unknown metadata are unchanged.

Failed shape admission does not publish the cache. Concurrent callers retain the
same single-flight physical refresh; after its existing asynchronous settlement,
a later valid response can recover and be cached. Caller cancellation, detached
ExecutionContext isolation, soft/hard deadlines, credential binding, disposal,
transport policy and cache-expiry policy are untouched. This change does not fix
or claim a monotonic cache-expiry clock.

## Verification and limits

Frozen regressions exercise missing/null data, null entries (including after a
valid entry), null root, invalid types, existing empty-array refusal, ID
normalization, cache recovery, 12 concurrent waiters, pre-canceled callers and
routing through the actual catalog/provider with a synthetic kernel factory.
Negative policy controls also prove no kernel creation without a configured
fallback, with that model excluded, or for genuinely empty/blank-only catalogs.
Focused TestServer tests run the actual catalog, MVC exception handler and
production correlation/security middleware. They verify 503 vs 500, public
non-disclosure and unchanged empty/normalized results. No sockets, provider calls,
LLM dispatch, production authentication or live deployment are exercised.

The initial fixture incorrectly expected successful empty catalogs. This was
corrected against the existing router before authoritative RED and before any
production edit; the implementation does not relax that refusal. Selected passes
do not imply the full repository is green.

Microsoft documents that System.Text.Json nullability enforcement does not cover
collection element types and that nullability and required-property presence are
separate. The primary page was inspected through normal TLS on 2026-09-10:

`https://learn.microsoft.com/en-us/dotnet/standard/serialization/system-text-json/nullable-annotations`

No new package, public constructor, option, SQL schema or Replay identity is added.
Exact Replay remains:

`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`

Overall: **repository/local contract NOT passed; live production acceptance
pending** until the separately recorded repository failures and required real
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR/provider acceptance are resolved.
