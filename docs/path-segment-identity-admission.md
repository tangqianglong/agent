# Filesystem admission must inspect the exact path segments

## Security boundary

`SafePathGuard.EnsureContainedPath` validates containment and rejects directory links, reparse
points and non-directory ancestors before project file operations. Splitting a normalized
relative path must not change its component names. Whitespace is filename data when supported
by the host filesystem, not optional command formatting.

Previously the split used `TrimEntries`. A path containing a leading-space or Unicode-whitespace
directory could be validated against a different trimmed directory. A whitespace-only directory
could disappear entirely from the checks. An ordinary trimmed decoy could therefore hide the
actual directory link or non-directory ancestor. Likewise, an existing decoy could be mistaken
for evidence that a different missing file exists, while legitimate whitespace-named paths were
incorrectly rejected.

The guard now splits only on platform directory separators and removes empty separator entries;
it preserves each remaining segment exactly. Existing full-path normalization, lexical containment,
root checks, reparse-point rejection, ancestor type checks and missing-path behavior are unchanged.
The fix does not silently map a rejected path to an alternative name or grant a fallback.

## Executable evidence

The failure-first test class calls the actual path guard, public `ProjectPathValidator` and public
`FileTool` read/hash boundaries. It covers leading ASCII space, leading/trailing Unicode whitespace,
whitespace-only segments, nested paths, missing exact targets with existing trimmed decoys,
non-directory ancestors hidden by decoys, actual directory links and ordinary-name controls.
A same-project directory link is significant: final handle containment alone does not enforce the
separate policy that intermediate links must be rejected. Real FileTool reads exercise that case.

The first candidate incorrectly expected a wholly whitespace public request to be accepted.
Its initial 61-test RED (57 failures/4 passes) and GREEN (60 passes/1 failure) are retained.
The API was not relaxed: the filesystem-name case now uses explicit dot-relative spelling, and
four invalid-request controls were added. The corrected 65-test file was refrozen and rerun
against byte-identical original production: 56 failures/9 passes, then all 65 passed with the
single split fix. No corrected test was edited after that authoritative RED. The formerly invalid
request expectation is a positive control, not an additional fixed production regression.

Links target only directories in one uniquely owned temporary fixture container. Some targets
are outside the fixture's project root, never outside the owned container. Windows tests create
real junctions; other supported hosts use directory symbolic links through the existing helper.
Link-creation failure fails the test instead of silently passing or skipping its security probe.
Cleanup records exact created links/files/directories, verifies absolute fixture containment,
removes the links themselves first and uses only nonrecursive deletion. No user files or Git
repositories/metadata are created or removed. Existing tests and the helper are not modified.

The suite establishes the local platform contract only; Linux/macOS production behavior still
requires execution there. It does not close concurrent filesystem substitution/TOCTOU races,
provide atomic ancestor-handle custody, change platform path canonicalization, loosen sensitive
file/content filtering, or alter command dispatch, mutation receipts, lease logic or Replay.
NuGet direct/transitive audit remains mandatory; cached audit results do not attest feed freshness.

Scoped completion requires the frozen tests, inherited exact outcomes/projects, broader relevant
path/file tests and unchanged build/format/Gates to pass. It is not full production acceptance.

Scope after verification: **repository/local contract passed; live production acceptance pending**.
Full goal: **repository/local contract NOT passed; live production acceptance pending**.

## Primary references

- [StringSplitOptions](https://learn.microsoft.com/en-us/dotnet/api/system.stringsplitoptions?view=net-10.0).
- [Windows hard links and junctions](https://learn.microsoft.com/en-us/windows/win32/fileio/hard-links-and-junctions).

Round651 stores bounded in-memory official retrieval hashes, with original failed source-marker
observations and correction receipts retained. These are not a latest-version claim or a copy
of upstream source code. The initial unusable web-tool commentary citations were retracted;
only the actual successful official retrievals and executable local results support this record.
