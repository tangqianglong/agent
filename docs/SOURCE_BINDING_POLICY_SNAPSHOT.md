# Source-binding verifier policy lifetime

The API registers SourceIdentityBindingVerifier as a singleton. It already owns
encoded signing-key bytes captured at construction, but previously read the
shared SourceMutationLockOptions.RequireSignedBindings and header name on each
request. Mutation of that original object could therefore bypass an enabled
signature check, redirect its header, or break valid signed requests without
replacing the verifier or its captured keys.

The verifier now owns the required flag and header name for the same lifetime
as its key ring. Changing the original options cannot disable an enabled check,
turn a different header into an authorization channel, invalidate the captured
header, or partially reload keys. An explicitly unsigned development verifier
also retains its construction policy. Production still requires signed bindings
through the unchanged startup validator; this is not a production opt-out.

Policy/header/key changes require a coherently configured new verifier or host
restart. This does not add hot reload, atomic concurrent options capture,
key-zeroization, or a shared snapshot for every source-lock consumer. No existing
runtime options-mutator or external configuration-mutation route is established;
the reproduced defect is direct in-process policy drift, not an observed remote
compromise. Deployment key-rotation overlap and coordinated restart still need
operator planning and live acceptance.

## Preserved contracts

HMAC domain/version/payload bytes, Unicode normalization, key encoding,
trimming/deduplication, signature parsing and constant-time digest comparison
are unchanged. API authentication, scopes, source identity validation, binding
error details/status, missing-idempotency behavior, disabled synchronous-run
behavior, approval, job persistence, locking and startup validation are unchanged.

## Executable evidence

32 frozen additive tests include 14 actual TestServer HTTP cases through real
authentication/model binding/controllers and the registered singleton verifier.
Existing missing-idempotency and synchronous-run-disabled rejections act as
post-binding reachability witnesses, so no job or orchestrator is authorized.
A fail-fast storage boundary confirms zero job reads/writes. Twelve HTTP cases
cover disabled enforcement, old/new headers and old/new keys; two retain the
unauthenticated rejection. Direct tests cover malformed/missing/wrong/duplicate
signatures, changed/null headers, key-ring ownership, explicit unsigned policy
and adoption by a newly constructed verifier.

Before the fix, 18 cases failed, including eight actual HTTP cases, while all
14 controls passed. The fixture compiled on its first attempt. Verify-only formatting later
reported two anonymous-object property separators. Only those spaces were
replaced by line breaks/indentation; exact inverse substitutions reconstruct
the behavior-frozen hash. No case, assertion, value or executable token changed.
The initial formatter exit2 and original red evidence are retained. Evidence is local; it does not establish live
Kestrel/TLS/control-plane/operator or production acceptance.

The official ASP.NET Core options page was retrieved with normal HTTPS
certificate verification and HTTP200. The web tool returned no usable text.
Actual source and executable tests establish the mixed policy lifetime; an
options documentation reference is not proof of the defect or the fix.

Replay remains openai-transport/v8 | semantic-kernel-json/v10 |
bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec.

Overall: **repository/local contract NOT passed; live production acceptance pending**.
