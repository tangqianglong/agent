from __future__ import annotations

import argparse
import hashlib
import re
import stat
import sys
from pathlib import Path

GH_VERSION = "2.97.0"
GH_LINUX_AMD64_SHA256 = "a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112"
GH_LINUX_AMD64_BINARY_SHA256 = "141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409"
INSTALL_STEP_NAME = "Install checksum-pinned GitHub CLI for attestation verification"
INSTALL_STEP = f"- name: {INSTALL_STEP_NAME}"
HARDENED_VERIFIER_JOBS = frozenset(
    {
        ("production-ci.yml", "attest-event-archive-restore"),
        ("production-ci.yml", "attest-llm-token-reservation-recovery"),
        ("release-image.yml", "sign"),
    }
)
HARDENED_BASH_SHELL = "/usr/bin/bash --noprofile --norc -euo pipefail {0}"
HARDENED_BASH_JOB_BOUNDARY = (
    "    defaults:\n"
    "      run:\n"
    f"        shell: {HARDENED_BASH_SHELL}\n"
)
HARDENED_BASH_STARTUP_ENV = (
    "    env:\n"
    '      BASH_ENV: ""\n'
    '      ENV: ""\n'
)
EXPECTED_VERIFIERS = {
    "production-ci.yml": {
        "attest-event-archive-restore": 1,
        "attest-llm-token-reservation-recovery": 1,
    },
    "publish-evaluation-fixture-registry.yml": {"publish": 1},
    "release-image.yml": {"sign": 2},
    "release-csi-probe-image.yml": {"attest_inventory": 2},
    "release-azure-key-vault-verifier-image.yml": {"attest_sign": 2},
    "verify-azure-key-vault-release.yml": {"verify": 1},
}
EXPECTED_VERIFIER_STEPS = {
    ("production-ci.yml", "attest-event-archive-restore"): (
        "Cryptographically verify exact GitHub attestation identity",
        "fc258c9082d501971ca04256ba5ba91d0d2b58358c08760229a40bd3fd9a9ceb",
    ),
    ("production-ci.yml", "attest-llm-token-reservation-recovery"): (
        "Cryptographically verify exact LLM recovery GitHub attestation identity",
        "e542817c3347b91723300ea0b2d497308c59f5c1c321aaf01d75e57fa46dc5c1",
    ),
    ("publish-evaluation-fixture-registry.yml", "publish"): (
        "Cryptographically verify exact GitHub attestation identity",
        "5f5a9ac6de4a6fbe63ef973460c9ccd5d44bad74ae61651681e166da6e27ba31",
    ),
    ("release-image.yml", "sign"): (
        "Verify current and registry-published GitHub attestations",
        "1bcc157a94fc421d5ad870f6073d1bf3c0f05c3165356fed47eaae2b38605c52",
    ),
    ("release-csi-probe-image.yml", "attest_inventory"): (
        "Verify current and registry-published CSI probe attestations",
        "47b8cf88b0450c500bb48a6e2c43ebe0c592c20acf7b610134082cd37b3f8eb6",
    ),
    ("release-azure-key-vault-verifier-image.yml", "attest_sign"): (
        "Verify current and registry-published protected verifier attestations",
        "2317c45bbf818edf6c6cecee46e946ea3aa88b3f4ca37932debd0e97084a119a",
    ),
    ("verify-azure-key-vault-release.yml", "verify"): (
        "Verify registry-published verifier provenance and SBOM attestations",
        "a5650e2645ec90b21661b63e44d690914a74ac3226265efebfc1c2003ede7a3d",
    ),
}
EXPECTED_VERIFIER_JOBS = {
    ("production-ci.yml", "attest-event-archive-restore"): "9069250216683ee46b1669f0b970563c3254f043b0f4178552b01ea0ce90523c",
    ("production-ci.yml", "attest-llm-token-reservation-recovery"): "d053d4a7eac8e8b83064eda5db0689ff54f2a90e00b793f4d78151d16ed2c1d1",
    ("publish-evaluation-fixture-registry.yml", "publish"): "77d379e3a12bdf1fe17a3a92a88f3dd9747f3e775e597f226a892c6ad7790c1b",
    ("release-image.yml", "sign"): "4d28d09dde955412096c07154166c8999fb3e00178f5d9b51ad6e179e49dcda8",
    ("release-csi-probe-image.yml", "attest_inventory"): "89c5b468cc9e3dd0478d632ea9bd64a9b3fd3a83252d6c4a4ce26d0666cf2eeb",
    ("release-azure-key-vault-verifier-image.yml", "attest_sign"): "53f37f9081f5c404e4230d0821a2086ab2459bd2da23ee0e9e730a0c46b457a9",
    ("verify-azure-key-vault-release.yml", "verify"): "9205cf8ae9b2f25bbf678306d0e31392ae9071a246d2182f6f6ce7962a0e4e53",
}
EXPECTED_JOB_IF = {
    ("production-ci.yml", "attest-event-archive-restore"): """    if: >-
      needs.test-build-scan.result == 'success' &&
      github.event_name == 'push' &&
      github.ref == format('refs/heads/{0}', github.event.repository.default_branch)
""",
    ("production-ci.yml", "attest-llm-token-reservation-recovery"): """    if: >-
      needs.test-build-scan.result == 'success' &&
      github.event_name == 'push' &&
      github.ref == format('refs/heads/{0}', github.event.repository.default_branch)
""",
    ("publish-evaluation-fixture-registry.yml", "publish"): "    if: needs.preflight.result == 'success'\n",
    ("release-image.yml", "sign"): None,
    ("release-csi-probe-image.yml", "attest_inventory"): None,
    ("release-azure-key-vault-verifier-image.yml", "attest_sign"): None,
    ("verify-azure-key-vault-release.yml", "verify"): None,
}
CANONICAL_INSTALL_STEP = f'''      - name: {INSTALL_STEP_NAME}
        shell: bash
        run: |
          set -euo pipefail
          version="{GH_VERSION}"
          archive="gh_${{version}}_linux_amd64.tar.gz"
          archive_expected="{GH_LINUX_AMD64_SHA256}"
          binary_expected="{GH_LINUX_AMD64_BINARY_SHA256}"
          curl --fail --silent --show-error --location \\
            --proto '=https' \\
            --proto-redir '=https' \\
            --tlsv1.2 \\
            "https://github.com/cli/cli/releases/download/v${{version}}/${{archive}}" \\
            --output "${{archive}}"
          echo "${{archive_expected}}  ${{archive}}" | sha256sum --check --strict
          tar --extract --gzip --file "${{archive}}"
          echo "${{binary_expected}}  gh_${{version}}_linux_amd64/bin/gh" | sha256sum --check --strict
          sudo install --mode 0755 "gh_${{version}}_linux_amd64/bin/gh" /usr/local/bin/gh
          echo "${{binary_expected}}  /usr/local/bin/gh" | sha256sum --check --strict
          test "$(stat --format='%u:%g:%a:%F' /usr/local/bin/gh)" = "0:0:755:regular file"
          /usr/local/bin/gh version | grep --fixed-strings "gh version ${{version}} "
          printf '%s\\n' '/usr/local/bin' >> "${{GITHUB_PATH}}"
'''
CANONICAL_HARDENED_INSTALL_STEP = CANONICAL_INSTALL_STEP.replace(
    "        shell: bash\n", "", 1
)
DIRECT_INVOCATION = re.compile(r"(?m)^[ \t]*/usr/local/bin/gh[ \t]+attestation[ \t]+verify(?:[ \t\\]|$)")
ATTESTATION_VERIFY_COMMAND = re.compile(
    r"(?m)^(?![ \t]*#)[^\n]*\battestation[ \t]+verify(?:[ \t\\]|$)"
)
JOB_HEADER = re.compile(r"^  (?P<job>[A-Za-z_][A-Za-z0-9_-]*):\n$")
STEP_HEADER = re.compile(r"(?m)^      -(?:[ \t].*)?(?:\n|$)")
STEP_NAME = re.compile(r"^      - name: (?P<name>[^\n]+)\n")
FORBIDDEN_GH_OVERRIDE = re.compile(
    r"(?m)^(?:"
    r"[ \t]*(?:alias[ \t]+gh=|function[ \t]+gh\b|gh[ \t]*\(\)[ \t]*\{|(?:export[ \t]+)?PATH=)"
    r"|[ \t]+(?:PATH|BASH_ENV|ENV)[ \t]*:)"
)
STEP_IF = re.compile(r"(?m)^        if[ \t]*:")
STEP_CONTINUE_ON_ERROR = re.compile(r"(?m)^        continue-on-error[ \t]*:")
STEP_SHELL_BASH = "        shell: bash\n"
STEP_SHELL_DECLARATION = re.compile(r"(?m)^        shell[ \t]*:")
JOB_RUNS_ON = re.compile(r"(?m)^    runs-on[ \t]*:[ \t]*(?P<runner>[^\n]+)\n")
JOB_IF = re.compile(r"(?m)^    if[ \t]*:")
JOB_CONTINUE_ON_ERROR = re.compile(r"(?m)^    continue-on-error[ \t]*:")
JOB_FORBIDDEN_ENVELOPE = re.compile(r"(?m)^    (?P<key>strategy|container|services)[ \t]*:")
VERIFIER_RUN_PREFIX = f'''        run: |
          set -euo pipefail
          echo "{GH_LINUX_AMD64_BINARY_SHA256}  /usr/local/bin/gh" | sha256sum --check --strict
          test "$(stat --format='%u:%g:%a:%F' /usr/local/bin/gh)" = "0:0:755:regular file"
          /usr/local/bin/gh version | grep --fixed-strings "gh version {GH_VERSION} "
'''


