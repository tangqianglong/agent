# Native process path NUL admission

`ProcessRunner` and the Git custody guard start-info factory now reject embedded
NUL in physical `FileName` and `WorkingDirectory` before constructing start info,
reserving cleanup capacity, or starting a child. Both use `ProcessPathPolicy`.
The fixed `ArgumentException` identifies the field without echoing its contents.
Existing logical/native argument capture and rejection take precedence; filename
path rejection precedes working-directory path rejection.

## Reproduced gap and frozen regression oracle

On the local Windows runtime, pristine production ran four controlled children
using the prefix of a working directory containing a NUL and a fixed suffix.
Two leading-NUL cases instead returned the existing OS-error failure (native 123).
Neither behavior satisfies deterministic rejection before native dispatch.
The child uses an absolute system `cmd.exe`, `/d`, and a fixed echo/cwd command;
it writes no file canaries and does not change the parent's environment.

Malformed executable filenames are **never launched by these tests**. A held,
saturated cleanup gate blocks pristine dispatch, while factory tests construct
start info without starting it. These cases establish admission ordering, not
an observed executable-filename alias or executable supply-chain attestation.

The 38 tests were frozen against unchanged parent production: 17 failed and 21
passed. They cover Runner/Host working-directory NUL, filename NUL before cleanup
admission, both Git factory fields, filename-first and argument-first precedence,
six real valid/default-cwd dispatches, twelve unchanged raw path/default cases,
and the ordinary saturated-gate control. The same frozen assertions are used for
GREEN. The POSIX fixture branch is not local POSIX runtime attestation.

## Deliberately narrow scope

This is NUL-only native transport admission, not path authorization. No existence,
containment, normalization, executable identity, length, or Unicode policy is
added. Null and empty retain existing `ProcessStartInfo` defaults; other text is
preserved without claiming it names an existing or authorized file. Logical-only
filename/cwd metadata is not newly restricted. Arguments/environment/redirection,
cleanup/custody ownership, timeout behavior, and Replay identity are unchanged.
Strings are immutable, so this repair does not introduce a snapshot abstraction.
It does not solve general path aliases, filesystem TOCTOU, all command-start sites,
or command authorization races.

## Acceptance boundary

Scoped claim after recorded local gates:
**repository/local contract passed; live production acceptance pending**.
The full objective remains
**repository/local contract NOT passed; live production acceptance pending**.
Cached NuGet direct/transitive auditing does not attest advisory-feed freshness.
Real GitHub/Azure/Kubernetes/SQL/OIDC/Sigstore/GHCR acceptance remains separate.
