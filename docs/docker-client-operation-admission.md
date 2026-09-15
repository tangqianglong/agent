# Docker client operation argument admission

## Contract

`DockerClientInvocationPolicy.CreateInvocation` admits the operation vector before
resolving TLS material or executable identity. It reuses the native transport
boundary in `CommandArgumentPolicy`; it does not introduce a second argument policy.

The admission order is:

1. Preserve the existing null-argument, working-directory and profile guards.
2. Read the caller's `Count` once, reject negative or over-limit counts, and capture
   the bounded indexed values. Validate that captured vector before identity providers.
3. Revalidate TLS material for the explicit mutual-TLS profile, then executable
   identity, using the existing providers and their existing failure behavior.
4. For the inherited profile, return the captured operation vector. For explicit
   mutual TLS, prepend the same 11 global arguments in the same order, append the
   captured values and validate the complete vector before returning an invocation.

The native transport limits apply to the complete invocation, including the explicit
prefix: at most 256 arguments, 4,096 UTF-16 code units per argument and 16,384 UTF-16
code units in aggregate. Consequently, the explicit profile can hold at most 245
operation entries, and its prefix consumes part of the aggregate character budget.
Null entries, embedded NUL and malformed UTF-16 are rejected. Well-formed non-NFC
text, empty strings, quotes, spaces, duplicate values and order are preserved.
Invalid operation vectors throw `ArgumentException` naming `operationArguments`
without echoing argument contents; the original null-list guard remains unchanged.

No caller enumeration is consumed. At most one caller Count and 256 indexed reads
are requested. Provider callbacks or caller mutations after capture cannot replace
these captured string values. This is detachment from the source, **not** a promise
that the array/list returned to an invocation recipient is generally immutable, nor
an atomic snapshot against concurrent mutation during indexed reads. Arbitrary
Count/index implementations can still block or throw; this is not a producer timeout.

For a primitive-invalid operation vector, no identity provider is called. A valid
operation vector that overflows only after prefixing is rejected after identity
revalidation and before an invocation is returned. Existing provider failures remain
fail-closed. Explicit mutual TLS still has `ClearEnvironment: true` and no supplied
environment variables; inherited-profile environment behavior is unchanged.

This repair does not change option snapshotting, TLS material storage, identity
providers, process execution, deployment configuration, authorization, or Replay:

`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`

## Verification on September 15, 2026 (round 701)

`DockerClientOperationAdmissionTests` contains 46 frozen cases:

- 16 primitive-invalid cases across both profiles, including dishonest negative and
  `int.MaxValue` Count, oversized vectors/strings and invalid transport text.
- 6 divergent, throwing or bounded-poison enumeration cases that must use indexing.
- 3 identity-provider mutation cases and 2 post-return source-alias cases.
- 8 exact-boundary and raw-text preservation controls.
- 2 combined-prefix overflow cases.
- 3 identity-failure controls, 2 existing-context-guard controls and 4 producer
  Count/index exception cases.

Against pristine production, the frozen suite produced **32 failed / 14 passed**
at 10:36:26-10:36:29 UTC. After the production-only repair, the same frozen suite
produced **46 passed**, with 46 unique displayed case names and 46 structured
observations at 10:46:08-10:46:11 UTC. The observations confirm no caller enumeration,
primitive rejection before providers and combined overflow after revalidation.
The fixed poison enumerator throws on its 34th MoveNext rather than running forever.
These new tests use in-memory identities and exercise only the invocation factory:
no native child, Docker daemon, file or certificate-store operation is performed.
They are not live TLS or supply-chain attestation.

The first preparation build failed with six CS8852 diagnostics because the new test
fixture assigned init-only option properties after initialization. One pre-freeze,
fixture-only correction moved those assignments into the initializer; assertions and
oracles were unchanged. Freeze revisions: zero. Subsequent full Release builds passed;
the post-repair solution build reported zero warnings and zero errors. The frozen test
SHA-256 is `4775dc20a5bee604cc814c79453ee778050010efd6c057655db5d3fb9ff124a5`.

The mandatory NuGet direct/transitive vulnerability audit passed for the same 23
cached-asset projects, with no reported vulnerable packages and unchanged asset
hashes. `NuGetAudit=true`, audit mode `all`, severity `low` and warnings-as-errors remain
intact. Advisory-feed freshness is **UNATTESTED**; a cached audit is not a fresh-feed
attestation.

Targeted related regressions passed: 846 unit cases across 16 actual test classes
and 86 integration cases across two classes, with no failures or skips. The unit
selection included 17 class filters: `DockerCaptureInspectPresenceTests` has no
separate class because that file extends `ExecutionBackendTests`, which was included.
The integration selection covered `DockerDaemonHealthCheckTests` and
`DockerAdmissionLogTransitionRecoveryTests`, not live-daemon acceptance. Together
with the 46 new cases, this round verified 978 distinct displayed cases. This is a
focused regression selection, not a rerun of every inherited test or historical skip.

All nine unchanged repository Gates passed: text hygiene, SDK identity, NuGet restore
boundary, production-validation shell contract, release shell contract, Replay
preflight, release production gate, Kubernetes production contract and Azure Key Vault
verifier runtime contract. No Gate source, workflow or audit policy was modified.
These are local contract checks, not successful live CI or deployment acceptance.

## Evidence and acceptance limits

Archive preparation was refused and was not retried or bypassed. This round retains
no raw test log, TRX, sealed manifest or new archive/report directory. Test/build
output was checked in memory and surfaced through tool output; this source document
is a summary, not a replacement sealed evidence package. The completed round-700
archive and pointer were not modified. No fresh round-701 attestation of the inherited
11,765 raw test identities, outcomes, projects or assemblies is claimed.

Official-source web queries returned no usable displayed content; repository code
and executed tests are the basis for this change. No external source was quoted or
used as an attestation.

Scoped conclusion: **repository/local contract passed; live production acceptance pending**.
The full production objective remains active: **repository/local contract NOT passed; live production acceptance pending**. This factory repair does not resolve historical TLS, operator disposal,
catalog freshness, lease, worker or other excluded/unadopted failures. Real
GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR and operational acceptance remain pending.
