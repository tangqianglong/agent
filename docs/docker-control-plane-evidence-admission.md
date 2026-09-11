# Docker control-plane evidence admission

Docker process completion is not, on its own, evidence that a resource is absent,
that an inspected identity is trustworthy, or that a durable command completed.
This boundary applies to maintenance, daemon identity queries and durable artifact
readers. It does not change arbitrary command-output policy.

## Admission rules

- Maintenance uses the existing ProcessRunner complete-output retention and strict
  UTF-8 modes for both stdout and stderr. An over-limit excerpt or undecodable
  stream fails rather than becoming a successful query result. No output budget
  is increased and no process termination/drain policy is changed.
- A successful maintenance response additionally requires exit code zero and
  exactly empty stderr. Whitespace diagnostics are diagnostics, not empty output.
  A nominal success with a missing/nonzero exit code or stderr is converted to a
  failed result with a generic diagnostic; its stdout is not exposed as evidence.
  The real ProcessRunner already maps nonzero exits to failure: the explicit
  exit-code check also protects the result-admission boundary against inconsistent
  implementations. It is not evidence of an observed real-runner exit-code bug.
- Existing failed, rejected, cancelled and timed-out maintenance results retain
  their original status. Existing runtime admission, cancellation and cleanup
  failure behavior is not replaced by a different success interpretation.
- Daemon probes require the same complete/strict decoding modes and exit zero,
  in addition to their existing empty-stderr, bounded JSON and daemon-ID checks.
  Existing peer-identity verification and cancellation checkpoints are unchanged.
- Artifact readers use complete/strict decoding while retaining their existing
  status/exit/stderr checks, container and volume identity checks, manifest
  validation, byte counts, stream hashes, timestamps and sandbox restrictions.
  The logical command's stderr is carried in the reader's stdout. Therefore a
  valid captured command warning is still returned as logical stderr, not rejected
  as a Docker diagnostic. Valid UTF-8 containing a literal replacement character
  remains data; malformed bytes are rejected by the decoder instead.

An empty lookup is authoritative only after admission. A noisy label lookup may
not trigger a fallback lookup, a noisy name lookup may not prove absence, and a
noisy cleanup query may not authorize subsequent removal. A failed workspace
removal can still recover when a separate, clean query independently proves the
resource is gone; a failed or noisy absence query cannot provide that proof.
This preserves the existing recovery path instead of treating every failed
mutation as an unrecoverable operation.

## Compatibility and validation boundary

Ordinary Docker command invocations do not acquire these evidence-only flags.
Their existing bounded diagnostic-output behavior remains unchanged. Result
schemas, the durable capture contract and the Replay tuple are unchanged.
Legitimate Docker CLI warnings now make authoritative queries unavailable rather
than being ignored; operators must resolve the warning or its cause, not suppress
this fail-closed check to obtain a passing health or cleanup result.

The focused tests cover each reconciliation stage, empty cleanup queries, result
volume creation, independent post-failure absence verification, probe result
mapping, ordinary command diagnostics and clean logical receipts. Real child
processes write malformed UTF-8, a UTF-16 BOM and retention-overflow bytes to both
pipes at the probe, lookup and all three reader boundaries. Additional real-reader
controls cover exact retention limits, valid Unicode and empty output. The child
fixture changes launch parameters, not admission flags; it never invokes Docker
or removes Docker resources.

This is repository/local contract validation, not live Docker acceptance. Fake
Docker executable/TLS identities in these tests do not establish real TLS, daemon,
container, registry, Kubernetes or recovery behavior. Existing small output budgets
may legitimately reject large control-plane responses; availability under real
workloads remains a live-acceptance item. No archive cleanup, user/CRM modification,
lease-expiry repair, supply-chain acceptance or deployment is implied.

Scope conclusion after its recorded Gates: repository/local contract passed; live
production acceptance pending. The overall repository still has separately
recorded unresolved failures and is not production accepted.
