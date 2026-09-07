# SQL cleanup-dispatch alert policy

`sql-cleanup-dispatch-alert-policy.json` is the vendor-neutral, versioned production alert contract for the process-wide SQL project-lock cleanup dispatcher. It deliberately is not part of the Kubernetes base kustomization: the base exports metrics over mTLS OTLP and does not require Prometheus, a Prometheus Operator CRD, or any vendor-specific alerting API.

An environment adapter must map the two exact OTLP instrument identities into its query language, preserve cumulative-counter semantics and the fixed `phase=release|session-dispose` values, and prove that a 60-second export interval can satisfy the declared windows. The adapter must separately alert when the gauge/pipeline is silent beyond 180 seconds; missing telemetry must not be rendered as healthy.

The contract is enforced by `tools/ci/validate_observability_alert_policy.py` and mutation tests. Backend-specific rules are deployment evidence and must not be added to the base until their metric-name translation, collector topology, authentication, tenancy, and CRD/API versions are reviewed.

This policy is operational pressure telemetry only. **The metric is not a SQL release receipt.** Follow the linked runbook and use SQL authority to establish whether a session or lock actually remains.

## SQL deadlock retry and exhaustion policy

`sql-deadlock-retry-alert-policy.json` is the backend-neutral production contract for the API and Worker SQL Server deadlock retry path. It fixes the `CodingAgent` meter `1.0.0`, 60-second cumulative export, a closed set of twelve `component` values, attempts `1..10`, and a critical alert for any retry exhaustion. Telemetry silence beyond 180 seconds is `not-healthy`; a backend adapter must prove its exact OTLP name translation and missing-data behavior.

The retry counter and delay histogram are emitted only after the bounded delay completes and another database-only attempt will start. The exhaustion counter is best effort and cannot replace the terminal SQL exception even if an in-process listener fails. These metrics are not commit, rollback, lock-release, durable-settlement, or safe-replay receipts. An unknown commit outcome requires authoritative reconciliation and must never be automatically replayed. Endpoint, server, database, user, tenant, job, session, request, SQL text, exception number/message, and free-form attributes are prohibited.

## Telemetry pipeline health policy

`telemetry-pipeline-health-policy.json` is the backend-neutral, versioned health contract for the complete OTLP path. It requires four signal planes: application self-diagnostic/drop counters, the independently shipped local process log, Collector internal telemetry, and backend ingest/query freshness over `coding_agent.opentelemetry.pipeline.heartbeat` for both `coding-agent-api` and `coding-agent-worker`.

The application counters share the same OTLP metrics path that may be failing, so they cannot self-prove delivery. An environment adapter must therefore pin its Collector distribution/version, map every application and Collector metric into the backend query language, route the process log independently, treat silence after 180 seconds as `not-healthy`, self-monitor the alert engine and notification route, and attach synthetic-fault evidence. Collector queue/export metrics do not prove backend queryability, while the heartbeat proves only the application metrics path and not trace completeness, durable queuing, reliable delivery, or exactly-once.

Like the SQL policy, this base remains independent of Prometheus and Prometheus Operator CRDs. Backend-specific rules remain environment evidence until their metric-name/resource translation, authentication, tenancy, alert windows, missing-data behavior, notification route, and fault injection results are reviewed.

## Collector persistent queue and retry policy

`collector-reliable-delivery-policy.json` is the backend-neutral production adapter contract for Collector reliable delivery. This repository intentionally does not deploy a Collector; each environment must pin the exact distribution, version, image digest, rendered-config digest, and component inventory, then use a persistent sending queue backed by the audited `file_storage` component for both metrics and traces.

The adapter must explicitly size `queue_size`, `num_consumers`, `sizer`, `block_on_overflow`, and `wait_for_result`; configure retry with a finite positive `max_elapsed_time`; use a dedicated encrypted persistent volume with bounded `max_size`, `fsync`, least-privilege ownership, capacity alerts, and a reviewed corruption/compaction/recreate boundary; and monitor enqueue failures, permanent send failures, retry exhaustion, queue pressure, storage failures, and Collector telemetry silence over a route independent from the application OTLP path.

Persistent replay is only at-least-once and can create duplicate telemetry. Queue admission failures happen before exporter retry, permanent errors are dropped without retry, and Auth-extension context is not persisted with queued requests. The policy therefore forbids exactly-once and backend-receipt claims and requires live synthetic-fault evidence before production acceptance.

## Trace-context-only propagation boundary

The application explicitly installs the W3C trace-context propagator before provider creation. It preserves `traceparent` and `tracestate` but neither extracts nor injects arbitrary `baggage`. Startup validation also rejects `OTEL_RESOURCE_ATTRIBUTES`, `OTEL_SERVICE_NAME`, and `OTEL_PROPAGATORS` so environment shadowing cannot replace reviewed resource identity or re-enable baggage through future SDK/auto-instrumentation wiring. Error messages name offending variables without echoing their values.

Environment acceptance must additionally prove that auto-instrumentation, service meshes, sidecars, and gateways do not add baggage outside the application. A non-secret live canary must retain trace correlation while remaining absent from outbound baggage and backend resource attributes. Repository tests do not replace that wire-level acceptance.


## Listener connection admission alert policy

`listener-connection-admission-policy.json` is the vendor-neutral production alert contract for the independent public, management, and operator listener budgets. It fixes the exact `CodingAgent.ListenerConnections` meter, three application instruments, reviewed per-plane limits, low-cardinality `plane`/`outcome` and operator `reason` values, cumulative-counter increase/rate semantics, utilization thresholds, multi-window public rejection alerts, immediate critical management/operator capacity alerts, three operator security-reason alerts, and a fail-closed active-gauge stale-series alert.

An environment adapter must map the exact OTLP identities into its backend, preserve only `plane=public|management|operator`, `outcome=accepted|rejected`, and `reason=connection_limit|server_name|client_certificate`, self-monitor the alert engine, use a notification route independent from the application OTLP path, and retain reason-specific live synthetic-fault evidence. The 60-second export interval must fit every declared evaluation window; missing telemetry is `not-healthy`. Request, path, host, SNI, remote IP, tenant, connection identity, certificate identity/fingerprint, credential, exception, and free-form labels are forbidden.

The sparse security-rejection counter legitimately has no series before a matching event, so it has no standalone stale-series alert and its raw cumulative total is never thresholded. Telemetry silence is detected by the always-observed `coding_agent.listener_connections.active{plane}` gauge. Like the other base policies, this contract remains Prometheus-independent and does not require any vendor CRD. These metrics do not release or authorize connections, prove listener health or identity, or attribute an attack. Backend rules and live notification/fault evidence remain environment acceptance artifacts.

## Namespace ResourceQuota saturation and drift alert policy

`namespace-resource-governance-alert-policy.json` is the backend-neutral production alert contract for the canonical `coding-agent-system/coding-agent-namespace-budget` ResourceQuota. It binds the stable kube-state-metrics `kube_resourcequota` source, exact `namespace`/`resourcequota`/`resource`/`type` dimensions, canonical hard values, duplicate-scrape reduction, used-to-hard warning/critical/full/exceeded thresholds, exact protected-state checks, hard-value drift detection, and a 180-second missing-telemetry critical condition.

The repository deliberately does not ship a backend-specific rule or kube-state-metrics deployment. Each environment must pin the kube-state-metrics image/configuration, prove ResourceQuota collection is enabled, map and normalize every quantity/resource name, self-monitor the alert engine and independent notification route, and retain synthetic warning/critical/full/exceeded/drift/silence evidence. Zero-hard NodePort/LoadBalancer keys and the single canonical ResourceQuota/LimitRange counts are never divided; they use exact protected-state checks.

`status.used` describes observed namespace usage, not node/scheduler/storage/network/SQL capacity and not an admission-rejection receipt. Alerts must never mutate ResourceQuota or LimitRange. Backend adapter and live notification evidence remain required; missing telemetry is `not-healthy`.

## Authoritative reaper outcome alert policy

`reaper-outcome-alert-policy.json` is the backend-neutral production contract for command-approval expiry and retained Git reference reconciliation outcomes. It fixes the exact `CodingAgent` counters, finite outcome sets, the reviewed command-approval SQL `THROW` numbers `51220..51227`, 60-second cumulative export, five critical failure alerts, and fail-closed telemetry silence handling. Backend adapters must preserve the exact attribute allowlists, map cumulative increases correctly, route notifications independently, and retain synthetic integrity/sweep/manual-recovery plus silence evidence.

Both runtime call sites use failure-isolated recording wrappers. A hostile in-process `MeterListener` cannot stop later candidates, replace a durable exception, or alter SQL/Git authority. These counters are not expiry, requeue, deletion, commit, lock-release, or recovery receipts; use the durable ledger and compare-and-delete state for diagnosis. Repository validation does not prove target backend translation or paging. **repository/local contract passed; live production acceptance pending**.


