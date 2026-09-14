# File tool policy custody

## Owned resource policy

`FileTool` captures three raw scalar limits when constructed:

- `MaxWorkspaceFiles`: maximum readable file names returned by listing.
- `MaxProjectTreeEntries`: tree-entry traversal budget, including entries later ignored.
- `MaxIndexFileBytes`: physical input byte limit for model reading and file hashing.

The tool no longer retains the caller-owned `AgentOptions` object. Later edits
cannot relax or unexpectedly tighten an existing instance's listing/read/hash
admission, repair its initially invalid limits, or merge the policies of
separately constructed instances. Both direct caller edits and edits triggered
by the injected path validator are covered. Construct a new tool to adopt a
new policy; concurrent caller edits during construction are not an atomic
snapshot contract.

Raw scalar range checks retain their existing use-time behavior. No new global
`AgentOptions.Validate` call, default, ceiling or clamping is introduced. An
intentional null-configuration hardening is separate: null `AgentOptions` now
throws `ArgumentNullException` with parameter `options` at construction. The
old primary constructor accepted null and failed only on a later dereference.
No validator or indexer operation is invoked by construction.

The public constructor signature and all `IFileTool` method signatures remain
unchanged. Existing injected validator/indexer references are retained; this
change does not clone them or make an independently mutable implementation safe.

## Preserved security and behavior

- Directory containment, no-follow/reparse checks and safe opened-handle reads.
- Sensitive-path exclusion and content-secret rejection before returning text
  or a hash to the model.
- Existing ignored-directory behavior: ignored/sensitive entries still consume
  the tree budget, but excluded files do not consume returned-name capacity.
- Resource exceptions and their sanitized messages at the original operation.
- Physical byte accounting, BOM decoding and SHA-256 over decoded UTF-8 text;
  this is not a new raw-file hash format.
- Search query/result-count admission before validator/indexer calls, followed
  by the same indexer delegation and cancellation checks around awaited calls.
- Read-only semantics: listing, reading, hashing and searching do not write files.
- Replay tuple:
  `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

No global immutable configuration, hot reload, distributed budget, global
indexer policy snapshot, cryptographic certification or live production
acceptance is implied.

## Frozen regression evidence

`FileToolPolicyCustodyTests` contains 84 cases. On the unchanged parent, 45 fail
and 39 controls pass. Of the failures, 44 reproduce configuration custody
changes (32 mutation cases, 8 caller-repaired invalid policies, 4 separate
instances); one specifies the intentional early null-configuration rejection.

The 39 controls cover unchanged valid and invalid policies, physical byte
boundaries for Unicode/BOM text and hashes, traversal/sensitive paths, secret
content, ignored-entry accounting, cancellation, and search delegation/admission.
Search tests coordinate actual suspended indexer awaits with task completion
sources, release in `finally`, and drain execution before fixture cleanup.
These are deterministic fake-indexer controls, not live semantic-index evidence.

Only tiny GUID-owned fixtures are used in the existing runtime scratch path.
Ownership marker, synthetic canary, canonical direct-child identity, every
ancestor and all entries are checked before fixture-only recursive cleanup.
No user/CRM files, repository copies, real Git/SQL/remote commands or new
output/toolchain roots are involved in the fixtures.

GREEN must use identical frozen test bytes. Raw TRX identities/projects,
inherited outcomes, Release build, formatting, static Gates and NuGet audit
are recorded in the round682 evidence directory, not certified by this text.
Cached direct/transitive vulnerability audit does not independently attest
advisory feed freshness. Existing skipped, failed or excluded tests remain
unresolved unless separately evidenced; this scoped suite is not a full-suite
or hosted CI replacement.

## Primary-source comparison

Microsoft's official options documentation distinguishes cached/snapshot values
from monitor-driven changes. Its Semantic Kernel FileIOPlugin GitHub source
shows an allowed-folder setter copying the incoming collection. These inform
the ownership distinction only; no upstream implementation is copied or used
to replace this repository's stronger bounded-read and secret checks.

- [ASP.NET Core options](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/configuration/options?view=aspnetcore-10.0)
- [Semantic Kernel FileIOPlugin source](https://github.com/microsoft/semantic-kernel/blob/main/dotnet/src/Plugins/Plugins.Core/FileIOPlugin.cs)

After this scope passes its recorded checks:
`repository/local contract passed; live production acceptance pending`.
Overall goal:
`repository/local contract NOT passed; live production acceptance pending`.