class ContractError(ValueError):
    """The workflow attestation verifier contract is unsafe or incomplete."""


def fail(message: str) -> None:
    raise ContractError(message)


def require_once(source: str, fragment: str, context: str) -> None:
    observed = source.count(fragment)
    if observed != 1:
        fail(f"{context} must contain exactly one {fragment!r}; observed {observed}.")


def read_workflow(path: Path) -> str:
    try:
        metadata = path.lstat()
    except OSError as error:
        fail(f"workflow metadata could not be read for {path.name}: {error}")
    if path.is_symlink() or not stat.S_ISREG(metadata.st_mode):
        fail(f"workflow entry must be a regular non-symlink file: {path.name}")

    payload = path.read_bytes()
    if not payload:
        fail(f"workflow file is empty: {path.name}")
    if payload.startswith(b"\xef\xbb\xbf"):
        fail(f"workflow file must not contain a UTF-8 BOM: {path.name}")
    if b"\x00" in payload:
        fail(f"workflow file contains a NUL byte: {path.name}")
    if b"\r" in payload:
        fail(f"workflow file must be LF-only: {path.name}")
    if not payload.endswith(b"\n"):
        fail(f"workflow file must end with LF: {path.name}")
    try:
        return payload.decode("utf-8", errors="strict")
    except UnicodeDecodeError as error:
        fail(f"workflow file is not strict UTF-8: {path.name}: {error}")