### Durable external-cleanup cancellation lifetime

The executor recognizes its logical deadline by task identity, not by backend exception type. A backend-local `TimeoutException` or `OperationCanceledException` that wins the race is `failure`, not `timeout`. A deadline requests cancellation with `CancelAsync` without joining cancellation callbacks on the verified-receipt path.

The cleanup token source stays alive until both the cleanup task and asynchronous cancellation callbacks settle. Late faults from either owner are observed before disposal; a logical deadline does not prove cleanup or callback completion. A blocked callback or non-cooperative backend can retain this state indefinitely. The cancellation-lifetime contract alone provides neither a global external-cleanup backlog bound nor isolation from blocking synchronous cleanup telemetry observers; measurement-callback isolation is supplied separately by the collection-only counter described below.

A verified receipt remains authoritative; cleanup failures never authorize redispatch, guessed-identity deletion, or recovery. Use the existing workspace sandbox/reconciliation fallback and require exact-match deletion with post-delete NotFound evidence. Repository fixtures exercise the real executor with local test dispatchers, not live Docker/SQL deletion or OTLP acceptance. **repository/local contract passed; live production acceptance pending**.

### Durable external-cleanup metric collection isolation

External-cleanup recording adjusts only three fixed, overflow-safe atomic totals. Measurement callbacks run only during observable collection, never on the verified-receipt or cleanup-token disposal path. The private ObservableCounter preserves `coding_agent.command_external_cleanup.attempts`, `{attempt}`, the sole `outcome=completed|failure|timeout` attribute, and the Cumulative LongSum export contract. No per-event telemetry queue, timer, or background task is introduced.

Collectors see all three series including zeros. Reads never reset totals; separate reads are not a transactional snapshot, and process restart resets these nondurable counters. Isolation starts after instrument initialization and does not promise collector/exporter health, global external-cleanup admission, forced cancellation, or live deletion/OTLP acceptance. Reconciliation instruments remain synchronous. Telemetry silence remains not-healthy; counters never grant deletion or redispatch authority. **repository/local contract passed; live production acceptance pending**.

### Durable external-cleanup retained-state admission

At most 64 external-cleanup reservations are retained per process across executor instances. The default gate is shared across the process and independent of ProcessRunner's cleanup-capable execution gate. It attempts immediate acquisition without queuing capacity waiters; it is not a fairness or zero-latency guarantee under lock contention. Acquisition occurs only after an authoritative verified receipt and exact external identity are available, before scheduling external cleanup.

Capacity exhaustion starts no cleanup task and allocates no cleanup token source or deadline timer. The already verified receipt is returned unchanged; the existing fixed `failure` outcome is recorded so saturation is not reported as successful cleanup. The existing critical external-cleanup-failure alert also covers these refused attempts. It cannot distinguish saturation from backend failure by this metric alone. Operators must investigate persistent failure/timeout signals, telemetry silence, worker health and authoritative cleanup evidence; metric totals cannot authorize deletion or redispatch. Workspace sandbox cleanup/reconciliation remains the durable fallback, not a promise that a refused attempt was retried or that a remote resource was deleted.

The reservation remains owned until both the cleanup task and asynchronous cancellation callbacks settle. Ownership transfers exactly once to the settlement observer; the receipt path cannot release late work's reservation. Token disposal and release occur after joint settlement even for late faults; a backend-local exception is still failure, not a deadline. A permanently uncooperative owner may retain its slot indefinitely, but later receipts cannot create an unbounded in-process cleanup backlog.

This is not a cluster-wide or remote-resource count limit. It does not cap the command dispatch rate, arbitrary backend-created subtasks, external orphan accumulation, or deployment replica count. It does not force completion or make restart safe deletion authority. A restart resets the in-memory budget; old remote work still requires exact-identity, ownership/fencing and durable cleanup verification. Local bounded-admission fixtures do not establish live Docker/SQL/Kubernetes cleanup or recovery acceptance. Reconciliation measurement callbacks and first instrument publication remain outside this isolation guarantee. **repository/local contract passed; live production acceptance pending**.

## Durable command reconciliation and cleanup alert policy

`durable-command-lifecycle-alert-policy.json` is the backend-neutral production contract for durable command reconciliation and verified-receipt external cleanup. It fixes the exact `CodingAgent` counter/histogram identities, finite reconciliation and cleanup outcome sets, cumulative 60-second export, critical identity-conflict/cleanup-failure/cleanup-timeout alerts, warning reconciliation-unavailable alert, and fail-closed telemetry silence handling.

`command-process-settlement-alert-policy.json` is the backend-neutral production contract for bounded Worker CLI termination, output-drain, and cleanup settlement. It fixes the exact private counter identity, eight finite outcomes, cumulative 60-second export, critical termination/output-drain/cleanup failure alerts, a warning output-read-limit alert, and telemetry silence as `not-healthy`. Runtime publication is wrapper-only so synchronous observer failures cannot replace process results or skip cleanup. Repository checks do not install backend alerts; **repository/local contract passed; live production acceptance pending**.

The runtime instruments are private and publish only through failure-isolated wrappers. Invalid dimensions and non-finite/negative durations are rejected. A hostile synchronous `MeterListener` cannot replace a reconciled or replayed verified receipt, prevent its durable checkpoint, or turn best-effort cleanup telemetry into execution authority. Backend adapters must preserve the fixed `outcome` allowlists and must not add operation, container, workspace, command, path, identity, exception, message, or free-form attributes.

These metrics are not dispatch, verification, cleanup, deletion, or orphan-removal receipts. Live OTLP mapping, alert-engine behavior, independent notification delivery, real Docker cleanup, and operator response remain target-environment acceptance. **repository/local contract passed; live production acceptance pending**.

## Durable lease-loss authority-convergence policy

`durable-lease-loss-alert-policy.json` fixes the attribute-free `coding_agent.leases.lost` counter for both API and Worker roles, cumulative OTLP export every 60 seconds, and fail-closed telemetry silence. Any increase warns; an increase correlated with `coding_agent.job_cache.terminal_evictions{reason=lease-rejected}` is critical. Job, tenant, principal, worker, lease-owner, fencing-token, status, exception, message, and free-form labels are forbidden. Metrics remain observations only: durable state, owner boundaries, and fencing tokens are authoritative, and live backend mapping/notification evidence is still required.

## Job-run terminal telemetry and admission-capacity policy

`job-run-completion-alert-policy.json` fixes the Worker-only `coding_agent.job_runs.completed` counter and `coding_agent.job_run.duration` histogram, the exact eight-value `status` allowlist, cumulative 60-second OTLP export, and `not-healthy` silence handling. Both instruments are private behind a non-throwing boundary; duration and counter publication are attempted independently. Admission capacity is released before Activity or metric callbacks, so a synchronous hostile observer cannot leak a queue slot, change durable terminal state, or suppress the sibling measurement. Job, tenant, principal, worker, lease/fencing, exception, message, and free-form attributes are forbidden. Backend mapping and live alert delivery remain **repository/local contract passed; live production acceptance pending**.

## Queue-wait telemetry and pre-execution admission policy

`queue-wait-alert-policy.json` fixes the Worker-only `coding_agent.queue.wait` histogram, millisecond unit, sole boolean `lease` attribute, cumulative 60-second OTLP export, and `not-healthy` silence handling. The instrument is private behind a finite, non-negative, non-throwing publication boundary. A synchronous hostile listener before settlement cannot escape managed execution, leak `SlotHeld` or semaphore capacity, or prevent the next admission. Job, tenant, principal, worker, lease-owner/fencing, exception, message, and free-form attributes are forbidden; the metric remains observation only rather than admission or durable claim authority. Backend mapping and live alert delivery remain **repository/local contract passed; live production acceptance pending**.

## Job-submission telemetry and committed-create authority

`job-submission-alert-policy.json` fixes `coding_agent.jobs.created` with unit `{job}` and sole `storage=durable|local`, plus the attribute-free `coding_agent.job_submission.local_admission_unavailable` counter with unit `{submission}`. Both instruments are private and can be reached only through validated non-throwing wrappers. Publish `jobs.created` only after the authoritative create, cache projection, and applicable local queue signal are established. Any local-admission-unavailable delta is critical; telemetry silence beyond 180 seconds is `not-healthy`.

Never use either counter as a durable receipt, idempotency decision, queue signal, admission release, replay authorization, or repair trigger. A hostile synchronous observer must not roll back a committed create, release its slot, orphan its queue signal, or replace the stable queue-full response. Job, tenant, principal, conversation, project, idempotency key, parent job, exception, message, and free-form attributes are forbidden. Backend mapping, alert delivery, and target-environment fault evidence remain **repository/local contract passed; live production acceptance pending**.

