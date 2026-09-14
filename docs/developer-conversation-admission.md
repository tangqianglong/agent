# Developer tool-session conversation prompt admission

## Per-invocation limits

`DeveloperAgent.RunSessionAsync` captures the following scalar limits before its
first asynchronous tool-session dependency:

- `MaxConversationEntriesInPrompt`
- `MaxConversationMessageCharacters`
- `MaxConversationPromptCharacters`

One private immutable value is used by visible-history selection and conversation
formatting for every newly prepared round in that invocation. Changes to the
shared `AgentOptions` instance during tool opening, journal loading, prompt-memory
admission, history loading, model completion or tool execution cannot enlarge or
shrink the in-flight invocation's conversation section. No mutable snapshot is
stored on the agent instance. Later and overlapping invocations independently
capture their own limits; constructing an agent does not freeze future limits.

The snapshot is three sequential scalar reads, **not an atomic configuration
transaction**. It does not make all `AgentOptions` immutable or implement safe
concurrent configuration publication. Existing per-use minimum-one clamps and
normal validated configuration ranges remain unchanged.

## Existing boundaries retained

The total Developer prompt limit and prompt-memory reservation retain their
existing independent budget. The conversation section is still limited by its
own cap and the remaining total prompt space. Recipient visibility filtering,
sequence ordering, JSON encoding/truncation and the bounded raw history window
are unchanged. This change does not extend the newest-200 raw store window or
backfill hidden messages. Context-provided shared history uses the same captured
policy when no conversation store is configured.

A durable already-prepared `PromptPayload` and its hash remain authoritative and
are replayed byte-for-byte, without re-reading or reformatting shared history for
that prepared round. Newly prepared rounds after recovery use the recovering
invocation's limits. No replay tuple, finish-verification policy, marker, journal
schema, cancellation/lease lifecycle, store codec, provider API, dependency or
configuration default changes.

## Executable evidence and limitations

`DeveloperSessionRunnerTests.ConversationAdmission_*` exercises independently
expanded and reduced caps at asynchronous boundaries, unchanged-limit/visibility
controls, sequential reuse and overlapping invocations, cancellation before
history/model work, durable prepared-prompt recovery, context fallback, empty
history and existing nonpositive clamps. Gate leases and durable prompt hashes
are checked. Tests use deterministic in-memory model/tool/history/journal doubles;
no filesystem fixture, live LLM, database, cloud or deployment is involved.

This is not a provider-history admission/ownership fix, global options snapshot,
file-history memory cap, live SQL query proof or production acceptance. Configured
SQL tests and external GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance
must remain explicit pending items when those environments are unavailable.
