# Automatic test-project discovery admission

`DotnetTool.TestAsync` must complete automatic project discovery before shell
execution, durable command submission, or workspace fingerprinting. A project
that cannot be inspected is not equivalent to a workspace with no tests.

## Admission and failure behavior

- Capture `AgentOptions.MaxIndexFileBytes` and `MaxProjectTreeEntries` at tool
  construction (defaults: 2,000,000 bytes per project; 250,000 tree entries).
  Both limits must be positive. Later options mutation cannot widen admission.
- Enumerate with existing `SafeFileTree` containment/reparse-point checks,
  cancellation and total observed-entry limit. Opt into `rejectLinks`; ordinary
  callers retain the previous default of skipping linked entries. Automatic test
  discovery rejects linked files/directories even when their names are not
  `.csproj`, because silently ignoring them cannot prove discovery completeness.
- Ignore ordinary `bin` and `obj` subtrees, but count their directory entries
  against the tree budget. A linked entry is rejected, including linked output
  directories; it is never used as a route outside the admitted root.
- Read each `.csproj` once through existing `SafeFileAccess.ReadAllBytesAsync`.
  This retains bounded reads, no-follow handles, canonical containment and
  post-read checks. An oversize return is a failure, not a skipped project.
- Parse that same byte array using `XmlReader` with DTD prohibited, null external
  resolver, and document/entity character budgets bounded by the file budget.
  XML encoding detection and declarations remain authoritative; this is not
  an implicit conversion of all XML to UTF-8.
- Malformed/DTD/invalid-encoding/oversize/I/O/tree-limit errors become sanitized
  `IOException`; link/authority/access failures become sanitized
  `UnauthorizedAccessException`. No original path, XML content, nested exception
  or exception Data is exposed. Cancellation propagates as cancellation.
- No partial test list or fallback is dispatched after a discovery failure.
  Pre-cancellation is checked before even selecting a configured command, and
  cancellation is checked again before default fallback or per-project dispatch.

## Preserved contracts

Test recognition still uses `IsTestProject=true` or a `PackageReference`
Include/Update for `Microsoft.NET.Test.Sdk`, with the existing local-name and
case rules. Commands remain de-duplicated and sorted as before. A genuinely
admitted tree with no test projects retains `dotnet test --nologo` fallback.
Explicit validated `codingagent.json` test commands remain a separate branch.

Command arguments, result aggregation, stable durable action keys,
`dotnet-tool-command/v3`, `DurableReplayClass.Never`, and the Replay tuple are
unchanged. Public direct and durable entry points are covered by synthetic
no-process-dispatch tests, including positive encoding, exact-budget and
command-identity comparisons against the unfixed baseline.

## Limits

This is discovery admission, not authorization to execute arbitrary MSBuild
content. It does not lock the whole workspace until the later subprocess runs,
create an atomic project snapshot, or establish process/RSS/total parsing-time
limits. Configuration-file admission is now covered separately in
[Quality configuration file admission](QUALITY_CONFIGURATION_ADMISSION.md);
other XML parsing call sites remain separate review surfaces. No model/network call or actual dotnet subprocess
is needed by the discovery-specific tests. Live production acceptance remains
pending, and inherited Unit/Windows TLS failures are not resolved by this change.

Primary references: Microsoft Learn `XmlReaderSettings.DtdProcessing`,
`XmlReaderSettings.XmlResolver`, and `XmlReaderSettings.MaxCharactersInDocument`.