### Run-recovery authority

`run-recovery-alert-policy.json` fixes the Worker-only counters for run-finalization recovery, terminal snapshot reconciliation, and finalization/terminal snapshot persistence failures. Export is cumulative OTLP/gRPC over mTLS every 60 seconds; telemetry silence beyond 180 seconds is `not-healthy`. Status, stage, and reason dimensions are closed allowlists, and identifiers, exception details, messages, and free-form dimensions are forbidden. Recovery/reconciliation success metrics publish only after authoritative snapshots commit; failure metrics cannot replace stable typed exceptions. Any snapshot persistence failure or `ManualRecovery`, and sustained recovery churn, is critical. **repository/local contract passed; live production acceptance pending**.

### Notification delivery contract

The listener policy fixes notification identity to `policy_id + alert_id + deployment_environment + cluster + namespace + workload`. Those are alert-routing labels, not new application metric attributes. Pod, instance, replica, container, node, host, SNI, IP, tenant, credential, certificate identity/fingerprint, connection ID, exception, message, and free-form values are forbidden from grouping. Including `alert_id` keeps the connection-limit, server-name, and client-certificate security alerts as separate incidents, while cross-alert-engine-replica deduplication prevents one incident per alert-engine replica.

The vendor-neutral timing contract maps to a 30-second initial wait, 300-second group interval, and 14,400-second repeat interval; the repeat interval must be an integer multiple of the group interval. Resolved delivery is mandatory and the first resolved notification has a 300-second deadline. Storm controls may coalesce repeated observations of one incident, but may not suppress the first firing or first resolved notification. The aggregate operator admission alert may not inhibit a reason-specific security alert, and reason-specific alerts may not inhibit one another.

Target acceptance must inject a same-reason burst, all three reasons concurrently, alert-engine replica failover, notification-route failover, recovery, and a bounded repeat interval. It must retain independent route and alert-engine health evidence and treat missing/unverified delivery as `not-healthy`. Repository validation constrains adapter behavior but does not prove live backend HA, deduplication, notification receipt, escalation, or operator response. **repository/local contract passed; live production acceptance pending**.

### Notification route security boundary

The listener notification contract requires an allowlisted receiver destination pinned by scheme, host, and port; TLS certificate validation; no insecure skip-verify; no ambient proxy inheritance; and no cross-origin redirects. Authentication material must come from a secret file or external secret reference, never an inline value. Rendered configuration and acceptance evidence retain a route digest and secret version identifier without the secret value.

Payloads use a closed allowlist containing only stable incident identity, severity/status, timestamps, and a runbook URL. Network, identity, credential, certificate, exception, message, and free-form annotation fields are forbidden. Delivery uses a 10-second request timeout and bounded retry that preserves incident identity; the receiver must tolerate duplicate delivery after an ambiguous failure. Candidate configuration must pass offline validation, and a rejected reload must retain the last-known-good route. Live receiver TLS, egress, secret rotation, timeout/retry, and invalid-reload drills remain production acceptance work. **repository/local contract passed; live production acceptance pending**.

### Notification DNS and resolved-address SSRF boundary

Round 306 extends the notification route contract beyond URL scheme/host/port review. A reviewed hostname is not sufficient socket-destination proof: every new connection must use the reviewed resolver boundary, evaluate every returned IPv4 and IPv6 address, and require `allResolvedAddressesMustBeApproved=true`. If an answer set mixes approved and unapproved addresses, the adapter must **reject the entire mixed answer set** rather than select a convenient subset.

The transport must dial the exact validated address without a second name resolution and compare the resulting **connected peer address** with that validated address before sending any notification bytes. A pooled connection may be reused only when its peer was validated at establishment. IP literals and non-global addresses need explicit address review; loopback, link-local, and cloud metadata endpoints remain forbidden. DNS rebinding, stale DNS, direct-IP, ambient-proxy, and unchecked connection-reuse fallbacks are forbidden.

TLS SNI, HTTP Host, and certificate hostname validation continue to use the reviewed receiver hostname, never the resolved IP. A same-origin redirect that requires a new connection repeats DNS and address validation. Resolver, egress-policy, or peer-address validation failure is `not-healthy`. Repository validation proves this backend-neutral contract only; live resolver, CNI/egress, receiver, certificate, and fault evidence remain pending.

### Notification message authenticity and replay boundary

Round 307 adds a backend-neutral authenticated-message profile after the Round 305 route and Round 306 socket-destination boundaries. A production adapter or reviewed egress gateway must emit `rfc9421-hmac-sha256/v1`: HTTP Message Signatures with `hmac-sha256`, RFC 9530 `Content-Digest` using `sha-256`, tag `coding-agent-notification/v1`, and the exact covered components `@method`, `@authority`, `@path`, `@query`, `content-type`, `content-digest`, and `x-coding-agent-delivery-id`. The signing key comes from an external secret reference and must differ from the transport authentication credential. The receiver verifies the exact body bytes, digest, signature, key ID, algorithm, tag, and covered components before JSON parsing or processing, using constant-time signature comparison; unsigned or ambiguous multiple-signature fallback is forbidden.

Every signature carries bounded `created`/`expires` parameters and a nonce unique to that HTTP attempt. One opaque `X-Coding-Agent-Delivery-Id` remains stable for the logical delivery across an ambiguous retry, but the retry uses a fresh signature and nonce. The receiver keeps a replay cache for at least 360 seconds and an idempotency record for at least 86,400 seconds: the same delivery ID and digest must `acknowledge-without-reprocessing`, while the same delivery ID with a different digest is rejected. Missing verifier clock, replay cache, idempotency store, or signature verification is `not-healthy`. Repository checks do not prove a deployed signer, key store, receiver, durable replay/idempotency state, synchronized clock, or live tamper/replay drill. **repository/local contract passed; live production acceptance pending**.

### Notification signing-key lifecycle boundary

Round 308 makes the HMAC signing-key lifecycle an explicit part of the Round 307 message-authenticity contract. Every reviewed key ID must be versioned and bind one exact immutable external-secret version. The key/algorithm allowlist is static: a request key ID may neither select an algorithm nor trigger URI, JWKS, secret-store, or other remote discovery. Unknown, retired, and revoked identifiers are rejected without a network lookup. Key values remain forbidden in logs, metrics, rendered configuration, and evidence.

Exactly one active key may sign new messages. A two-phase rotation first installs the new verification key, then activates it for signing; only the prior key may remain as a retiring verifier, so `maximumAcceptedVerificationKeys=2`. The retiring key cannot sign after activation and is rejected after the 360-second overlap. The overlap equals the 300-second maximum signature age plus both 30-second clock-skew margins and does not exceed replay-cache retention. This verification overlap does not permit one request to carry multiple candidate signatures; the existing multiple-signature ambiguity rejection remains unchanged.

Emergency revocation bypasses overlap and rejects the compromised key immediately. Secret-version rollback is forbidden. A failed non-revocation key-set reload retains the last-known-good set, but uncertain revocation state or a failed revocation reload must stop signing and set `failedRevocationReloadMustStopSigningAndBecomeNotHealthy=true`. Repository checks do not prove a real secret store, signer, receiver, rotation controller, revocation feed, synchronized clock, or live recovery drill. **repository/local contract passed; live production acceptance pending**.
## Notification signing-key custody and runtime exposure boundary (Round 309)

The signer must read one exact immutable secret version from an external secret store through a statically bound workload identity. `leastPrivilegeSecretGetOnlyRequired=true` and `secretListWatchOrEnumeratePermissionForbidden=true`: list, watch, enumeration, unrelated-secret access, unversioned reads, and latest-alias fallback are denied. The signer, receiver verifier, and transport credential identities remain separate.

Key material is forbidden in plaintext environment variables, command lines, ConfigMaps, repositories, images, persistent caches, diagnostics, core/crash dumps, plaintext swap/pagefiles, backups, and unapproved exports. It may exist only in signer process memory under `maximumInMemoryLeaseSeconds=300`; expired, rotated, revoked, or shutdown material is discarded and cannot be reused. Audit evidence is limited to key ID, exact secret version, operation, result, and bounded reason code.

A secret-store read failure may retain only an unexpired, known-non-revoked last-known-good key while reporting `not-healthy`; uncertain signer identity or authorization stops signing. Repository validation is not live custody proof. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Notification signing-key generation and strength boundary (Round 310)

The `signingKeyStrengthPolicy` closes the gap between selecting HMAC-SHA256 and proving that its key material is actually strong. Every immutable signing-key secret version must contain independently generated cryptographically secure random material created inside an approved secret-store or cryptographic-module boundary. `minimumEntropyBits=256` and `decodedKeyBytes=32`; empty, short, human-chosen, dictionary-derived, caller-supplied arbitrary text, public/low-entropy-derived, or prior-key-derived values are rejected.

