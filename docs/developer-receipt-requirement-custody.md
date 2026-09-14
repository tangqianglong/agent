# Developer receipt requirement custody

## Owned issuer policy

`DeveloperToolExecutor` captures
`AgentOptions.RequireAuthenticatedDeveloperVerificationBeforeFinish` once at
construction, after the existing command-policy validation. Both command
(build/test) and final-patch (getDiff) receipt creation use that readonly value.
A caller retaining and changing the original options object cannot change an
existing executor's authentication requirement.

This is a receipt-issuer configuration boundary, not a new signature algorithm,
receipt schema, finish policy, authorization endpoint or global options snapshot.
Other consumers and other mutable `AgentOptions` properties require separate
review. Callers must keep configuration stable during construction; no atomic
snapshot across concurrently mutated properties is claimed.

## Failure closed; compatibility explicit

For an executor constructed with authentication required:

- Unavailable signing capability fails with the existing sanitized
  `DeveloperReceiptSigningUnavailableException`.
- The existing classified runtime failure set (`InvalidOperationException`,
  `CryptographicException`, and
  `DeveloperReceiptAuthenticationProviderUnavailableException`) retains the
  same fail-closed behavior whether capability checking or signing fails.
- No unsigned compatibility receipt is returned as a fallback, including when
  the original options flag is changed while a build/test command is awaiting.

For an executor constructed with authentication optional, the existing unsigned
v2 fallback remains available for those failures even if the external options
object is subsequently changed to require authentication. This is intentional
instance-scoped configuration, not a supported hot-reload switch. To change a
running deployment's security policy, instantiate a new coherently configured
executor and its related policy services; mutating one shared object does not
retroactively upgrade existing instances or their receipts.

A capable signer still issues authenticated v3 receipts in either mode. The
capability is checked at use time, not captured at construction: signer outage,
revocation and recovery signals are not frozen. Receipt authentication domains,
subjects, binding hashes, workspace snapshots, patch-set identities and
signatures remain produced by the existing protocols without alteration.
Cancellation and unclassified errors propagate unchanged instead of becoming
unsigned fallback receipts. Existing local snapshots inside each receipt helper
already protected mutations made during the signer callback; those cases are
retained as controls, not described as newly repaired regressions.

## Reproducible local verification

`DeveloperToolReceiptRequirementCustodyTests` exercises public tool-session and
execution APIs with a tiny synthetic source file, real snapshot/binding
protocols, a fake dotnet tool and fake authenticators:

| Cases | Purpose |
| --- | --- |
| 64 | Both policy directions after construction/open and across a real suspended build/test await; unavailable capability, capability error, synchronous crypto error and asynchronous provider failure |
| 3 | Separate executors retain separately captured requirements from the same caller-owned options object |
| 24 | Unchanged required/optional policies preserve classified failure behavior |
| 12 | Already-supported callback-time local snapshots remain stable |
| 6 | Available signer produces v3 receipts with unchanged core bindings and the correct domain |
| 6 | Cancellation during genuinely suspended asynchronous signing propagates |
| 6 | Unclassified signer errors propagate unchanged without fallback |

The 121 test cases are frozen before the production repair. On the unchanged
parent, 67 regressions fail and 54 controls pass. The repaired implementation
must pass the identical frozen cases. Build restores then builds; test calls only
test; getDiff uses a real edit of the synthetic candidate and verifies the final
patch receipt. The original synthetic source remains a canary.

Fixture cleanup preflights the exact GUID-owned canonical directory, ownership
marker, ancestors and all entries for reparse points. No repository copy, real
Git/dotnet command, SQL lifecycle, KMS call or live signing key is used. A valid
session identity is attached locally; this is issuer-path coverage, not durable
SQL lifecycle acceptance or cryptographic certification. Stub signatures are
explicitly synthetic and the stub verifier refuses use.

## Unchanged acceptance boundaries

The patch adds only an owned scalar requirement and redirects the two existing
policy reads. Command dispatch, journal/fencing, signing provider behavior,
workspace lifecycle, finish-consumer policy and all receipt protocols remain
unchanged. No denied lifecycle work is incorporated.

Replay remains:

```text
openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec
```

Keep the existing direct and transitive NuGet vulnerability audit, inherited
exact test outcomes/projects, unchanged static gates and explicit live-acceptance
requirements. Cached audit success does not independently attest advisory-feed
freshness. Official options documentation search yielded no usable content in
this round; no newly adopted external code or fresh online verification is
claimed.

A passing local scope is only `repository/local contract passed; live production
acceptance pending`. The overall repository contract and real production
acceptance remain pending; this narrow repair does not resolve historical
failures or certify GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR environments.
