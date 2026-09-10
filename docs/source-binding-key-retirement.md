# Source-binding verifier key retirement

## Ownership and authorization boundary

`SourceIdentityBindingVerifier` implements `IDisposable`. The existing API registration
uses `AddSingleton<SourceIdentityBindingVerifier>()`, so the DI container constructs
and owns the instance. Both synchronous and asynchronous provider disposal retire it.
Direct constructors outside DI must arrange disposal themselves; registering an
already-created instance does not transfer its cleanup responsibility automatically.
No registration, endpoint or configuration change is required by this repair.

Retirement is idempotent. Under one private synchronization lock it marks the verifier
unavailable and clears each of its owned encoded HMAC key arrays using
`CryptographicOperations.ZeroMemory`. The same lock protects the complete all-key
HMAC comparison. Thus a comparison cannot use erased or partly erased keys, and an
all-zero key must not become usable authorization material after retirement.

Validation checks retirement before the unsigned development shortcut. While alive,
that shortcut retains its previous behavior. Signed validation reads external request
headers and creates the canonical payload outside the key lock, then rechecks retirement
under the lock immediately before comparing signatures. A request paused in a header
accessor cannot delay disposal or resume authorization after retirement. A call begun
after retirement fails closed without reading headers, with this fixed error:

```text
The source identity binding verifier is no longer available.
```

Calls that already passed the first lifetime check may still complete ordinary parsing
and return their existing input-validation error during retirement. They cannot reach
an authorization comparison after retirement. The existing API-key authentication and
endpoint rejection/persistence ordering remain unchanged.

## Compatibility and limits

The signature protocol remains `v1=` plus 64 hexadecimal SHA-256 characters, with the
existing case handling, `coding-agent-source-binding/v1` domain, NFC normalization,
UTF-8 decimal byte-length framing, project-path/source-identity binding, configured
key rotation and all-key fixed-time comparisons. Required/header/key policy remains
a constructor snapshot. No options reload, bypass, logging, queue or Replay change
is introduced.

Authorization linearizes at the protected comparison (or unsigned lifetime check),
not when the caller next observes its return value. A comparison completed before
retirement may return after a concurrent dispose. Retirement does not revoke already
accepted bindings, queued jobs or work in progress. Disposal waits for an active
comparison; this change does not claim a hard shutdown deadline or benchmarked
throughput. Concurrent signed comparisons now share the same short synchronous lock.

Clearing is limited to the verifier-owned encoded arrays. Immutable key strings in
configuration/options, caller copies, cryptographic implementation internals, static
signing-helper temporaries and partial constructor-failure allocations are outside
this repair. It is not whole-process secret erasure or a replacement for control-plane
key rotation, configuration-secret management or host/cluster shutdown acceptance.

## Local verification

`SourceBindingKeyRetirementTests` exercises actual DI construction and sync/async
provider disposal, held references to every owned key array, retained authorization
references, unsigned development, independent instances sharing an options object,
zero-key signatures, concurrent/repeated disposal and hostile request-header access.
Six deterministic held-header cases release and await all work in `finally`; they
cover current, rotated and zero-key signatures in both disposal modes. They prove the
external-access boundary, not deterministic scheduling in the middle of native HMAC.
The concurrent-loop test is bounded coverage, not an exhaustive scheduling proof.

Three fixed vectors independently generated with Python HMAC/SHA-256 exercise NFC
UTF-8 byte framing, long and multibyte keys, uppercase hexadecimal acceptance and
path/identity rebinding rejection. Existing policy-snapshot/Unicode/HTTP tests and
signed job submission tests are run unchanged. No live identity provider, SQL server,
cluster, provider call or production traffic is part of these tests.

The .NET runtime DI implementation in `ServiceProviderEngineScope` provides the
first-party ownership/disposal reference; installed-runtime behavior is verified by
the actual DI tests, rather than inferred solely from a source version.

Scoped conclusion is conditional on the recorded local gates:
**repository/local contract passed; live production acceptance pending**.
The broader repository still has unresolved historical failures and live acceptance
requirements; this document is not a production-acceptance declaration.