The storage boundary is exact rather than permissive: `storageEncoding=base64-rfc4648-canonical`, canonical padding is required, and whitespace, alternate alphabets, normalization, malformed padding, or a decoded length other than 32 bytes must be rejected rather than repaired. The same key bytes may not be reused across secret versions, deployment environments, tenants, purposes, or the transport credential.

Generation evidence is metadata-only and allowlisted to key ID, exact secret version, algorithm, decoded key bits, generator class, result, and bounded reason code. Key values, ciphertext, hashes, fingerprints, check values, derived authenticators, payloads, and credentials are forbidden. Weak, reused, or unverifiable material uses `invalidWeakReusedOrUnverifiableKeyDisposition=reject-and-not-healthy`. Repository validation does not prove a live random-bit generator, secret-store generation ceremony, entropy source, non-reuse registry, or receiver behavior; `productionAccepted=false` and **repository/local contract passed; live production acceptance pending**.

### Notification signature-base canonicalization and intermediary boundary

`signatureBaseCanonicalizationPolicy` fixes `rfc9421-rfc9651-strict-signature-base/v1` and one `coding-agent-notification` dictionary member. `rawDuplicateDictionaryKeysOrParametersForbidden=true` is evaluated on the raw `Signature-Input` and `Signature` field values before a Structured Fields parser can normalize duplicates. The receiver then requires exact label/member types, consumes the entire field value, rejects unknown signature parameters, and matches the exact ordered covered-component and signature-parameter lists.

`signatureParamsMustBeFinalBaseLine=true` fixes the final ASCII base line, LF separators, and no trailing separator. Covered field components are single-instance and lowercase; request-derived components come from the received target message. `signAfterFinalRoutingAndHeaderMaterializationRequired=true` prevents a signer from authenticating a provisional URI or header set. A rewriting intermediary either preserves every covered byte or verifies and re-signs with a distinct key identity. Parser, component-resolution, or rewrite uncertainty is `reject-and-not-healthy` and remains live acceptance work.

## Strict notification Content-Digest and bounded body contract

`contentDigestVerificationPolicy` uses `rfc9530-rfc9651-sha256-strict-content-digest/v1`: one header occurrence, one parameter-free `sha-256` byte-sequence member, canonical Structured Fields consumption, and exactly 32 decoded bytes. Trailer delivery, `Content-Encoding`, duplicate keys/parameters, unknown or multiple algorithms, and parser normalization fallbacks are forbidden.

Hash exact representation data after transfer-coding removal and before content decoding. Enforce `maximumNotificationBodyBytes=65536` for Content-Length and chunked/unknown lengths with bounded streaming or buffering, and verify both digest and signature before acknowledgement or JSON handling. Any malformed, mismatched, unsupported, oversized, or unverifiable input is `reject-and-not-healthy`.

## Strict notification JSON/media-type/envelope contract

The production signer and receiver must implement `profile=rfc8259-rfc9110-strict-json-payload/v1` in addition to the existing `maximumNotificationBodyBytes=65536`, Content-Digest, and HTTP Message Signature controls. Accept exactly one raw `Content-Type` field whose parameter-free value and signed value are both `application/json`; do not combine duplicates, select a last valid member, strip parameters, or sniff content.

After digest and signature success, decode strict UTF-8 without BOM and parse exactly one RFC 8259 JSON object. Reject invalid UTF-8, comments, trailing commas/data, duplicate object member names at every depth before object materialization, unescaped controls, unpaired surrogates, non-finite/non-grammar numbers, coercion, nested objects, and arrays. Enforce depth 2, 24 tokens, 11 members, 2,048 bytes per string, 4,096 aggregate string bytes, and the shared 65,536-byte body limit before allocation can grow without bound.

The only accepted schema is `coding-agent-notification-envelope-json/v1`, containing exactly the required/allowed 11 fields and no unknown members. The native Alertmanager webhook shape contains nested labels, annotations, and alerts and must never be sent directly to this receiver. A reviewed adapter/egress gateway validates and normalizes Alertmanager input into the closed envelope before digesting and signing it. Any ambiguity, schema drift, direct native payload, or unavailable validation state is `reject-and-not-healthy` before acknowledgement, processing, replay-cache insertion, or idempotency mutation. Repository/local checks are not live receiver evidence; **live production acceptance pending**.

## Restricted-workspace materialization histogram aggregation

`AgentDiagnostics` declares explicit finite bucket advice for `coding_agent.restricted_workspace.materialization.duration`, `entries_observed`, `files_observed`, and `bytes_completed`. The reviewed upper finite boundaries are respectively `900 s`, `250000` entries, `100000` files, and `5000000000 By`; the bytes histogram also includes the exact `512000000 By` single-file production limit. Preserve the ordered boundaries when mapping OTLP streams unless a reviewed backend-specific view is stricter and its rendered configuration digest is captured.

The only dimensions remain `mode`, `outcome`, and `reason` with the closed values documented in Round 318. Never add path, run, workspace, source identity, tenant, principal, exception, message, or payload dimensions. Histogram aggregation is observation only and cannot authorize a copy, prove workspace custody, replace durable recovery state, or repair a failed materialization. Missing streams must be correlated with the pipeline heartbeat and must not be rendered healthy. Repository integration proves the configured OpenTelemetry .NET SDK consumes the advice; collector/backend preservation and live alert behavior remain pending.
## Restricted-workspace materialization alert contract（Round 320）

`restricted-workspace-materialization-alert-policy.json` is the reviewed backend-neutral contract for the five `coding_agent.restricted_workspace.materialization.*` instruments. Adapters must preserve cumulative temporality, the exact `mode` / `outcome` / `reason` tuple allowlist, units, and every explicit histogram boundary from Round 319. In particular, the `512000000 By` single-file and `5000000000 By` total-workspace boundaries may not be collapsed into an opaque terminal bucket.

The required alert conditions are operational failure, security-boundary rejection, configured-capacity rejection, `completed-duration-p99-greater-than-600s`, and completed resource-shape pressure. Completed latency and resource quantiles must never aggregate rejected, failed, or cancelled samples. Missing series is not a healthy zero: evaluate the metric pipeline heartbeat, collector self-observability, rule-engine health, and independent notification route. `bytes_completed` is partial completed copy work only; it is not a source-size, marker, checkpoint, cleanup, or replay receipt.

Validate locally with `python3 tools/ci/validate_restricted_workspace_materialization_observability_policy.py .`. The contract follows the OpenTelemetry Metrics SDK aggregation/view model and Prometheus alerting guidance, but repository validation does not prove a deployed collector/backend mapping or an actual notification. `productionAccepted=false`; **repository/local contract passed; live production acceptance pending**.

## Restricted-workspace materialization live acceptance evidence contract (Round 321)

The backend-neutral alert policy now has a separate live evidence boundary at `deploy/observability/restricted-workspace-materialization-live-acceptance-policy.json`. A protected runner supplies `restricted-workspace-materialization-live-evidence.json` plus the byte-exact SHA-256 sidecar and external expectations. The evidence binds a real cluster and Namespace, commit/change, the exact materialization and pipeline-health policies, Collector configuration, backend rule group, and notification route without recording endpoints or credentials.

Every metric receipt must preserve the five reviewed identities, units, cumulative temporality, `mode/outcome/reason` allowlist, and explicit histogram boundaries. The synthetic suite must observe all five alert classes, a missing metric-family `not-healthy` result, and an independent notification when the alert engine or normal route is unavailable. Collector internal metrics, backend ingest/query health, rule loading, and independent notification health are separate required receipts; no one plane proves another. References: `https://opentelemetry.io/docs/collector/internal-telemetry/`, `https://opentelemetry.io/docs/collector/resiliency/`, and `https://prometheus.io/docs/prometheus/latest/configuration/unit_testing_rules/`.

Run `python3 tools/ci/validate_restricted_workspace_materialization_live_acceptance.py .` for the repository contract. Fixtures are synthetic contract tests, not production evidence. repository/local contract passed; live production acceptance pending.

## Restricted-workspace materialization live-evidence attestation provenance (Round 322)

Live materialization evidence is no longer accepted from a JSON file plus a local SHA-256 sidecar alone. The repository contract in `deploy/observability/restricted-workspace-materialization-live-attestation-policy.json` pins GitHub CLI 2.97.0 and its Linux AMD64 binary digest, requires a local Sigstore bundle, and binds the evidence subject digest to the expected repository, signer workflow, signer/source commit, source ref, predicate type, GitHub OIDC issuer, GitHub-hosted runner, and verified timestamp. The protected signer is `.github/workflows/attest-restricted-workspace-materialization-live-evidence.yml`; its only OIDC/attestation-writing job is bound to the `production-restricted-workspace-materialization-live-evidence` environment and immutable action commits.

