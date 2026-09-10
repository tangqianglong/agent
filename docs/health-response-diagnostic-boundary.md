# Public health response diagnostic boundary

The anonymous health responses at /health/live,/health/ready,and /health no longer
serialize arbitrary HealthReportEntry.Description values. Framework health checks
can copy a thrown exception message into Description;checks can also explicitly
return sensitive descriptions while Healthy,Degraded,or Unhealthy. Omitting the
Exception and Data JSON fields alone did not prevent that disclosure.

## Public vocabulary and compatibility

Per-check descriptions now come from a finite status-based vocabulary:Health check
is healthy,degraded,or unhealthy. Unknown status uses a fixed unavailable message.
The four existing coordinator reasons(deadline,aggregate failure,application
stopping,and waiter capacity)are preserved exactly through a finite allowlist.
That allowance requires the reserved readiness-coordinator name,Unhealthy status,
no exception,and an exact known reason. Near matches and arbitrary suffixes are
not reflected. This is an allowlist of safe text,not proof of check provenance.

The response schema,correlation ID,check names,status values,and durations are
unchanged. Readiness still returns503 for Degraded/Unhealthy;the framework liveness
status mapping is unchanged. Cache prevention and security headers remain intact.
Rich descriptions are intentionally no longer a public diagnostic API contract;
consumers should use the existing status fields,not parse human-readable messages.

Internal reports are not mutated;their descriptions,exceptions,and data remain
available to trusted server-side consumers under their existing policies. This
change does not audit or sanitize private logging/storage. Registration names and
latencies remain public:operators must not embed credentials or private identifiers
in check names. It does not bound total response size across arbitrarily many
checks;it removes arbitrary description text/length from the public projection.

No readiness admission,lifecycle,deadline,lease,authentication,or HTTP status policy
was relaxed. The coordinator merely exposes its finite existing reason catalog.
Existing readiness endpoint tests remain unchanged,including exact fixed reasons.

## Executable evidence(round583,2026-09-10)

32additive tests were formatted and frozen before production edits:
SHA256:4c8d36b3a8b9f72e1d150a3f73b669c3e09e5e3ce10bc3b6a521fc04a60390e6.
Baseline:6passed/26failed. All32identical tests pass after the fix.
The failures included22private-marker disclosures and4allowlist-shape mismatches.

Two unchanged controls invoke the installed framework HealthCheckService and prove
that synchronous/asynchronous thrown messages become report descriptions. Fifteen
HTTP cases exercise that service,production middleware/writer/readiness endpoints,
and all three paths using an isolated in-memory TestServer. They cover thrown
checks and explicit Healthy/Degraded/Unhealthy diagnostics,correlation,cache/header
protection,and unchanged status mappings. Six writer cases cover all status values
with/without exceptions,16KiB descriptions,private Data,and internal-report integrity.
Four controls preserve fixed coordinator reasons;five cases reject inappropriate
name/status/exception/message shapes. All sensitive values are synthetic canaries.

Selected integration:172passed,0failed,0skipped,including the32new cases. Release
solution build:0warnings/errors;verify-only format passed. This is not a full-suite
run. The new HTTP fixture does not run full Program or use real sockets,SQL,external
services,or fixture directories. Live ingress/cluster acceptance remains pending.

Microsoft's primary DefaultHealthCheckService source was retrieved via normalTLS
HTTP200;the receipt records URL,content hash,and relevant diagnostic projection
lines without retaining a source snapshot. The mutable main-branch reference is
explanatory;installed-runtime behavior is established by executable controls.

Historical full.NET20failures/532NotExecuted,Round581's separate4disposal failures,
and the unadopted worker's21parser failures remain unresolved. Prior denials remain
in force. No user/CRM files,Replay tuple,or existing fail-closed contracts changed.

Replay:openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec

**repository/local contract NOT passed; live production acceptance pending.**
