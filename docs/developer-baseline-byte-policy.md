# Developer baseline byte-policy admission

`DeveloperSessionBaselineFingerprintProvider.ComputeAsync` captures the per-file
and aggregate byte limits once at invocation admission, alongside the existing
file-count and tree-entry limits. It validates all four values as positive before
filesystem checks, traversal or buffer rental. An empty workspace and zero-length
files no longer bypass invalid byte-policy rejection.

Invalid byte limits now throw `ArgumentOutOfRangeException` with the captured
value, consistent with invalid traversal limits. This intentionally changes invalid
byte-policy handling: formerly some inputs returned a digest and other inputs
threw `IOException` only after rental/opening. For valid positive limits, oversized
files and manifests still throw the existing `IOException` with unchanged messages.
Exact limits remain inclusive. Each new invocation captures current settings;
this is not constructor-lifetime caching.

Later writes to either byte option cannot expand or reduce that invocation's
admitted limits. A stricter live setting takes effect on the next invocation,
not by revoking one already admitted. The four reads are sequential, **not an
atomic multi-field snapshot**. This does not implement global AgentOptions
ownership, policy-generation fencing, or external configuration rotation.

## Regression evidence

The new `DeveloperBaselineBytePolicyTests` exercise the real `ComputeAsync`
implementation through its existing injectable `ArrayPool<byte>` constructor.
The rental callback changes policy after capture and traversal but before file
reads, without sleeps, threads, a filesystem race, or a new production seam.

- Invalid zero/negative byte limits with empty, zero-length and nonempty inputs:
  reject before rental; public and existing internal constructors agree.
- Relaxation after capture: cannot admit input above the original positive limit;
  the next invocation of the same provider uses the relaxed setting.
- Tightening after capture: preserves the current admitted policy; the next
  invocation revalidates invalid settings or enforces the smaller positive limit.
- Independent `developer-session-baseline/v1` manifests, inclusive byte edges,
  minimum positive budgets, original cancellation token and full rental clearing.

Pristine production: **42 cases = 32 Failed / 10 Passed**. All failures were
reviewed, including those that previously rejected too late or with a different
exception rather than returning a digest. The identical frozen cases pass after
the production repair. Tiny fixtures use GUID ownership, marker/canary validation,
allowlisted file names, ancestor/link checks and nonrecursive cleanup.

The hashing/framing/schema, byte-read helper, link-admission rules, checked byte
sum and buffer-erasure contract are unchanged. No native append/link-swap race,
blocked-I/O interruption, atomic file custody or live production result is proved.
The Replay tuple is unchanged. Microsoft options-lifetime documentation and the
pinned dotnet/runtime v10.0.0 argument-validation implementation informed review;
this class does not use or claim `IOptionsSnapshot` framework semantics.

Scoped conclusion: **repository/local contract passed; live production acceptance pending**.
This scoped result is not acceptance of the complete repository or deployment.