Repository mode validates only this fail-closed contract. Live mode must supply exactly the evidence JSON, its exact-byte SHA-256 sidecar, and `restricted-workspace-materialization-live-evidence.attestation-bundle.json`; it executes the root-owned mode-0755 `/usr/local/bin/gh` through a checked file descriptor and rejects missing bundles, verifier drift, self-hosted provenance, identity/ref/digest drift, ambiguous results, malformed output, missing verified timestamps, warnings, or timeouts. Workflow-controlled predicate fields are not treated as independent identity evidence. The attested GitHub artifact is staging only and must be copied to approved immutable external retention for at least 365 days.

`productionAccepted=false`; repository/local contract passed; live production acceptance pending.

### SQL cleanup rejection collection isolation (Round343)

The rejection instrument is an `observable-counter` with process-lifetime cumulative totals, not per-scrape deltas. Its name, `{operation}` unit, fixed `phase=release|session-dispose` attributes, cumulative OTLP temporality, and existing alert thresholds are unchanged. Each collection includes both phases, including zero totals. Recording only updates the two atomic totals: no metric listener callback, Task, thread, or work queue runs on the saturated cleanup path. A blocked/throwing collector cannot delay dispatch rejection or terminal lease abort, but collection silence remains **not-healthy** and is not SQL authority.

Backend rollout must verify the synchronous-to-observable instrument mapping, process-reset handling and both fixed phase series against the existing 120-second increase and 180-second silence policies. Do not sum each cumulative sample as a new rejection delta. No live backend or SQL acceptance is claimed by local MeterListener regression tests.

### SSE capacity rejection collection isolation (Round344)

`coding_agent.job_events.streams.rejected` is an observable counter with one untagged process-lifetime cumulative total, including an initial zero sample. The `CodingAgent` / `1.0.0` meter, `{stream}` unit and Cumulative export semantics are preserved. The already-initialized capacity rejection recorder only atomically increments the total; it does not invoke listeners or enqueue work per request. Collecting does not reset the total. Do not sum cumulative samples as separate rejection events or add credential, tenant, principal, job, cursor or connection labels.

The API still applies its shared replica-wide zero-queue stream budget and the same HTTP 429, Retry-After and ProblemDetails contract. Global fixed-window rejections are not stream-capacity rejections and must not increment this metric. Stream permit recovery is independent of metric collection. An absent or stalled collection is not proof of zero rejection or healthy admission; this metric is not permit authority.

Validate the synchronous-to-observable mapping and process-reset behavior in the actual OTLP pipeline and alert backend before rollout. Local HTTP/1.1 / HTTP/2 Kestrel blocking-observer and SDK exporter tests do not prove production ingress, Collector or backend acceptance, and do not cover first static instrument publication or every other callback. `productionAccepted=false`; repository/local contract passed; live production acceptance pending.

### SSE finalization collection isolation (Round345)

`coding_agent.job_events.streams.closed` is an observable counter with five process-lifetime cumulative totals and the sole fixed `outcome` attribute: `application_stopping`, `client_cancelled`, `error`, `job_missing`, `terminal`. Each collection emits all five series, including zero totals. The `CodingAgent` / `1.0.0` meter, `{stream}` unit and Cumulative long-sum semantics remain unchanged. Unknown or null outcomes do not create a series or alter any total; credential, tenant, job, cursor, connection and exception labels are forbidden.

The initialized close recorder only atomically increments the selected total. It neither calls measurement observers nor queues per-close work. This lets controller finalization return to the outer admission middleware for lease disposal, even while collection of this closed metric is blocked. An active gauge of zero alone is not proof of permit release. Close classification, application-stopping 503 handling, original business exceptions, authorization, capacity and limiter ownership are unchanged.

Before rollout, validate synchronous-to-observable mapping, reset handling, all five series and silence detection in the real Collector/backend. Never sum cumulative samples as new closures or treat absent collection as zero/healthy. Local loopback HTTP/1.1 and HTTP/2 disconnect/terminal-completion tests and SDK export tests do not establish ingress, SQL, OTLP, alerts or live production acceptance. Initial static instrument publication and other callbacks remain outside the isolation scope. `productionAccepted=false`; repository/local contract passed; live production acceptance pending.
### SSE cursor-resolution collection isolation (Round346)

`coding_agent.job_events.cursor.resolutions` is an `ObservableCounter<long>` under the unchanged `CodingAgent` / `1.0.0` meter with unit `{request}`. Its seven process-lifetime cumulative series use only `outcome=missing|after|last_event_id|matching_both|invalid_after|invalid_last_event_id|conflict`, including zero values. Unknown/null outcomes produce no new series or increments. Never label samples with raw cursor values, headers, job IDs, credentials, principals, connections, or exception text.

After instrument initialization, the request-side recorder only atomically increments one fixed total; measurement callbacks run during collection, not canonical cursor validation. No per-request tasks, queues, or threads are introduced. The limiter can already own a permit while cursor validation has not accessed storage and the active-stream gauge is still zero. A blocked metric listener must not delay a 400 response, prevent a valid resume, or retain that permit; exception swallowing alone is insufficient. HTTP/1.1 and HTTP/2 real-loopback regressions exercise all seven resolution branches plus explicit pre-storage permit recovery with both blocked and throwing observers. Invalid cursors remain fail-closed before storage; authorization, owner checks, parsing rules, capacity, and response contracts are unchanged.

Local tests cover all seven fixed series, exact per-outcome increments, concurrent recording, reconnect, repeated collection, and actual OpenTelemetry SDK cumulative long-sum export. Observable samples are not deltas to sum on every scrape. Before rollout, verify synchronous-to-observable mapping, all seven series, process resets, missing telemetry, and alert/notification delivery in the actual Collector/backend. The metric is not an authorization or permit-ownership receipt. First static initialization/InstrumentPublished, unrelated callbacks, process stalls, and live pipelines are outside this isolation claim. Local tests do not establish production acceptance: `repository/local contract passed; live production acceptance pending`.

### Round347 — immediate cleanup / durable handoff observer isolation

The immediate attempt and quarantine-registration instruments are cumulative `ObservableCounter<long>` values on `CodingAgent` / `1.0.0`. Preserve `{attempt}` / `{custody}` and exact metric names. Attempts expose exactly two string `outcome` series (`deleted`, `retry`); quarantined exposes exactly two **boolean** `renamed` series (`false`, `true`), not string-valued replacements. Collection includes zero-valued series, never resets totals, and must not be summed across scrapes. Unknown attempt dimensions are rejected without creating a series.

After instrument initialization, both recorders only atomically update fixed process-lifetime totals. No measurement listener runs on immediate deletion, retry or durable handoff; no tasks/threads/queues are created per operation. Blocking/throwing listener regressions cover immediate success, retry success, retry-to-custody, rename success and original-path custody; a new cleaner must recover custody while collection remains blocked. Typed cardinality, concurrent cumulative updates, listener reconnection, repeated collection and local OpenTelemetry SDK Cumulative LongSum export are tested.

This does not isolate reaper/custody-integrity metrics, first static initialization/InstrumentPublished, log callbacks, I/O or process pauses. Existing path/reparse, ownership, persistence, retry/cancellation and Git-lock fail-closed rules are unchanged. Metrics are neither cleanup authorization nor durable receipts. Verify backend instrument mapping, boolean labels, restart resets, collection-silence alerts and real notification routing on site. NuGet direct/transitive audit and Replay remain mandatory. `productionAccepted=false`; repository/local contract passed; live production acceptance pending.

## Reaper 与 custody integrity 的指标隔离（Round348）

`coding_agent.developer_session_cleanup.reaper` 与 `coding_agent.developer_session_cleanup.custody_integrity` 使用私有 ObservableCounter<long>，保留 CodingAgent/1.0.0、{outcome}/{record}、字符串 outcome 和累计 long-sum。reaper 的 39 个既有 outcome 及 custody 的 legacy-read/checksum-invalid/unsupported-schema 三个 outcome 均为固定系列，包括零值；未知、空及动态值被拒绝。42 个进程累计值仅由原子更新递增，采集只做 Volatile.Read，不清零、不动态建标签、不为操作创建 Task/线程/队列。

已初始化的 instrument 不在 ReapAsync/InspectAsync/持久记录校验路径同步执行 measurement callback。旧实现的 catch 只能隔离抛错，不能解除阻塞回调；正确 red 为 7 个 blocking 超时、7 个 throwing 对照通过。相同生命周期回归覆盖删除、重试、耗尽、损坏记录 disposition、legacy/checksum/schema 校验，要求后续候选完成、同一 cleaner 的 gate 可复用、新 cleaner 的 lease 与重试恢复在 observer 未放行时完成。无效 workspace 不进入 deleteTree；损坏记录仍计为 CorruptRecords 而不是普通 ExhaustedRecords。首次测试误用了这两个分类的断言，失败和修正记录保留。

