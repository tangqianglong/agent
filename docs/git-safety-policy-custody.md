# Git repository safety policy custody

## Instance-owned scan policy

`GitTool` captures both settings it consumes from caller-owned `AgentOptions`
into private readonly integers during construction:

- `MaxWorkspaceFiles`: the existing count of directories visited by the
  working-tree attribute scan, including the repository root. It is not a new
  limit on returned files or every filesystem entry.
- `MaxIndexFileBytes`: the existing physical-byte admission threshold for
  working-tree `.gitattributes` and the common directory's `info/attributes`.

The tool no longer retains the options object. Later caller edits cannot relax
or tighten an existing tool's scan admission, repair its initially invalid
limits, or change a second call. Different instances have separate policies.
This includes edits while the actual root, marker and common-directory shell
queries are suspended. A newly constructed tool adopts a new policy.

The public constructors and default values remain unchanged. Raw nonpositive
limits still construct and reject at their original scan comparisons; no
clamping, global `AgentOptions.Validate`, or new maximum is introduced. The
separate intentional API hardening is explicit: null options now throws
`ArgumentNullException` with parameter `options` during construction. Previously
null was accepted until an incidental later dereference. Construction still
invokes no shell operation and retains the injected shell identity.

## Preserved fail-closed boundaries

- Working-tree, nested and common-info attribute coverage, directory visit
  accounting and the existing byte threshold comparison.
- Attribute driver rejection, binary/UTF-8 handling, disabled BOM-selected
  UTF-16/32 decoding, whitespace/comment and case behavior.
- Reserved workspace-marker checks, strict Git path/protocol/diagnostic
  admission, HEAD grep flags and result classification.
- Controlled Git command arguments and environment, mutation authority,
  cancellation checks around awaits, and existing failure messages.
- Replay tuple:
  `openai-transport/v8 | semantic-kernel-json/v10 | bdb691a78292b62167d91b31e598c153ee920a2673d0b3079e42c7ea82f54dec`.

This patch does not redesign the existing FileInfo/StreamReader scan. It does
not prove atomic filesystem snapshots, remove a size-check/read race, impose a
new bound on concurrent file growth or line allocations, or isolate a mutable
injected shell. No global immutable options, concurrent-constructor atomicity,
hot reload, native Git certification or live production acceptance is implied.

## Frozen regression evidence

The new suite has 91 cases. On the unchanged parent, 56 fail and 35 controls
pass. Of the failures, 55 reproduce custody defects: 40 mutation cases across
three scan surfaces and their relevant await boundaries, six caller-repaired
invalid limits, three separate-instance cases and six repeated-call cases.
The other failure specifies the intentional early-null rejection separately.

The 35 controls cover unchanged admission/nonpositive rejection, defaults,
unrelated invalid settings, exact physical-byte boundaries with Unicode/BOM,
dangerous root/nested/info attributes, diagnostic Git evidence, cancellation,
and two already-completed scans that the old implementation did not repeat.
The latter two are passing controls, not newly fixed regressions.

Fixtures are tiny GUID-owned synthetic directory trees in existing scratch.
The fake shell accepts only the exact read-only query sequence and invokes no
real Git, SQL or remote command. Task completion sources use asynchronous
continuations, a 15-second barrier wait, release in `finally`, and execution
draining before cleanup. Marker, canary, canonical direct-child identity,
ancestors and all entries are verified before fixture-only recursive cleanup.
No user/CRM files or repository copies are involved.

GREEN must use the same frozen bytes. Raw TRX identities/projects, inherited
outcomes, Release build, formatting, Gates and audit in the round683 report are
authoritative, not this prose. The selected regression suite does not replace
historical full-suite or hosted CI results. Cached direct/transitive NuGet
audit does not independently attest advisory feed freshness.

## Primary-source comparison

Official Git documentation describes per-path attributes in `.gitattributes`
and `info/attributes`; these are security-sensitive scan surfaces. Microsoft's
Semantic Kernel FileIOPlugin source copies supplied allowed folders into a
HashSet. The latter is an ownership comparison only, not an equivalent Git
scanner or a source of this patch's implementation.

The round683 evidence records bounded direct HTTPS reads after web search
returned no usable content. The direct-read record supersedes the preliminary
retrieval attribution. No upstream code was imported and no latest or pinned
upstream revision is claimed.

- [Git attributes](https://git-scm.com/docs/gitattributes)
- [Semantic Kernel FileIOPlugin source](https://github.com/microsoft/semantic-kernel/blob/main/dotnet/src/Plugins/Plugins.Core/FileIOPlugin.cs)

After this scope passes its recorded checks:
`repository/local contract passed; live production acceptance pending`.
Overall goal:
`repository/local contract NOT passed; live production acceptance pending`.
