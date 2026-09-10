# Bounded verifier diagnostics

The Node release verifier uses `bounded_verifier_process.run_bounded` for its
trusted `gpgv` subprocess. This changes diagnostic collection, not trust anchors,
release pins, signature parsing, staging/activation policy, or the Replay tuple.

## Contract

- stdout and stderr each retain at most 32 KiB. Collection checks the remaining
  capacity before extending the application buffer. One extra byte rejects the
  entire invocation; a valid signature-status prefix is never accepted by truncation.
- The existing 30-second deadline covers subprocess launch, exit and both pipe
  EOFs. Completion requires exit **and** both EOFs, regardless of callback order.
- Success preserves complete binary diagnostic bytes and the exit code, including
  nonzero exits for the caller's existing fail-closed signature checks.
- On oversize output, pipe error, timeout or cancellation, public asyncio
  subprocess transport cleanup closes the parent's endpoints and terminates an
  unexited owned child. The exit callback must arrive within a separate five-second
  cleanup deadline. That monotonic budget starts before `transport.close()`;
  reaping gets only the remaining time, and a final check rejects completion at
  or after the deadline, including an already-completed exit future. A cleanup
  failure dominates earlier execution/output failure or a prepared successful
  result; it remains a fixed redacted rejection, not successful verification.
- No shell is used. Windows launches use `CREATE_NO_WINDOW` and a local Proactor
  event loop, without changing the application's global loop policy. stdin is
  disabled; the existing gpgv argument and environment allowlists remain unchanged.
- Exceptions exposed to the CLI are fixed and redacted. The CLI prints its existing
  failure line and emits no success receipt. Discarded overflow output is not saved.
- The synchronous CLI boundary rejects calls from an already-running event loop;
  it does not create an unjoined worker thread or orphaned coroutine as a workaround.

## Scope and limits

The bound applies to retained application diagnostics, not total Python/OS memory:
OS pipe buffers and transient transport callback chunks also consume bounded-size
resources outside those bytearrays. This is not a memory limit on the verifier.
The subprocess executable, native dependencies and OS remain trusted inputs.
Monotonic checks reject late results; they cannot preempt synchronous OS calls or
make event-loop scheduling a hard real-time guarantee. Execution and cleanup have
separate budgets; no single shared deadline or guaranteed descendant teardown is
claimed. Tests advance only an injected collector clock to cover delayed callbacks
and already-completed futures without lengthening production timeouts.
There is no process-tree sandbox, descendant discovery/termination, job object,
CPU quota, or whole-host resource guarantee. Parent pipe closure prevents an
inherited descendant pipe from extending this collector's EOF wait; it does not
stop that descendant. Filesystem/signature/input-stability checks remain in the
caller. This is not runtime admission of the Node helper or main API adoption.

Tests cover callback order, exact/over-limit binary output on both pipes, sticky
rejection, real stdout/stderr flooding, EOF-before-exit, timeout, cancellation,
inherited pipe retention, repeated failures/recovery, and redacted CLI rejection.
Real signed Node release verification is still required in addition to unit tests.

Windows TLS failures and live deployment acceptance are separate open work.
Overall: **repository/local contract NOT passed; live production acceptance pending**.