记录格式、校验和、路径/reparse、所有权、fenced settlement、heartbeat/取消、retry/age budget、批次/cursor 及删除授权不变。指标不能证明持久化成功，不能授权删除或解除生产 Git 锁。三类 custody 分类为读取事件，不等同于唯一坏记录数量；重复读取会产生累计事件。

39/3 系列、累计 reset、Collector/backend 映射与静默告警仍需现场验证。首次静态初始化/InstrumentPublished、日志、I/O 阻塞、其他子系统指标和进程停顿不在本轮隔离范围。本地 SDK 导出不是真实生产验收。保留 NuGet direct/transitive vulnerability audit、23 份依赖锁和 Replay 合同；productionAccepted=false，repository/local contract passed; live production acceptance pending。

### Backend cleanup cancellation lifetime (local contract)

`coding_agent.command_process_settlement.attempts{outcome}` preserves its eight fixed outcomes. `cleanup-timeout` means the runner-owned deadline won; a backend-owned `TimeoutException` or `OperationCanceledException` is `cleanup-failed`. Neither replaces the original command timeout/cancel status or proves remote cleanup. The deadline asynchronously requests cancellation without joining backend callbacks; callback faults are observed with late cleanup settlement. The cancellation source is disposed only after both tasks settle, including either completion order. Permanently uncooperative work retains its source; bounded return is not physical cancellation, a global retained-work cap, or a live Docker acceptance.

The local regression gate covers throwing/blocking callbacks, late token/WaitHandle access, eventual source disposal, deadline attribution, and unchanged process-termination-before-cleanup authority. Synchronous metric observers and first initialization are not isolated by this change. Run `python3 tools/ci/validate_command_process_settlement_observability_policy.py .` and its mutation tests; fixed metric names, labels, alerts, silence handling and fail-closed contracts remain unchanged. Status: `repository/local contract passed; live production acceptance pending`.

### Backend exception diagnostic boundary (round350, 2026-09-05)

Runner-generated backend failures no longer copy exception messages into `CommandResult.StandardError`. The allowlist emits `process-os-error` with an invariant signed 32-bit native error code, `process-io-error`, or `process-state-error`. This preserves a bounded operational reason without exposing dispatch-only executable paths, working directories, exception data, nested errors, or localized free-form messages. The formatter output is at most 96 characters; this is not a new cap on the complete command result or command-produced output.

Investigate native codes using the worker OS and deployment configuration through approved operator access. Do not restore raw `Exception.Message`, stack traces, physical paths, or dynamic metric labels to the result as a troubleshooting shortcut. The existing catch filter, status authority, process termination confirmation, output drain and cleanup/cancellation ownership contracts are unchanged. An unconfirmed process outcome still fails closed rather than receiving a terminal receipt.

Local regressions exercise real failed `Process.Start` calls and the real host identity provider/backend, including serialization of the returned result, plus oversized/throwing exception payloads and hostile numeric culture. They do not constitute SQL persistence, live Docker, or telemetry-backend acceptance and do not claim general redaction of command arguments, subprocess output, or other exception paths. `productionAccepted=false`; repository/local contract passed; live production acceptance pending.

### Cleanup admission and retained-work backpressure

Cleanup-capable commands share a **process-wide limit of 64** reservations, across runner instances. Admission uses an immediate non-queued check before process start. The fixed `process-cleanup-capacity-exhausted` reason means **not started / Rejected**; an already-cancelled request retains cancellation precedence. Reservations include active cleanup-capable commands and background owners retained after logical timeout. A transferred reservation is released only after **both cleanup and cancellation tasks settle**, including late faults; normal completion, pre-cancellation or start failure releases an unused reservation.

The maintenance commands without cleanup bypass this gate, including nested recovery commands, so saturation must not block its own cleanup. This is **not a cap on all processes**, output readers or orphaned processes. Unconfirmed process exit still fails closed without a terminal receipt; admission does not prove actual Docker removal, external reconciliation, or force-termination of uncooperative callbacks.

On capacity rejection, reduce new cleanup-capable dispatch and inspect cleanup failures/timeouts through authorized operations and exact resource identities. Do not mask uncooperative backends by blindly increasing the cap, busy retrying, repeatedly restarting workers, or deleting resources by prefix. A released slot proves local owner settlement only, not successful external deletion. No new telemetry outcome, dynamic label, dependency or Replay tuple is introduced.

Validation boundary: `repository/local contract passed; live production acceptance pending`; `productionAccepted=false`.

### Process settlement measurement callback isolation

The settlement instrument is a **collection-only observable counter** backed by **eight fixed process-lifetime totals**. Command execution only performs overflow-checked atomic increments; collection reads the totals with `Volatile.Read`. The instrument name, `{attempt}` unit, sole `outcome` dimension and eight reviewed outcomes are unchanged. All eight series are observable, **including zero-valued series**; repeated collection and replacement readers **never reset or increase totals**. The policy's `counter` kind denotes the same cumulative monotonic long-sum backend semantics, verified with the real local OpenTelemetry SDK rather than inferred from the instrument's class name.

After initialization, settlement **measurement callbacks cannot delay** confirmed process-exit handling, subsequent cleanup or cleanup-admission release: callbacks run only when a collector explicitly observes the instrument, not on the command's recording path. No telemetry queue, background dispatch task, timer or unbounded series is introduced. This boundary does not cover arbitrary **instrument publication/initialization**, a hostile exporter or overall collector health. Collection may still block or throw; telemetry silence remains `not-healthy`, never evidence that work or external cleanup succeeded.

These counters are **not a durable ledger**: process restart resets them, overflow rejects the increment rather than wrapping, and independent atomic reads do not form a transactional cross-outcome snapshot. Confirm exact OTLP/backend mapping, alerts and missing-telemetry behavior in the real environment. This local contract does not prove Docker resource removal or live telemetry acceptance. `repository/local contract passed; live production acceptance pending`; `productionAccepted=false`.

### Exceptional reconciliation observations

Exceptional or canceled reconciliation probes submit the existing unavailable outcome exactly once per probe; bounded admission may reject the observation. This covers synchronous exceptions, faulted tasks, null results, backend-local timeouts and cancellation. The fixed seven-outcome allowlist, sole `outcome` tag, attempt Counter and latency Histogram (milliseconds) remain unchanged; `failure` is not a valid reconciliation outcome. Successful recovery records a separate `completed` observation, not a second observation for the failed probe.

Non-cancellation exceptions retain the original bounded three-probe path to manual recovery, `reconciliation-threw` code and original inner exception. Cancellation still propagates without retry or manual-recovery mutation. The unavailable series cannot distinguish caller cancellation or worker shutdown from backend unavailability. Correlate the existing warning with shutdown, cancellation and authorized durable-state evidence before taking action; it does not imply command failure or successful external cleanup. These observations never grant redispatch or deletion authority.

Local regressions exercise real executor exception/cancellation paths, receipt recovery and throwing listeners, plus real SDK cumulative Counter/Histogram export and repeated flushes. Reconciliation measurement callbacks run on one bounded background publisher, not on the execution or verified-receipt path. Throwing-listener exception containment does not prove latency isolation, remote OTLP delivery, alert firing or live backend availability. Telemetry silence remains `not-healthy`.

Validation boundary: `repository/local contract passed; live production acceptance pending`; `productionAccepted=false`.

### Bounded reconciliation metric publication

`command-reconciliation-publication-policy.json` supplements the existing lifecycle policy; it is a repository contract, not evidence that backend alerts have been deployed or routed. Reconciliation instruments remain synchronous. Their original Counter and Histogram, seven outcomes, sole outcome tag and units are preserved; only the thread that calls them changes. One process-wide consumer retains at most 64 observations including its active callback. Admission uses TryWrite without capacity waiters, per-observation tasks or inline measurement delegates; the consumer suppresses caller ExecutionContext flow.

A true TryRecordCommandReconciliation return means accepted, not recorded or remotely delivered. Valid observations rejected at capacity are not retried; invalid outcomes or durations are rejected before admission and do not create health series. A permanently blocked listener can pin one consumer and up to 64 samples, but cannot hold a verified receipt or allocate an unbounded backlog. This does not isolate instrument initialization, InstrumentPublished, collectors or exporters. Other unrelated telemetry paths are not changed by this contract.

