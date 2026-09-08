# Quality configuration file admission

All direct and durable DotnetTool restore, build, test and configured-quality-gate
entry points admit `codingagent.json` before shell execution, durable submission
or workspace fingerprinting. An existing but unreadable configuration is not an
absent optional configuration and cannot silently enable default commands or
empty gates.

## File boundary

- Check cancellation before metadata lookup, after reads/parse, and before command
  dispatch. Propagate cancellation rather than converting it into an IO/config
  failure. An empty required-gate result does not bypass pre-cancellation.
- Only FileNotFoundException/DirectoryNotFoundException from the initial metadata
  lookup mean optional absence. A disappearance or any other failure during the
  later admitted read fails closed, not back to defaults.
- Reject a directory or reparse-point configuration. For a present file, use the
  existing SafeFileAccess reader to check root/ancestor/target authority, open
  no-follow handles, bound initial length and streamed bytes, and revalidate
  after reading. Root/ancestor links cannot supply command configuration from
  outside the admitted workspace. This reuses the constructor-captured
  AgentOptions.MaxIndexFileBytes budget used by test-project discovery; later
  options mutation cannot widen admission.
- Decode the bounded bytes with the existing strict BOM-aware decoder: UTF-8
  with/without BOM, and BOM-marked UTF-16/UTF-32 little/big endian remain valid.
  Malformed encoding is rejected instead of replacement-decoded configuration.
- File/directory/size/decoding/IO failures become sanitized IOException; links
  and access failures become sanitized UnauthorizedAccessException. JSON and
  null/unsupported requiredGates failures use InvalidOperationException. These
  admission errors carry no nested exception, Data, private path or gate value.

## Compatibility and limits

The existing Web JSON semantics remain: case-insensitive property names,
optional/nullable command lists and extension members are not newly prohibited.
This is bounded configuration-file admission, not a new closed JSON schema,
configuration authentication, or authorization to run arbitrary MSBuild content.
Argument allowlists, verify-only format/lint policy, ordered/de-duplicated gates,
healthy command arguments, durable contexts, dotnet-tool-command/v3 and replay
classes are unchanged. The Replay tuple is unchanged.

An initially absent configuration retains existing default behavior and defers
test-tree validation to the separate discovery boundary, including its existing
absent-configuration root-link rejection. No workspace snapshot or lock lasting
until the later subprocess runs is claimed; an initially absent configuration
can appear later. Size bounds do not establish a separate process/RSS/time budget.
The tests use isolated files and recording shell/durable/fingerprint fixtures,
not real subprocesses or SQL. Directory junction coverage requires actual owned
links and cannot silently pass when unavailable; final file-symlink races and
live production execution are not claimed as newly exercised coverage.

240 additive tests cover all four entry points in direct and durable modes,
unsafe file admission, genuine owned links, cancellation, captured limits,
exact byte boundary and 88 healthy controls with command/identity projections.
The initial compile-only xUnit1026 failure was corrected by using the theory
mode in an added assertion before executable red. The first executable red
retains 104 passed / 136 failed; all 88 healthy controls passed. No inherited
test is edited, and no test assertion is weakened to hide a failure. The initial
verify-only format gate subsequently required two initializer line breaks and
one final CRLF-to-LF correction in the new test file; no semantic test change.

Primary API review: Microsoft Learn File.Exists and File.GetAttributes, with
actual default-TLS HTTPS response metadata retained in classified round520
evidence. Current repository SafeFileAccess/TextContentHasher source and actual
local tests establish this implementation's behavior, not upstream API prose.
Existing full-suite failures and live production acceptance remain unresolved.
