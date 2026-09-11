# Git attribute result admission

## Fail-closed contract

Before ordinary CommitAsync, leased CommitAsync, or CreateCommitObjectAsync can
request a mutation, successful `git check-attr -z filter merge -- <pathnames>`
output must establish complete evidence for every normalized selected pathname:

- Exactly one `filter` record and one `merge` record for each requested path.
- Each record is `pathname NUL attribute NUL value NUL`; the final NUL is required.
- Path/attribute identity uses exact, case-sensitive matching. No unknown or
  duplicate pairs, omitted paths/attributes, empty fields, or extra framing.
- Only the exact lowercase `unspecified` and `unset` protocol markers are allowed.
  Case variants such as `UNSET` are named values, not safe markers.
- Record ordering is not an admission requirement; coverage and identity are.

An empty, malformed, mismatched, or incomplete successful response is rejected
before `add`, `read-tree`, or another mutation is requested. Failed shell commands
remain fail-closed. Inspection receives pathnames; mutation still receives literal
pathspecs. Existing environment, lease, normalization, and fingerprint policies stay
unchanged, as does the Replay tuple.

## Why exit code zero is insufficient

ProcessRunner retains bounded head/tail command output. Reading below its separate
hard transfer limit can succeed with a middle-truncated string. That diagnostic
format is not a complete machine-readable protocol. The previous parser removed
empty fields and checked only triple divisibility and case-insensitive values;
it did not bind returned records to the requested paths/attributes.

The native regression uses real read-only Git and the unchanged ProcessRunner.
Three selected paths produce188characters with a middle-path `filter=evil` value.
A46-character retention budget (within the unchanged command output policy) drops
that value and returns a successful capture with a misleading three-field frame.
The new admission contract rejects this capture; an untruncated control rejects the
actual driver. Separate native cases demonstrate Git preserves named-value case.

## Regression safety and scope

`GitAttributeResultAdmissionTests` exercises all three public mutation entry paths:
malformed framing/coverage, exact-case named values, complete safe records in either
order, actual bounded native capture, and native mixed-case driver values.

The native adapter creates only a tiny `CreateNew`-owned external attributes file
in the existing temporary directory. Its command-line `core.attributesFile`
override applies only to a read-only test process. No driver, repository, checkout,
index, or persistent Git configuration is installed. Every requested mutation is
recorded and physically blocked; safe controls intentionally reach that block.
The fixture removes only its exact owned file after verifying its contents.
Existing related native repository tests retain their own independent behavior.

Legacy GitTool test shells now provide complete filter+merge transcripts, rather
than an empty or partial success response. Their mutation/lease assertions are not
relaxed. The previous pathname regression remains unchanged.

## Explicit limitations

Git's textual attribute protocol is intrinsically ambiguous if an actual named
attribute value is exactly a reserved marker such as `unspecified`. Strict parsing
alone does not distinguish those meanings or certify every Git driver policy.
Directory selection versus recursive staging is a separate boundary, not repaired
here. This change does not make arbitrary incomplete output recoverable, broaden
output budgets, or claim live provider/CI/deployment acceptance.

Reference: official Git `Documentation/git-check-attr.adoc`, OUTPUT section. The
bounded HTTPS receipt and exact upstream-content hash are in the classified
round612 evidence; no upstream source is copied into this repository.

Scoped validation status is recorded in the round612 report. Overall production
acceptance remains pending; historical failing/NotExecuted tests are not passes.
