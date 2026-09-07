# Operator startup admission deadline

`AgentCommandApprovalOperator:StartupTimeoutSeconds` is a separate, per-startup
cooperative budget, default **90 seconds**, allowed range **1..120 seconds**.
The API options pipeline validates it. Direct enabled validator use also checks
the bound before reading isolated SQL configuration. A disabled direct validator
still returns without inspecting configuration, budgets, or cancellation.

The setting is snapshotted when each enabled startup begins. It is not the
5-second query or 15-second decision budget. The existing SQL permission command
retains its 60-second command timeout; neither its SQL nor least-privilege rules
change. The new budget starts before configuration/connection work and covers:

1. Isolated SQL connection open (including failed-open disposal).
2. The entire permission query and every result-set validation.
3. Reader/command/connection asynchronous cleanup.
4. Required central credential revocation coverage validation.

The validator awaits the whole operation, including cleanup, then samples
cancellation again. Late success cannot authorize startup. Caller cancellation
has priority and uses the original caller token; internal deadline expiration
fails startup with a sanitized `InvalidOperationException`. Both paths omit raw
inner exceptions because host startup diagnostics must not disclose SQL or
configuration secrets. Existing non-cancellation permission rejections and
connection/configuration redaction remain unchanged. There is no retry,
background admission, detached timeout-return work, SQL write, or inferred
successful permission/coverage check.

This is **not a hard process-termination deadline**. Synchronous configuration
providers, SqlClient and disposal may take longer to return after cancellation.
The cancellation sample is not atomic with host admission. An uncooperative
provider must not be advertised as forcibly stopped by this mechanism.

## Deployment

The checked-in API config and Kubernetes ConfigMap set 90 seconds explicitly.
The existing API startup probe has period 5 seconds / failure threshold 30
(nominal 150-second allowance), left unchanged. That probe is not a promise of
host startup completion: all hosted services, dependency slowness, cleanup,
probe scheduling and shutdown consume time. Validate the complete workload in
the actual cluster; do not increase probe allowances to mask failed admission.
This setting does not replace a deployment-wide startup policy.

## Verification boundaries

Local tests use real SqlClient against a loopback TDS PRELOGIN blackhole to
prove startup-open cancellation and original caller token handling. Separate
private-wrapper tests model permission, connection cleanup and coverage
completion; they are not real SQL permission or revocation acceptance. API
configuration tests prove bounds but deliberately remove external hosted
services. Existing live SQL tests are retained with their existing skips.

Official references: Microsoft .NET options validation, HostOptions startup
timeout, CancellationTokenSource cancellation, and SqlConnection.OpenAsync.
Captured official responses and hashes are under
`F:\kakou-agent-generated-archive-20260902\security-and-research\round420-operator-startup-deadline-20260906`.

Stage: **repository/local contract NOT passed; live production acceptance pending**.
Windows TLS failures and real SQL / Kubernetes / OIDC / registry / signing
acceptance are not resolved by this startup change. Replay tuple is unchanged.
