# Bounded Git HEAD custody readiness

Status: `productionAccepted=false`. This is a scoped local contract, not overall
repository or live production acceptance.

## Contract

The HEAD transaction readiness reader retains at most 8192 UTF-16 code units of
line text, excluding LF/CRLF terminators. It rejects an additional text character
with `GitWorktreeCustodyUnavailableException` instead of truncating, draining an
unbounded line, or accepting a suffix as `prepare: ok`. Its line builder and
single-character scratch storage are bounded independently of the producer's
line length. The underlying StreamReader still owns its normal decoder/read-ahead
buffer; this is not a bound on the entire process, OS pipe, or RSS.

The reader checks the acquisition cancellation token before and after reads,
including reads satisfied from StreamReader's buffered output. A cancelled buffered
`prepare: ok` cannot become a successful readiness result through this helper.
This does not eliminate cancellation races after the last check.

Git's readiness acknowledgement uses LF (or platform CRLF). Both are supported
without consuming the following line; stdout then transfers to the existing single
continuous bounded reader. Bare CR followed by data is deliberately rejected,
unlike generic StreamReader.ReadLineAsync. Empty EOF returns null; a final
unterminated line and final CR at EOF retain the previous parser result. The
existing process-exit and prepared-lock checks still govern custody acquisition.
I/O/disposal failures propagate; malformed/oversized errors never echo the line.

Every parser failure reaches the existing HEAD acquisition failure handler. Its
abort/stop, output drain, lock-absence checks, cancellation category and fencing
rules are not replaced. No lock is automatically deleted. The index transaction,
ongoing stdout/stderr capture limits, process environment, and Replay tuple are
unchanged.

## Regression evidence and limits

The frozen regression source was first run through a mechanically reversible seam
that delegated directly to the old ReadLineAsync call. Of 46 tests, 27 passed and
19 failed: 15 missing size rejections, three malformed-CR acceptances, and one
pre-cancelled buffered readiness acceptance. The suite checks exact limits, ASCII
and multibyte UTF-8 fragmented streams, LF/CRLF, EOF, post-ready handoff, sanitized
errors, early input rejection, cancellation, and original I/O failure identity.

The same source must pass after repair. Existing unchanged GitRepositorySafetyTests
exercise real local Git transactions, normal abort, failed acquisition, killed
guards, retained stale locks and disposal. They are not an oversized child-process
injection test, and unit stream results are not evidence of remote execution,
whole-process memory erasure, or production acceptance. Validation receipts and
open historical failures remain in the classified round report, not source backups.

## Primary references

The first-party Git v2.50.0 `builtin/update-ref.c` contains `report_ok`, emitting
`%s: ok\n` followed by fflush, and calls it after successful prepare. This is a
pinned source reference, not a newest-version claim. Microsoft StreamReader's
ReadLineAsync documentation describes asynchronous line reading and the runtime
maximum-length exception; it is not an application-sized readiness budget.
Bounded HTTPS retrieval hashes and exact excerpts are in the round evidence.