def split_jobs(source: str, workflow_name: str) -> dict[str, str]:
    lines = source.splitlines(keepends=True)
    jobs_indices = [index for index, line in enumerate(lines) if line == "jobs:\n"]
    if len(jobs_indices) != 1:
        fail(f"{workflow_name} must contain exactly one canonical top-level jobs mapping.")

    jobs_index = jobs_indices[0]
    headers: list[tuple[int, str]] = []
    for index in range(jobs_index + 1, len(lines)):
        match = JOB_HEADER.fullmatch(lines[index])
        if match is not None:
            headers.append((index, match.group("job")))
    if not headers:
        fail(f"{workflow_name} contains no canonical job mappings.")

    jobs: dict[str, str] = {}
    for position, (start, name) in enumerate(headers):
        end = headers[position + 1][0] if position + 1 < len(headers) else len(lines)
        if name in jobs:
            fail(f"{workflow_name} contains duplicate job id {name!r}.")
        jobs[name] = "".join(lines[start:end])
    return jobs


def split_job_preamble(job: str, context: str) -> tuple[str, int]:
    marker = "    steps:\n"
    require_once(job, marker, context)
    steps_offset = job.index(marker) + len(marker)
    return job[:steps_offset], steps_offset


def split_steps(job: str, context: str) -> list[tuple[int, int, str | None, str]]:
    _, steps_offset = split_job_preamble(job, context)
    matches = list(STEP_HEADER.finditer(job, steps_offset))
    if not matches:
        fail(f"{context} contains no canonical steps.")

    steps: list[tuple[int, int, str | None, str]] = []
    for index, match in enumerate(matches):
        end = matches[index + 1].start() if index + 1 < len(matches) else len(job)
        step = job[match.start():end]
        name_match = STEP_NAME.match(step)
        name = name_match.group("name") if name_match is not None else None
        steps.append((match.start(), end, name, step))
    return steps


