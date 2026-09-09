# Native validator Windows launch admission

`tools/ci/run_bounded_process.py` rejects implicit Windows script dispatch before
creating a child. On Windows it resolves the command with `shutil.which`, resolves
the existing target strictly, and requires a case-insensitive `.exe` or `.com`
suffix on that canonical target. The same path is passed as `Popen(executable=...)`;
checking a path and then independently searching `argv[0]` would not suffice.
Original arguments remain a list, stdin remains DEVNULL, and shell remains false.

A rejected non-native Windows target returns126 with a fixed diagnostic that does
not contain its path or arguments. Missing targets and resolution/launch OS errors
retain127; a symlink-resolution loop also fails closed. POSIX execution/search and
explicit shebang-script behavior are unchanged. Native success, ordinary nonzero
status, binary output, and the existing initial timeout/kill behavior are unchanged.
This is a deliberate restriction for a native validator launcher, not a general
Windows script runner. Existing Kubernetes validation invokes pinned native EXEs.

## Verification and scope

The additive test file is `tools/ci/tests/test_native_launch_admission.py`. Existing
production/release unittest discovery includes it without a workflow change.
Windows real-process fixtures cover .cmd/.bat case variants, extensionless PATH
batch selection, absolute/extensionless/relative native execution and literal shell
metacharacters. Cross-platform mocks cover canonical-target rejection, exact
executable pinning, .exe/.com case variants, missing resolution and redacted failure.
Mocks are not evidence of a real Windows symlink/COM execution test. Native Windows
fixtures skip on other platforms; actual POSIX execution needs a POSIX runner.

Unchanged-baseline tests demonstrate that absolute batch files can execute despite
shell=False. Corrected-fixture red and implemented green use identical assertions;
two independent enforcement mutations (allowlist and pinning) are rejected. Original
red receipts, including three additive mock-setup errors corrected before final
validation, remain preserved. No inherited assertion or exclusion was weakened.

## Remaining limitations

- This is not executable identity verification, a process sandbox, or a process-tree
  kill guarantee. It does not make untrusted native executables safe. An explicitly
  requested native shell/interpreter is still a native executable.
- Canonical pathname pinning prevents a second PATH lookup; it does not hold an
  immutable file handle or close filesystem replacement/TOCTOU races. The caller's
  existing binary SHA256/custody and workspace access boundaries remain required.
- Captured stdout/stderr still have no size cap. After initial timeout the second
  communicate still has no timeout and descendants may retain pipes. This change
  does not solve those rejected round538 design issues. The CLI description now
  accurately limits its timeout claim to the initial wait.
- No new dependency, lockfile, Replay tuple, release policy or live infrastructure
  setting is changed. Local test success is not hosted or production acceptance.

**repository/local contract NOT passed; live production acceptance pending**
