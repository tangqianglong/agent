# Source lock identity policy lifetime

Both ProjectLockProvider (process-local/development) and SqlServerProjectLockProvider
(distributed/production) now capture SourceMutationLockOptions.IdentityMode at
construction. A provider no longer rereads a mutable shared options object on each
acquisition. Previously, mutating that object could move later requests into a
different lock namespace while an existing lease remained held, disable Explicit
identity admission, or revive a provider originally constructed with an invalid mode.

## Scope and invariants

The captured mode belongs to one provider lifetime. New instances adopt their own
construction mode; this is not coordinated hot reload. Changing modes still requires
draining older Workers before starting work under the new namespace. A replacement
provider does not make locks held by an older mode mutually exclusive automatically.
No atomic snapshot of concurrently mutated options, global policy snapshot across
all consumers, or new external configuration-mutation route is claimed. The
reproduction is in-process option drift, not an observed remote exploit.

Path canonicalization, repository-root lifting, Windows casing, Unicode identity
normalization, source digest preimages, local key prefixes and SQL resource prefixes
are unchanged. Missing/malformed Explicit identities and invalid captured modes
remain fail-closed. Invalid modes retain their existing acquisition-time rejection;
no public default or constructor admission policy was changed. The existing SQL
acquisition/cleanup timeout snapshots, dedicated non-pooled sessions, SQL protocol,
ownership probes, lease loss, disposal, cancellation and startup validators are
unchanged. This does not modify the separate operator-revocation source or repair
its unresolved disposal races.

## Executable verification (round582, 2026-09-10)

Thirty additive SourceLockPolicyLifetimeTests were formatted and frozen before the
production changes. Baseline:6 passed/24 failed. After the two-provider fix, the
identical file passes all30 cases. Coverage includes Path/Explicit/same/invalid-mode
mutations, a real held process-local lease and a pending second acquire, unchanged
SQL resource/timeout dispatch, missing/empty/control-character identity rejection,
invalid captured modes, new provider adoption, and null-options controls.

Local serialization uses real provider leases and synchronous fixture boundaries,
not sleeps or timing guesses. Red-path cleanup awaits owned acquisition tasks and
disposes even an incorrectly admitted lease. SQL tests use the existing internal
session-factory seam to record resource/timeout arguments and stop before database
I/O. They prove production resource selection, not real SQL mutual exclusion or
lease recovery. No socket, database, Git process or fixture directory is created.

Selected integration:243 passed/4 real-SQL NotExecuted (247 total, includes the30
new cases). Selected unit:13 passed. The four skips still require a configured live
SQL test environment. Neither these skipped tests nor the factory boundary count
as SQL production acceptance. Build/format, static Gates and direct/transitive NuGet
audit receipts are retained in the classified round-specific evidence directory.

## Reference and overall acceptance

Microsoft's primary sp_getapplock documentation identifies the resource name as part
of application-lock identity. A normal-TLS200 retrieval and content hash are recorded
in PRIMARY-REFERENCE.json; no document snapshot is stored. Source and executable
tests, not that documentation alone, establish this policy-lifetime defect.

Historical full.NET20 failures/532NotExecuted, the separate four disposal regression
failures, and the unadopted Node worker's21 parser failures are unresolved. No full
suite or live GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance is claimed.
Replay remains:
`openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

**repository/local contract NOT passed; live production acceptance pending.**