def validate_job_envelope(workflow_name: str, job_name: str, job: str, context: str) -> None:
    key = (workflow_name, job_name)
    if key not in EXPECTED_VERIFIER_JOBS or key not in EXPECTED_JOB_IF:
        fail(f"{context} is not present in the reviewed verifier job envelope manifest.")

    preamble, _ = split_job_preamble(job, context)
    runners = [match.group("runner") for match in JOB_RUNS_ON.finditer(preamble)]
    if runners != ["ubuntu-24.04"]:
        fail(f"{context} runs-on must be exactly 'ubuntu-24.04'; observed {runners!r}.")
    if JOB_CONTINUE_ON_ERROR.search(preamble) is not None:
        fail(f"{context} must not use job-level continue-on-error.")
    forbidden = JOB_FORBIDDEN_ENVELOPE.search(preamble)
    if forbidden is not None:
        fail(f"{context} must not declare job-level {forbidden.group('key')}.")

    expected_if = EXPECTED_JOB_IF[key]
    observed_if_count = len(JOB_IF.findall(preamble))
    if expected_if is None:
        if observed_if_count:
            fail(f"{context} must not declare a job-level if condition.")
    elif observed_if_count != 1 or expected_if not in preamble:
        fail(f"{context} job-level if condition drifted from the reviewed contract.")

    if key in HARDENED_VERIFIER_JOBS:
        if preamble.count(HARDENED_BASH_JOB_BOUNDARY) != 1:
            fail(f"{context} must contain exactly one reviewed job-level Bash startup hardening block.")
        lines = job.splitlines()
        if lines.count("    defaults:") != 1 or lines.count("    env:") != 1:
            fail(f"{context} job-level defaults or startup environment declaration drifted.")
        shell_declarations = [line for line in lines if line.lstrip().startswith("shell:")]
        expected_shell = f"        shell: {HARDENED_BASH_SHELL}"
        if shell_declarations != [expected_shell]:
            fail(f"{context} must keep exactly one hardened job shell and no step-level shell override.")
        bash_env_declarations = [
            line for line in lines if re.match(r"^      BASH_ENV[ \t]*:", line)
        ]
        env_declarations = [
            line for line in lines if re.match(r"^      ENV[ \t]*:", line)
        ]
        if bash_env_declarations != ['      BASH_ENV: ""']:
            fail(f"{context} BASH_ENV must be explicitly empty exactly once at job scope.")
        if env_declarations != ['      ENV: ""']:
            fail(f"{context} ENV must be explicitly empty exactly once at job scope.")


def validate_installer_step(context: str, step: str, hardened_startup: bool) -> None:
    step_context = f"{context} installer step"
    if STEP_IF.search(step) is not None:
        fail(f"{step_context} must not have a step-level if condition.")
    if STEP_CONTINUE_ON_ERROR.search(step) is not None:
        fail(f"{step_context} must not use continue-on-error.")
    if hardened_startup:
        if STEP_SHELL_DECLARATION.search(step) is not None:
            fail(f"{step_context} must inherit the reviewed job shell without a step override.")
    else:
        require_once(step, STEP_SHELL_BASH, step_context)
    required = (
        f'version="{GH_VERSION}"',
        'archive="gh_${version}_linux_amd64.tar.gz"',
        f'archive_expected="{GH_LINUX_AMD64_SHA256}"',
        f'binary_expected="{GH_LINUX_AMD64_BINARY_SHA256}"',
        'https://github.com/cli/cli/releases/download/v${version}/${archive}',
        "--proto '=https'",
        "--proto-redir '=https'",
        "--tlsv1.2",
        'echo "${archive_expected}  ${archive}" | sha256sum --check --strict',
        'tar --extract --gzip --file "${archive}"',
        'echo "${binary_expected}  gh_${version}_linux_amd64/bin/gh" | sha256sum --check --strict',
        'sudo install --mode 0755 "gh_${version}_linux_amd64/bin/gh" /usr/local/bin/gh',
        'echo "${binary_expected}  /usr/local/bin/gh" | sha256sum --check --strict',
        'test "$(stat --format=\'%u:%g:%a:%F\' /usr/local/bin/gh)" = "0:0:755:regular file"',
        '/usr/local/bin/gh version | grep --fixed-strings "gh version ${version} "',
        "printf '%s\\n' '/usr/local/bin' >> \"${GITHUB_PATH}\"",
    )
    for fragment in required:
        require_once(step, fragment, step_context)
    expected_install_step = (
        CANONICAL_HARDENED_INSTALL_STEP if hardened_startup else CANONICAL_INSTALL_STEP
    )
    if step != expected_install_step + "\n":
        fail(f"{step_context} must match the reviewed canonical installer exactly.")


