# Retained-reference reaper diagnostic exception isolation

The six diagnostic logging sites in RetainedGitReferenceReaper use a synchronous best-effort guard. An ordinary ILogger exception, including logger-originated OperationCanceledException, cannot prevent approval-drift quarantine/retry persistence, abort fair candidate processing, or fault the hosted sweep solely because diagnostics failed. Direct OutOfMemoryException and StackOverflowException are excluded from the guard; this is not recursive classification of aggregate inner exceptions.

The guard contains only the existing logging call. Original levels, structured templates/values and exception arguments remain unchanged for working providers. It does not perform recursive error logging. These messages are diagnostics, not authoritative security audit records or durable acknowledgments. A failing provider may lose the message; this patch adds no delivery guarantee or loss metric.

Store transitions remain awaited and authoritative: CAS false stays conflict, persistence failures are not converted to success, invalid claim receipts authorize neither downstream Git work nor receipt-based writes, and original caller cancellation still propagates. SQL/schema, claim authority, recovery budget, startup barrier, cursor ordering and Replay tuple are unchanged. Core fatal-exception and cancellation filters are unchanged.

This is exception isolation, not asynchronous/nonblocking logging. A blocking or noncooperative ILogger can still delay work; no hard wall-clock guarantee, queue, dispatcher or async callback is introduced. Other background reapers are outside this scope.

Tests invoke the actual reaper sweep and BackgroundService lifecycle with controlled local ledger/Job/Git/logger dependencies. They do not establish live SQL/TDS/TLS/Git or deployed-host acceptance. Windows TLS failures and live infrastructure acceptance remain unresolved.

repository/local contract NOT passed; live production acceptance pending
