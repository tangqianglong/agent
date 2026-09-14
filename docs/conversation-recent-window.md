# Bounded recent conversation context

## Two different read contracts

The no-cursor `IConversationMemory.GetAsync(owner, conversationId, cancellationToken)`
returns **the newest at most 200 raw entries, ordered by ascending `Sequence`**.
The local-development convenience overload has the same semantics. This intentionally
corrects the former first-200 behavior, which could starve long-running agents of
new messages after the first page filled.

The explicit `(owner, conversationId, afterSequence, limit, cancellationToken)`
overload remains an **ascending forward page**, with the existing exclusive cursor
and 1..500 limit clamp. `/api/conversations/{id}/messages?after=...&limit=...`
already uses that overload and retains its validation and pagination semantics.
Consumers enumerating a complete history must use cursor pages, not the no-cursor
context window. Custom providers should implement this documented distinction;
there is no default fallback that scans arbitrarily many pages.

## Boundaries retained

- Owner and conversation selection happens before truncation; another tenant,
  principal or conversation cannot occupy this window.
- In-memory reads select the append-ordered tail under the channel lock and
  return detached entries. File reads still validate the **whole stored history**
  before selection, select by sequence rather than physical JSON array order,
  and do not rewrite or prune old records. This is not a file-store memory cap.
- SQL uses one parameterized `TOP (@Limit)` query with descending sequence order
  for the recent window, then reverses the fully validated result. The explicit
  cursor query still uses ascending order. Only a private boolean chooses these
  two fixed directions; no user-provided SQL fragment is interpolated. Owner
  predicates, index hint, sequential reader, payload integrity checks, admission
  reservation, per-payload and aggregate read-byte budgets are unchanged.
- Recipient visibility and prompt entry/character caps are applied by callers
  **within** this raw 200-entry window. This is not a guarantee of the newest 200
  visible entries: a window containing only messages for other recipients can
  produce no visible context. There is no backward scan or unbounded backfill.
- Each read is a bounded current view, not a snapshot transaction across model
  rounds. Existing persisted prepared prompts stay authoritative during replay;
  only subsequent newly prepared prompts can include newer messages. Replay
  tuples, markers, receipt/finish contracts, orchestration and timers are unchanged.
- History is still untrusted data; recency does not authorize a message to bypass
  tool, ownership or verification rules. Existing conversation caps remain mutable
  configuration; this repair does not freeze global `AgentOptions`.

## Verification and pending acceptance

The frozen regressions exercise 0/1/199/200/201/437 entries, ordered tail reads,
unchanged cursor pages, owner isolation, append/replay, detached mutation, file
restart/reordering/corruption, cancellation and real Developer prompt preparation
with scripted model/tools, including frozen-prompt recovery. They use local memory
and bounded temporary file fixtures, not live model/tool or database acceptance.

`SqlServerConversationRecentWindowTests` contains an actual SQL-configured owner,
tail, cursor, reopen and replay test. Without `CODING_AGENT_SQL_TEST_MASTER_CONNECTION`,
it is explicitly skipped and is **not** SQL execution evidence. Existing local
SQL payload/admission/queue and API endpoint tests are relevant controls, not a
substitute for the pending real SQL query/plan/concurrency acceptance. No successful
SQL query was fabricated through the connection-failure testing seam.

Round-scoped conclusion requires its recorded Gates:
`repository/local contract passed; live production acceptance pending`.
The overall repository still has historical unresolved failures and remains:
`repository/local contract NOT passed; live production acceptance pending`.
