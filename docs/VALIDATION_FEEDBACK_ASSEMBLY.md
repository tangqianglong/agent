# Bounded validation feedback assembly

`AgentOrchestrator.BuildValidationFeedback` feeds automatic repair scope/context and the final source-integration validation failure message. It now appends labels, stdout, stderr and separators directly into the existing `BoundedTextBuffer`; it no longer interpolates each full command, joins full gate outputs or concatenates the whole validation transcript before truncation.

## Actual producer limits and why this matters

The built-in process runner validates a maximum of150,000 UTF16 characters per output stream (default100,000). Built-in quality configuration supports restore/build/test/format/lint, with at most two distinct additional gates and short-circuiting on failure. Thus ten output streams contribute at most1.5M characters plus headers/separators on that path, not unbounded input. The feedback default is120,000characters and its existing validated maximum is10,000,000. Even within producer bounds, copying whole outputs merely to discard their middle creates avoidable managed allocations during repair/final failure handling.

This change bounds formatter-owned text accumulation by the existing feedback budget. It does not bound or release already-owned command strings, native memory, external tool allocation, whole-job RSS, gate metadata from arbitrary custom providers, or concurrent mutable inputs. Gate names still use invariant uppercasing; built-in names are fixed small labels. This is an allocation-reduction improvement, not a claim that upstream output was unlimited or that the process now has a hard memory guarantee.

## Compatibility and failure behavior

- Exactly the same RESTORE/BUILD/TEST headers, optional null stages/streams, LF separators and dictionary-order uppercase quality-gate labels.
- Exactly the same head/tail retention, truncation marker, odd/even cutoff and tiny-budget behavior; the existing buffer implementation is unchanged. Latest diagnostics are not replaced with prefix-only output.
- Missing optional base-stage results remain empty; a null configured-gate result still throws rather than being silently accepted. A null summary or gate collection also throws; malformed private inputs cannot return partial feedback.
- No changes to validated configuration ranges, parser budget, diagnostic membership, repair write authority, durable identities, execution/cancellation handling or Replay tuple.

## Tests and evidence scope

New scalar tests compare final strings with a frozen pre-change formatter across budget boundaries, nullable stages/streams, Unicode/CRLF/control characters, invariant casing/order, a150-sample deterministic mixed-fragment corpus and invalid null inputs. Two production-sized allocation cases construct five commands with exactly100k/150k characters per stream and the default120k retained budget. After warmup, `GC.GetAllocatedBytesForCurrentThread` measures one synchronous formatter invocation; command construction, reference formatting and assertion/output work are outside that interval. The fixed1,504,000byte test envelope includes the returned feedback but is not an OS memory quota or native/GC-live measurement.

Two real `RunAsync` cases exercise early build failure and late lint failure, verifying the exact feedback delivered to BuildFixer, retained latest diagnostic, unchanged Sample.cs-only repair scope, successful revalidation and actual final local fixture content. They use fake command/agent providers with real local orchestration/workspace/index/patch flow, not live compiler/LLM/SQL acceptance.

repository/local contract NOT passed; live production acceptance pending
