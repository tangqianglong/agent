# Native process argument snapshots

`IReadOnlyList<string>` exposes a read-only interface, not a detached immutable
vector. A producer may return different values through its indexer and enumerator,
or change a value between reads. Validating the indexed view and later enumerating
the producer can therefore dispatch or display values that were never admitted.

## Admission contract

`CommandArgumentPolicy.CaptureProcessTransportValid` reads the source count once,
rejects a negative count or more than 256 entries before allocation/index access,
and reads each index once into a private bounded array. The existing raw transport
validator then validates that array: no null elements, at most 4,096 UTF-16 code
units per element and 16,384 in aggregate, well-formed UTF-16, and no embedded NUL.
Well-formed non-NFC text is preserved without normalization. No caller enumerator
is used. Errors retain their argument parameter names and do not echo argument
contents. Producer exceptions propagate before process creation/cleanup admission.

Consumers use only captured values:

- `ProcessRunner` captures logical and native arguments before formatting or launch.
  When both vectors reference the same object, it reuses one snapshot. Otherwise,
  each is independently captured; diagnostics use the logical snapshot and
  `ProcessStartInfo.ArgumentList` uses the native snapshot.
- Raw `CommandDisplay.FormatProcessArguments` captures before formatting and keeps
  its existing formatted-text validation.
- `GitWorktreeCustodyLease.CreateGuardProcessStartInfo` admits and captures before
  copying arguments. Environment policy, redirection and custody protocols remain
  unchanged.

## Scope limits

This is not a transactional, point-in-time snapshot across arbitrary producer
mutations. It guarantees validation of the values actually captured and reused.
Arbitrary user-defined count/indexer code can still block or throw. The implementation
does not time-limit that code or synchronize the producer.

Strict durable `CommandDisplay.FormatArguments`, canonical identity validation,
higher-level authorization data and Replay tuples are unchanged. This is not a
claim that all mutable command authorization inputs are concurrency-safe. It also
does not change executable identity, shell quoting, environment semantics, launch
cancellation, output settlement or process cleanup behavior.

## Regression evidence

`ProcessArgumentSnapshotTests` exercises existing Runner, Host, raw display and Git
factory surfaces. All 43 tests were frozen against pristine parent production.
The baseline produced 30 failures and 13 passing controls. Real local Windows
children executed alternate enumerable arguments despite different validated
indexed values, including NUL-truncated and over-count enumerations. The tests
also cover one-time source observation, malformed indexed inputs, negative count,
producer failure before cleanup, maximum count, ordinary vectors and raw Unicode.
The fixture launches the absolute system command interpreter without file canaries
or parent-environment edits; fixture identity is not supply-chain attestation.
POSIX fixture branches require separate platform verification.

Validation records distinguish local results, cached direct/transitive NuGet
vulnerability audit (advisory freshness not independently attested), and live CI
or deployment acceptance. A completed scoped check supports only:
`repository/local contract passed; live production acceptance pending`.
The overall production objective remains pending.