def validate_verifier_step(
    context: str, step_name: str, step: str, hardened_startup: bool
) -> None:
    step_context = f"{context} verifier step {step_name!r}"
    if STEP_IF.search(step) is not None:
        fail(f"{step_context} must not have a step-level if condition.")
    if STEP_CONTINUE_ON_ERROR.search(step) is not None:
        fail(f"{step_context} must not use continue-on-error.")
    if hardened_startup:
        if STEP_SHELL_DECLARATION.search(step) is not None:
            fail(f"{step_context} must inherit the reviewed job shell without a step override.")
    else:
        require_once(step, STEP_SHELL_BASH, step_context)
    require_once(step, VERIFIER_RUN_PREFIX, step_context)
    if re.search(r"(?m)^        uses[ \t]*:", step) is not None:
        fail(f"{step_context} must be an inline bash run step, not an action step.")


def validate_verifier_job(workflow_name: str, job_name: str, job: str) -> int:
    commands = list(ATTESTATION_VERIFY_COMMAND.finditer(job))
    if not commands:
        if INSTALL_STEP in job:
            fail(f"{workflow_name} job {job_name!r} installs GitHub CLI without an attestation verifier.")
        return 0

    invocations = list(DIRECT_INVOCATION.finditer(job))
    if len(invocations) != len(commands):
        fail(
            f"{workflow_name} job {job_name!r} contains an unsupported or indirect "
            "GitHub attestation verifier invocation, including a wrapper."
        )
    context = f"{workflow_name} job {job_name!r}"
    hardened_startup = (workflow_name, job_name) in HARDENED_VERIFIER_JOBS
    validate_job_envelope(workflow_name, job_name, job, context)
    override_source = job
    if hardened_startup:
        override_source = override_source.replace('      BASH_ENV: ""\n', "", 1)
        override_source = override_source.replace('      ENV: ""\n', "", 1)
    if FORBIDDEN_GH_OVERRIDE.search(override_source) is not None:
        fail(f"{workflow_name} job {job_name!r} can override the pinned GitHub CLI resolution.")
    require_once(job, INSTALL_STEP, context)
    steps = split_steps(job, context)
    installers = [step for step in steps if step[2] == INSTALL_STEP_NAME]
    if len(installers) != 1:
        fail(f"{context} must contain exactly one canonical GitHub CLI installer step.")
    install_start, _, _, install_step = installers[0]
    install_index = next(index for index, step in enumerate(steps) if step[0] == install_start)
    validate_installer_step(context, install_step, hardened_startup)
    if job.count("GITHUB_PATH") != 1:
        fail(f"{context} may publish only the canonical /usr/local/bin GITHUB_PATH entry.")

    verifier_steps: dict[int, tuple[str, str]] = {}
    for invocation in invocations:
        containing = [
            (start, name, step)
            for start, end, name, step in steps
            if start <= invocation.start() < end
        ]
        if len(containing) != 1:
            fail(f"{context} attestation verifier must be inside one canonical named step.")
        start, name, step = containing[0]
        verifier_steps[start] = (name, step)

    if len(verifier_steps) != 1:
        fail(f"{context} must keep all attestation verifier invocations in one reviewed step.")
    for step_name, step in verifier_steps.values():
        if step_name is None:
            fail(f"{context} attestation verifier must be inside one canonical named step.")
        validate_verifier_step(context, step_name, step, hardened_startup)

    verifier_start = next(iter(verifier_steps))
    verifier_index = next(index for index, step in enumerate(steps) if step[0] == verifier_start)
    if verifier_index != install_index + 1:
        fail(f"{context} canonical installer must be immediately before the verifier step.")
    if any(invocation.start() <= install_start for invocation in invocations):
        fail(f"{context} must install and verify the pinned GitHub CLI before using it.")

    expected_step = EXPECTED_VERIFIER_STEPS.get((workflow_name, job_name))
    if expected_step is not None:
        step_name, step = next(iter(verifier_steps.values()))
        expected_name, expected_sha256 = expected_step
        if step_name != expected_name:
            fail(
                f"{context} verifier step name drifted from {expected_name!r} to {step_name!r}."
            )
        observed_sha256 = hashlib.sha256(step.encode("utf-8")).hexdigest()
        if observed_sha256 != expected_sha256:
            fail(
                f"{context} verifier step SHA-256 drifted from the reviewed contract: "
                f"expected {expected_sha256}; observed {observed_sha256}."
            )

    expected_job_sha256 = EXPECTED_VERIFIER_JOBS[(workflow_name, job_name)]
    observed_job_sha256 = hashlib.sha256(job.encode("utf-8")).hexdigest()
    if observed_job_sha256 != expected_job_sha256:
        fail(
            f"{context} full job SHA-256 drifted from the reviewed execution envelope: "
            f"expected {expected_job_sha256}; observed {observed_job_sha256}."
        )
    return len(invocations)


