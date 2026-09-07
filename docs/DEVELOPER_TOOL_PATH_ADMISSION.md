# Portable Developer tool-path admission

Tool paths in Developer actions are workspace-relative protocol values, not arbitrary
native filesystem paths. Native `Path.IsPathRooted` alone is insufficient on Unix:
Windows drive, UNC, device and single-backslash roots are not all native Unix roots.
A drive-relative path such as `C:file.cs` is also not workspace-relative.

`DeveloperActionValidator` rejects blank required paths, either leading separator,
and an ASCII drive-letter/colon prefix before separator normalization. The existing
native rooted-path check remains conservative. It never strips a root, resolves a
full path, changes the action payload, or accesses the filesystem. Valid relative
backslash/slash/mixed paths remain allowed. Dot/parent/empty fragments still reject;
write operations still require the normalized path to match AllowedPaths.
Optional absent InspectProject/Test project selection remains unchanged.

This applies to ReadFile, ReadFileRange, InspectProject, Test and every entry in an
ApplyTextEdits batch (create/update/delete). Validation happens before tool dispatch,
and the real session runner sends RELATIVE_PATH_REQUIRED feedback so the model can
supply a corrected relative path. Durable replay uses the same fail-closed validation;
this repair does not change serialized payloads, Replay tuple, budgets, receipt/journal
contracts or the underlying project path, sensitive-file, containment and no-follow
I/O authorizers. Admission here is not proof that a later file access is authorized.

The actual round472/473 Linux session test lacked the expected absolute-path rejection
feedback. That is not evidence of an observed outside-workspace read/write. New tests
use permissive write globs so an AllowedPaths failure cannot masquerade as root
rejection; session tests assert no dispatch of the invalid action and recovery with
an unchanged relative action, with and without durable journaling.

The native behavior was checked against official dotnet/runtime Path.Unix.cs and
Path.Windows.cs at tag v10.0.0, not claimed as latest. Source excerpts and raw test
results are classified outside the checkout. Windows baseline runtime passes do not
prove Unix behavior: the explicit pre-normalization source contract is a separate
local red/green check. Hosted Linux execution and live production remain pending.