- `coding_agent.command_reconciliation.publication`: collection-only ObservableCounter, SDK LongSum/Cumulative, unit `{observation}`, only `outcome=published|failure|rejected`. Published means both local recording calls returned without throwing, not that every listener or remote OTLP backend received them. Failure can be a partial Counter/Histogram publication; no retry avoids duplicate observations. Rejected counts valid samples not accepted.
- `coding_agent.command_reconciliation.publication_pending`: collection-only ObservableGauge, SDK LongGauge, unit `{observation}`, no attributes; range 0..64 includes the active callback until it settles. The gauge remains collectable while a measurement listener blocks.
- Warn on any failure/rejected increase over 120 seconds and pending continuously above zero for 300 seconds. Persistent pending is a backlog signal, not proof of deadlock; sustained traffic can keep it nonzero. Check process health and collector freshness, then investigate the registered listener/exporter with authorized evidence. These alerts never authorize redispatch, forced lease takeover, receipt mutation or deletion.
- Missing telemetry is not healthy; preserve exact backend mapping and the 180-second silence boundary. Prove live scrape/export, alert routing and operator response separately. A zero pending gauge alone is not evidence that telemetry was delivered or that execution is healthy.

Health totals saturate at Int64.MaxValue; separate reads are not a transactional snapshot. Totals reset on process restart. The queue and health metrics are best effort, not a durable ledger; process shutdown can lose queued observations. SDK ForceFlush does not drain this application publication queue. Tests explicitly await pending zero before asserting the original Counter/Histogram or repeated cumulative flushes. Shutdown durability and collector/exporter liveness remain out of scope.

Status: `productionAccepted=false`; `repository/local contract passed; live production acceptance pending`.


### Readiness cancellation retention signal

`coding_agent.readiness.cancellation.retained` is a local, payload-free `ObservableGauge<long>`
(`{cancellation}`, no tags). Its 0/1 value represents whether the singleton readiness coordinator's
first asynchronous cancellation operation is still pending, not how many callbacks were registered.
Readiness retains the single-flight slot until physical execution AND cancellation callbacks settle.
A value of 1 with physical-active=0 explains retained readiness 503 without permitting new work.
Repeated collection is a snapshot, including with a delta-temporality SDK reader; it is not a counter.

Use the readiness cancellation callback retention procedure in the operations runbook. Do not
interpret missing samples as zero, or 0 as proof that remote telemetry is fresh or a process restart
was safe. A permanently blocked callback requires callback recovery or controlled process replacement;
there is no timeout-based release, retry queue, or forced thread abort. Existing readiness waiters,
outcomes, duration metrics and shutdown fence are unchanged. SDK export is verified locally only;
remote OTLP mapping, dashboard/alert routing, stale-series behavior and rollout recovery remain live
acceptance work. `productionAccepted=false`.
Stage conclusion: repository/local contract passed; live production acceptance pending.


## Readiness diagnostic logger isolation (Round359)

Readiness uses one nonblocking, no-queue diagnostic dispatch slot per singleton coordinator,
shared with its cancellation controller. ILogger.Log executes outside health publication,
physical/cancellation resource release and ApplicationStopping. Slot admission precedes
queueing; overload, closed admission and enqueue failure drop the log instead of starting
another worker or calling the logger inline. Callback exceptions are observed without recursive
logging. The permit remains retained until the queued/running callback actually settles;
Close is permanent, does not reset a retained permit and never joins a blocked logger.
An admitted callback may still run during teardown; queued work that observes Close is dropped.
These are best-effort readiness diagnostics, NOT the security audit or receipt delivery channel.
No request ExecutionContext/AsyncLocal logging scope is propagated to this worker.

| Instrument | Kind | Unit | Meaning |
| --- | --- | --- | --- |
| `coding_agent.readiness.logs.active` | ObservableGauge<long> | `{log}` | Queued/running diagnostic callback, 0 or 1 per coordinator |
| `coding_agent.readiness.logs.dropped` | ObservableCounter<long> | `{log}` | Cumulative skipped logs: busy, closed, enqueue rejected or closed before execution |
| `coding_agent.readiness.logs.faulted` | ObservableCounter<long> | `{log}` | Cumulative diagnostic callback exceptions caught after dispatch |

All three instruments have no tags and observe scalar local state only. Repeated collection
must not increment them. Counter values are process-local cumulative state; SDK delta readers
export differences. A retained logger and growing dropped count indicate impaired local
logging, not remote OTLP delivery or telemetry freshness. A callback that never returns keeps
one work item retained; recovery requires fixing the provider or a controlled process replacement.
There is no automatic retry, unbounded diagnostic backlog or timeout-based permit recycling.

Existing physical-aggregate and first-CancelAsync retention, readiness waiter limits, permanent
shutdown admission fence, fail-closed reports and Replay tuple are unchanged. Synchronous
Counter.Add/Histogram.Record listener blockage, Meter registration/disposal, provider shutdown,
thread-pool starvation, real backend monitoring and live replacement acceptance remain separate
unresolved concerns. Local SDK tests are not remote export or production acceptance evidence.

productionAccepted=false
repository/local contract passed; live production acceptance pending

### Readiness metric callback isolation (Round360)

Readiness execution, duration and rejected-waiter measurements are best-effort diagnostics,
not receipt/audit delivery or admission authority. A single asynchronous consumer per
coordinator publishes the original counters/histogram. The 64-sample capacity includes
the running callback; producers use nonblocking TryWrite, never wait for capacity or invoke
MeterListener callbacks on the request, physical-settlement or host-stopping path. Worker
creation suppresses ExecutionContext flow; observations retain only a reviewed kind,
low-cardinality outcome and finite nonnegative duration, not request identity or closures.

| Instrument | SDK type | Unit | Meaning |
| --- | --- | --- | --- |
| `coding_agent.readiness.metrics.pending` | Gauge | `{sample}` | Retained samples including callback, 0..64 |
| `coding_agent.readiness.metrics.active` | Gauge | `{sample}` | Running callback, 0..1 |
| `coding_agent.readiness.metrics.published` | Monotonic counter | `{sample}` | Callback returned successfully, not remote-delivery proof |
| `coding_agent.readiness.metrics.dropped` | Monotonic counter | `{sample}` | Capacity/closure/invalid/enqueue rejection and queued-on-close losses |
| `coding_agent.readiness.metrics.faulted` | Monotonic counter | `{sample}` | Callback threw; partial listener delivery is not retried |

All five health instruments have no tags; counters saturate at Int64.MaxValue instead of
wrapping. Original `coding_agent.readiness.executions`, `coding_agent.readiness.duration` and `coding_agent.readiness.waiters.rejected`
instrument names/types/units and outcome labels remain unchanged. Publication may lag the
HTTP response; exporters and tests must await publication before expecting samples.

Close stops admission without joining or reclaiming a running callback. Queued samples are
dropped when the consumer resumes. A stuck callback therefore retains at most 64 samples
and one worker; it must not be reported as settled merely because the coordinator closed.
Sustained active/pending with increasing drops or faults warrants inspecting in-process
listeners/exporters, not increasing admission capacity, retrying observers or relaxing
fail-closed health. Health snapshots read atomic state without calling the blocked listener.
Do not equate published with OTLP acknowledgement. Meter registration/disposal callbacks,
provider shutdown budget, ThreadPool starvation and remote OTLP outage acceptance remain
outside this local guarantee. SDK cumulative/delta tests are local, not collector validation.

`productionAccepted=false`; repository/local contract passed; live production acceptance pending.

### Shutdown diagnostics and provider lifetime

- The first StopAsync invocation owns cancellation and the original shared flush deadline. All later calls join its completion; StartAsync does not reset shutdown, and there is no retry or second flush operation.
- Provider callbacks remain synchronous and ordered traces then metrics. A completed StopAsync is not remote delivery acknowledgement. An exporter ignoring its timeout can still block this service; this change does not detach that operation or race it against DI provider disposal.
- Failure logging uses at most two retained diagnostic records including the active callback, one per signal. The single consumer runs without request ExecutionContext/Activity/AsyncLocal scopes. Enqueue does not wait, callbacks never run on the flush path, and Close completes writer admission without reclaiming an active callback. False, exception, canceled and exhausted-budget records contain fixed kind/signal only, never exporter exception payloads.
- A blocked logger cannot delay the remaining signal or StopAsync. Records remain retained until the physical callback returns; diagnostic completion is separate from stop completion. Logger failures are counted locally without recursive logging, retry or inline fallback. There are no new metric labels or exported metric names in this change.
- This is not a process-hard shutdown deadline. Provider shutdown/disposal, logging-provider disposal, ThreadPool starvation and a permanently blocked callback still require lifecycle/ownership review and live controlled process termination evidence. Do not return early from ForceFlush until provider ownership and teardown are designed together.
- Repository evidence includes real blocked ILogger callbacks, repeated/concurrent StopAsync, retained-state and context regressions, shared-deadline/cancellation checks, and a real OpenTelemetry SDK plus Host test. It does not prove remote OTLP delivery or production teardown liveness.