def validate(root: Path) -> tuple[int, int]:
    expected_jobs = {
        (workflow_name, job_name)
        for workflow_name, jobs in EXPECTED_VERIFIERS.items()
        for job_name in jobs
    }
    if not HARDENED_VERIFIER_JOBS <= expected_jobs:
        fail("hardened verifier job inventory drifted outside the reviewed verifier inventory.")
    if set(EXPECTED_VERIFIER_STEPS) != expected_jobs:
        fail("reviewed verifier step SHA-256 manifest drifted from the verifier inventory.")
    if set(EXPECTED_VERIFIER_JOBS) != expected_jobs:
        fail("reviewed verifier job SHA-256 manifest drifted from the verifier inventory.")
    if set(EXPECTED_JOB_IF) != expected_jobs:
        fail("reviewed verifier job-if manifest drifted from the verifier inventory.")

    workflow_directory = root / ".github" / "workflows"
    try:
        directory_metadata = workflow_directory.lstat()
    except OSError as error:
        fail(f"workflow directory metadata could not be read: {error}")
    if workflow_directory.is_symlink() or not stat.S_ISDIR(directory_metadata.st_mode):
        fail("workflow directory must be a real non-symlink directory.")

    entries = sorted(workflow_directory.iterdir(), key=lambda item: item.name.encode("utf-8"))
    if not entries:
        fail("workflow directory contains no files.")

    observed: dict[str, dict[str, int]] = {}
    for path in entries:
        if path.suffix not in {".yml", ".yaml"}:
            fail(f"workflow directory contains an unexpected non-YAML entry: {path.name}")
        source = read_workflow(path)
        jobs = split_jobs(source, path.name)
        workflow_observed: dict[str, int] = {}
        for job_name, job in jobs.items():
            count = validate_verifier_job(path.name, job_name, job)
            if count:
                workflow_observed[job_name] = count

        global_commands = len(ATTESTATION_VERIFY_COMMAND.findall(source))
        if sum(workflow_observed.values()) != global_commands:
            fail(f"{path.name} contains a GitHub attestation verifier outside a canonical job.")
        if workflow_observed:
            observed[path.name] = workflow_observed

    if observed != EXPECTED_VERIFIERS:
        fail(
            "repository GitHub attestation verifier inventory drifted from the reviewed contract: "
            f"expected {EXPECTED_VERIFIERS!r}; observed {observed!r}."
        )

    verifier_count = sum(sum(jobs.values()) for jobs in observed.values())
    return len(observed), verifier_count


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("root", nargs="?", type=Path, default=Path("."))
    args = parser.parse_args()
    try:
        workflow_count, verifier_count = validate(args.root.resolve())
        print(
            "GitHub attestation CLI contract passed: "
            f"{verifier_count} verifier invocation(s) across {workflow_count} workflow file(s)."
        )
        return 0
    except (OSError, ContractError) as error:
        print(f"GitHub attestation CLI contract failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