productionAccepted=false; repository/local contract passed; live production acceptance pending.

### Bounded self-diagnostic dispatch and loss accounting

SDK EventSource producers now enqueue payload-free typed records into **two independent
64-record dispatchers**, one metrics plane and one logs plane. The bound is per listener,
per plane and includes the claimed/active callback, not just queued records. No per-event
Task.Run, retry, inline callback fallback, raw payload, exception or request closure is queued.
One persistent context-suppressed consumer serves each plane. An observer's synchronous or
ExecutionContext-flowing asynchronous recursive SDK event is rejected; an ordinary producer
on another context is not globally silenced. Code that explicitly suppresses its own context
flow is outside that recursion fence. Constructor-time EventListener callbacks remain null-safe.

`StopAsync` only queues suppressed-log summaries and **keeps the EventListener enabled for
provider disposal**. Only `Dispose` closes admission, discards unclaimed queued records and
counts that loss. It does not wait for a callback or pretend an active callback has finished:
**active retention lasts until the callback actually returns**. A successfully enqueued record
is not a guarantee of delivery at process exit. A full or closed queue never blocks the SDK.
The original finite known-event map, event/source/severity labels and log rate-limit remain.
The batch queue-full dropped count is copied as a positive integral value before enqueue.
Raw EventSource payload objects are neither retained nor formatted.

Dispatch health instruments use the prefix
`coding_agent.opentelemetry.self_diagnostics.dispatch.` and the single fixed `plane` attribute
(`metrics` or `logs`), unit `{record}`:

- `retained`, `active`: instantaneous gauges; totals across all listener instances, so 64 is
  **not** a process-wide limit. Readings are concurrent snapshots, not a transactional ledger.
- `delivered`, `dropped`, `faulted`, `recursive_rejected`: process-lifetime saturating observable
  counters (SDK cumulative/delta semantics). Dropped counts queue-full/closed rejections plus
  discarded queued records, not every source event suppressed by the log rate-limit.
- Delivered means a dispatch callback returned, not that a Collector/backend acknowledged it.
  Faulted means that callback threw; a metric callback can publish one instrument before a
  later instrument throws, so it must not be retried. Recursive-rejected counts events against
  the originating observer plane and does not count them again as ordinary queue drops.

Producer accounting uses a **primitive-only state holder**, not AgentDiagnostics static
initialization or instrument publication. Health collection still depends on the application
metrics pipeline; prolonged retention, increasing drops/faults/recursive rejections or silence
must be investigated through separate local-log transport and backend freshness checks, not
interpreted as healthy. Queue pressure or process exit can lose logs, including summaries.

This protects EventSource producers from those metric/log callbacks; it does not provide a
hard process-shutdown deadline, forcibly terminate user callbacks, control provider ownership,
or solve a logging-provider disposal hang. Provider callbacks remain synchronous in the
shutdown flusher. Real provider/DI teardown under faults and the full deployed acceptance
matrix are still required: repository/local contract passed; live production acceptance pending.


### Cold telemetry publication process gate

The integration executable now contains a **test-only fresh-process probe**. Normal VSTest
execution still discovers the entire suite; direct execution accepts only the fixed
`--cold-telemetry-probe` scenarios. Each child arms InstrumentPublished before any static
instrument access, rejects already-published application instruments, and reports its owned
process identity. A deliberately prewarmed negative control must fail, not silently skip.
No diagnostics are exported over a network by these probes.

The blocked-publication case exercises the real SDK drop event, fills the metrics queue,
checks 64 retained including the active callback, then checks 1 retained after close and
127 discarded/rejected records. Logs and the summary proceed separately. After explicit
release, the actual consumer is joined and exactly one event plus seven dropped-item units
are observed; discarded records are never retried. Invalid control input/EOF must fail only
after the child releases and joins its owned consumer. The parent also has a bounded watchdog
and may terminate only the child process it started if the protocol stalls.

A throwing publication callback has a different outcome: **static initialization poisoning**
persists for that type in the affected process. Primitive dispatch fault accounting and logs
remain usable, but that does not restore the application metrics pipeline. The probe verifies
three counted faults with no initializer retry; a separate replacement child starts clean.
This is evidence for replacement as a recovery mechanism, not an automatic replacement
implementation, a whole-Host cold-start guarantee, or a deployed supervision acceptance.
The protocol and child-exit evidence are captured in the integration TRX test output.

Provider ownership/teardown, direct static metric users, callback preemption, scheduler
starvation, external log-provider teardown, service-manager replacement and remote backend
freshness still need their own fault and deployment acceptance. Scope remains:
repository/local contract passed; live production acceptance pending.

### Diagnostic initialization startup barrier

The process-scoped `AgentDiagnostics` startup barrier runs in `IHostedLifecycleService.StartingAsync`, before any hosted `StartAsync`, including workload services and Kestrel, even with `ServicesStartConcurrently=true`. It is registered even when telemetry export is disabled: business code still uses application diagnostics. `RuntimeHelpers.RunClassConstructor` plus a final initialization receipt must both succeed; a partially published or poisoned instrument set cannot satisfy this barrier.

A fixed five-second startup wait rejects this Host startup on timeout; cancellation rejects the original attempt. Initialization itself has one process-owned, context-free background thread and one retained callback. Timeout, cancellation and hosted Stop do not release or restart the callback. Retention ends only when it physically returns. The original Host startup task remains failed/cancelled after late completion; a different Host can reuse the same successful initialization, never redispatch it. An initializer exception is latched without retaining its payload, and requires process replacement. The startup failure message has no original observer exception/inner exception or configuration data.

This is not callback preemption, a service-construction deadline, a provider/DI-disposal deadline or a hard process-exit deadline. Other telemetry types and hosted-service constructors may run before the lifecycle phase. Operators must retain external startup supervision and verify failed rollout/replacement behavior; automatic supervisor replacement is not implemented here. Remote backend delivery and freshness are still independent acceptance requirements.

The fresh-process tests use the real WebApplication/Host lifecycle, production observability registration and Kestrel on loopback with OTLP export disabled. First/last publication exceptions, a blocked callback, cancellation, deadline, sequential/concurrent startup, disabled-export initialization, prewarmed rejection and a separate replacement child are exercised. Actual child PID, workload-start count, listening-address count, loopback HTTP success and physical-worker-join/Host-disposal receipts are captured in TRX. This is local Host lifecycle evidence, not acceptance of the full deployed Agent with real SQL, credentials or cloud services.

Status: `repository/local contract passed; live production acceptance pending`.

### Process metrics startup ownership

The process-metrics constructor is inert: it allocates neither Process nor Meter and invokes no
instrument listeners during DI resolution. `IHostedLifecycleService.StartingAsync` now owns one
isolated initialization attempt, using the existing fixed five-second startup wait. All process
instruments must publish successfully before any hosted `StartAsync`, including concurrent Host
startup and Kestrel. The four existing metric names/units are unchanged (three on non-Windows).
When observability is disabled no process-metrics service is created; the independent diagnostic
startup barrier remains active. Initialization does not flow caller AsyncLocal/Activity context.

Timeout or cancellation rejects that Host startup permanently; repeated lifecycle calls retain the
original task outcome. It is not physical callback cancellation and cannot trigger a retry. There
is one retained callback until publication AND any required partial cleanup really finish. If DI
is disposed while initialization is blocked, cleanup remains worker-owned: disposal cannot close
the native Process handle underneath the active callback. After the callback returns, disposed
state prevents resource commitment and the worker disposes the partial Meter and then Process.
Meter cleanup may itself block; ownership stays retained until it returns or throws.

For committed resources, disposal remains synchronous: this is not a hard disposal deadline.
Process cleanup runs in `finally` even if Meter disposal throws. This does not repair arbitrary listener bookkeeping: .NET can stop later completion notifications after an observer throws.
No external listener, whole DI-construction deadline, process-kill/restart supervisor, or complete
provider disposal guarantee is inferred. Observations omit partial/disposed/unsupported data
instead of reporting invented zeros. Hosted Stop preserves existing semantics; DI owns Dispose.

The test-only fresh-process probes exercise the real production registration, sequential/concurrent
Host startup, loopback HTTP, first/last publication faults, cancellation, deadline, blocked/throwing
cleanup, native-handle closure, and an independent replacement-process positive control. Red
baseline and repaired runtime use the same reviewed probe sources with forced non-incremental
builds. These local tests are not acceptance of the full deployed Agent: GitHub/Azure/Kubernetes/
SQL/OIDC/Sigstore/GHCR现场验收仍待完成。 productionAccepted=false;
repository/local contract passed; live production acceptance pending.
