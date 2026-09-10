#!/usr/bin/env python3
"""Static fail-closed contract for the release pushed-digest production gate."""

from __future__ import annotations

import argparse
import importlib.util
import re
import sys
from pathlib import Path

JOBS_ROOT = re.compile(r"(?m)^jobs:\s*$")
JOB_HEADER = re.compile(r"(?m)^  ([A-Za-z0-9_-]+):\s*$")
STEP_HEADER = re.compile(r"(?m)^      - name: ([^\r\n]+?)\s*$")
STEP_ITEM = re.compile(r"(?m)^      -(?:\s|$)")
PINNED_ACTION = re.compile(r"(?m)^\s*uses:\s*[^\s@]+@([0-9a-f]{40})\s*$")
JOB_NAME = re.compile(r"^[A-Za-z0-9_-]+$")
BUILDKIT_IMAGE = (
    "moby/buildkit:v0.32.2@"
    "sha256:28a898719c18a33f4e8000685287fa36fd0dd9560c6440227d3a732d79bb41d8"
)
REMOTE_BUILDKIT_HELPER = "tools/ci/remote_buildkit_boundary.py"
RELEASE_ARTIFACT_CUSTODY_HELPER = "tools/ci/release_artifact_custody.py"
BUILDX_VERSION = "v0.36.1"
BUILDX_LINUX_AMD64_SHA256 = "48af8a397ebd60178778bf63611dbcebe5f5e7a9be90eb9147b24b9587455778"
BUILDX_COMMIT = "1d8dde89b8aba914e05e45366770736fea1fd690"
SUBMISSION_ADMISSION_VALIDATOR = "validate_submission_admission_control.py"
DEPENDENCY_REVIEW_VALIDATOR = "validate_github_dependency_review_contract.py"
CODEQL_VALIDATOR = "validate_github_codeql_contract.py"
DEPENDABOT_VALIDATOR = "validate_github_dependabot_contract.py"
MERGE_QUEUE_VALIDATOR = "validate_github_merge_queue_contract.py"
PRODUCTION_VALIDATION_SHELL_VALIDATOR = "validate_production_validation_job_shell_contract.py"
RELEASE_WORKFLOW_SHELL_VALIDATOR = "validate_release_workflow_shell_contract.py"
GH_VERSION = "2.97.0"
GH_LINUX_AMD64_SHA256 = "a2c9b8497e1f85b1ad0dfcb78b5a622e098801b8e461e459e88e1ee12f018112"
GH_LINUX_AMD64_BINARY_SHA256 = "141507c337e8b202ad398550c3b73d72f5af92e86f71665214538a81efd4c409"
GH_INSTALL_STEP = "Install checksum-pinned GitHub CLI for attestation verification"
GH_VERIFY_STEP = "Verify current and registry-published GitHub attestations"


def validate_submission_admission_control_contract(root: Path) -> None:
    validator_path = Path(__file__).resolve().with_name(SUBMISSION_ADMISSION_VALIDATOR)
    spec = importlib.util.spec_from_file_location(
        "coding_agent_validate_submission_admission_control",
        validator_path,
    )
    if spec is None or spec.loader is None:
        fail(f"Unable to load submission admission validator: {validator_path}")
    validator = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(validator)
    validator.validate(root)


def validate_dependency_review_contract(root: Path) -> None:
    validator_path = Path(__file__).resolve().with_name(DEPENDENCY_REVIEW_VALIDATOR)
    spec = importlib.util.spec_from_file_location(
        "coding_agent_validate_github_dependency_review_contract",
        validator_path,
    )
    if spec is None or spec.loader is None:
        fail(f"Unable to load GitHub dependency review validator: {validator_path}")
    validator = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = validator
    try:
        spec.loader.exec_module(validator)
        try:
            validator.validate(root)
        except validator.DependencyReviewContractError as error:
            fail(f"GitHub dependency review contract rejected production-ci: {error}")
    finally:
        sys.modules.pop(spec.name, None)


def validate_codeql_contract(root: Path) -> None:
    validator_path = Path(__file__).resolve().with_name(CODEQL_VALIDATOR)
    spec = importlib.util.spec_from_file_location(
        "coding_agent_validate_github_codeql_contract",
        validator_path,
    )
    if spec is None or spec.loader is None:
        fail(f"Unable to load GitHub CodeQL validator: {validator_path}")
    validator = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = validator
    try:
        spec.loader.exec_module(validator)
        try:
            validator.validate(root)
        except validator.CodeQLContractError as error:
            fail(f"GitHub CodeQL contract rejected production-ci: {error}")
    finally:
        sys.modules.pop(spec.name, None)


def validate_dependabot_contract(root: Path) -> None:
    validator_path = Path(__file__).resolve().with_name(DEPENDABOT_VALIDATOR)
    spec = importlib.util.spec_from_file_location(
        "coding_agent_validate_github_dependabot_contract",
        validator_path,
    )
    if spec is None or spec.loader is None:
        fail(f"Unable to load GitHub Dependabot validator: {validator_path}")
    validator = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = validator
    try:
        spec.loader.exec_module(validator)
        try:
            validator.validate(root)
        except validator.DependabotContractError as error:
            fail(f"GitHub Dependabot contract rejected repository configuration: {error}")
    finally:
        sys.modules.pop(spec.name, None)


def validate_production_validation_shell_contract(root: Path) -> None:
    validator_path = Path(__file__).resolve().with_name(PRODUCTION_VALIDATION_SHELL_VALIDATOR)
    spec = importlib.util.spec_from_file_location(
        "coding_agent_validate_production_validation_job_shell_contract",
        validator_path,
    )
    if spec is None or spec.loader is None:
        fail(f"Unable to load production validation job shell validator: {validator_path}")
    validator = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = validator
    try:
        spec.loader.exec_module(validator)
        try:
            validator.validate(root)
        except validator.ProductionValidationShellContractError as error:
            fail(f"Production validation job shell contract rejected production-ci: {error}")
    finally:
        sys.modules.pop(spec.name, None)


def validate_release_workflow_shell_contract(root: Path) -> None:
    validator_path = Path(__file__).resolve().with_name(RELEASE_WORKFLOW_SHELL_VALIDATOR)
    spec = importlib.util.spec_from_file_location(
        "coding_agent_validate_release_workflow_shell_contract",
        validator_path,
    )
    if spec is None or spec.loader is None:
        fail(f"Unable to load release workflow shell validator: {validator_path}")
    validator = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = validator
    try:
        spec.loader.exec_module(validator)
        try:
            validator.validate(root)
        except validator.ReleaseWorkflowShellContractError as error:
            fail(f"Release workflow shell contract rejected release-image: {error}")
    finally:
        sys.modules.pop(spec.name, None)


def validate_merge_queue_contract(root: Path) -> None:
    validator_path = Path(__file__).resolve().with_name(MERGE_QUEUE_VALIDATOR)
    spec = importlib.util.spec_from_file_location(
        "coding_agent_validate_github_merge_queue_contract",
        validator_path,
    )
    if spec is None or spec.loader is None:
        fail(f"Unable to load GitHub merge queue validator: {validator_path}")
    validator = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = validator
    try:
        spec.loader.exec_module(validator)
        try:
            validator.validate(root)
        except validator.MergeQueueContractError as error:
            fail(f"GitHub merge queue contract rejected production-ci: {error}")
    finally:
        sys.modules.pop(spec.name, None)


def fail(message: str) -> None:
    raise ValueError(message)


def read_jobs(workflow: str) -> dict[str, str]:
    roots = list(JOBS_ROOT.finditer(workflow))
    if len(roots) != 1:
        fail(f"Release workflow must contain exactly one jobs root; observed {len(roots)}.")

    jobs_source = workflow[roots[0].end() :]
    unexpected_root = re.search(r"(?m)^[^\s#].*$", jobs_source)
    if unexpected_root:
        fail(f"Release workflow contains a top-level key after jobs: {unexpected_root.group(0)!r}.")

    matches = list(JOB_HEADER.finditer(jobs_source))
    jobs: dict[str, str] = {}
    for index, match in enumerate(matches):
        end = matches[index + 1].start() if index + 1 < len(matches) else len(jobs_source)
        name = match.group(1)
        if name in jobs:
            fail(f"Release workflow contains duplicate job {name!r}.")
        jobs[name] = jobs_source[match.start() : end]
    return jobs


def read_job_value(job: str, key: str, context: str) -> tuple[str, list[str]]:
    pattern = re.compile(rf"(?m)^    {re.escape(key)}:[ \t]*(.*?)[ \t]*$")
    matches = list(pattern.finditer(job))
    if len(matches) != 1:
        fail(f"{context} must contain exactly one job-level {key!r} key; observed {len(matches)}.")

    match = matches[0]
    scalar = match.group(1)
    block: list[str] = []
    for line in job[match.end() :].splitlines():
        if line.strip() == "" or line.lstrip().startswith("#"):
            continue
        indent = len(line) - len(line.lstrip(" "))
        if indent <= 4:
            break
        block.append(line)
    return scalar, block


def read_needs(job: str, context: str) -> tuple[str, ...]:
    scalar, block = read_job_value(job, "needs", context)
    if scalar:
        if not JOB_NAME.fullmatch(scalar):
            fail(f"{context} has an invalid scalar needs value: {scalar!r}.")
        return (scalar,)

    needs: list[str] = []
    for line in block:
        match = re.fullmatch(r"      - ([A-Za-z0-9_-]+)\s*", line)
        if not match:
            fail(f"{context} has an invalid needs entry: {line.strip()!r}.")
        needs.append(match.group(1))
    if not needs or len(needs) != len(set(needs)):
        fail(f"{context} must have non-empty, unique needs entries.")
    return tuple(needs)


def require_needs(job: str, expected: set[str], context: str) -> None:
    observed = read_needs(job, context)
    if set(observed) != expected or len(observed) != len(expected):
        fail(f"{context} must need exactly {sorted(expected)}; observed {list(observed)}.")


def read_permissions(job: str, context: str) -> dict[str, str]:
    scalar, block = read_job_value(job, "permissions", context)
    if scalar:
        fail(f"{context} permissions must be an explicit mapping, observed {scalar!r}.")

    permissions: dict[str, str] = {}
    for line in block:
        match = re.fullmatch(r"      ([a-z-]+):\s*(read|write|none)(?:\s+#\s+\S.*)?\s*", line)
        if not match:
            fail(f"{context} has an invalid permission entry: {line.strip()!r}.")
        name, value = match.groups()
        if name in permissions:
            fail(f"{context} contains duplicate permission {name!r}.")
        permissions[name] = value
    if not permissions:
        fail(f"{context} permissions mapping must not be empty.")
    return permissions


def require_permissions(job: str, expected: dict[str, str], context: str) -> None:
    observed = read_permissions(job, context)
    if observed != expected:
        fail(f"{context} permissions must be exactly {expected}; observed {observed}.")


def require(source: str, fragment: str, context: str) -> None:
    if fragment not in source:
        fail(f"{context} is missing required fragment: {fragment}")


def reject(source: str, fragment: str, context: str) -> None:
    if fragment in source:
        fail(f"{context} contains forbidden pre-gate fragment: {fragment}")


def require_count(source: str, fragment: str, expected: int, context: str) -> None:
    observed = source.count(fragment)
    if observed != expected:
        fail(
            f"{context} must contain {expected} occurrence(s) of {fragment!r}; observed {observed}."
        )


def require_before(source: str, first: str, second: str, context: str) -> None:
    first_index = source.find(first)
    second_index = source.find(second)
    if first_index < 0 or second_index < 0 or first_index >= second_index:
        fail(f"{context} must place {first!r} before {second!r}.")


def read_step(job: str, name: str, context: str) -> str:
    matches = [match for match in STEP_HEADER.finditer(job) if match.group(1) == name]
    if len(matches) != 1:
        fail(f"{context} must contain exactly one step named {name!r}; observed {len(matches)}.")
    match = matches[0]
    next_match = STEP_ITEM.search(job, match.end())
    end = next_match.start() if next_match else len(job)
    return job[match.start() : end]


def read_run_script(step: str, context: str) -> str:
    matches = list(re.finditer(r"(?m)^        run:[^\n]*$", step))
    if len(matches) != 1:
        fail(f"{context} must contain exactly one step-level run block; observed {len(matches)}.")
    return step[matches[0].end() :]


def require_adjacent_steps(job: str, first: str, second: str, context: str) -> None:
    first_matches = [match for match in STEP_HEADER.finditer(job) if match.group(1) == first]
    second_matches = [match for match in STEP_HEADER.finditer(job) if match.group(1) == second]
    if len(first_matches) != 1 or len(second_matches) != 1:
        fail(f"{context} must contain one reviewed step named {first!r} and one named {second!r}.")
    next_step = STEP_ITEM.search(job, first_matches[0].end())
    if next_step is None or next_step.start() != second_matches[0].start():
        fail(f"{context} must place {first!r} immediately before {second!r}.")


def read_with_block(step: str, context: str) -> str:
    marker = "        with:\n"
    if step.count(marker) != 1:
        fail(f"{context} must contain exactly one action with block.")
    return step[step.index(marker) + len(marker) :]


def validate_remote_setup(step: str, builder_name: str, endpoint: str, context: str) -> str:
    require(step, "uses: docker/setup-buildx-action@8d2750c68a42422c14e847fe6c8ac0403b4cbd6f", context)
    block = read_with_block(step, context)
    for forbidden in (
        "driver: docker-container",
        "driver-opts:",
        "buildkitd-flags:",
        "buildkitd-config:",
        "buildkitd-config-inline:",
        "config:",
        "config-inline:",
        "append:",
        "allow:",
        "allow-insecure-entitlement",
        "network.host",
        "security.insecure",
    ):
        reject(block, forbidden, context)
    expected = (
        f"          version: {BUILDX_VERSION}\n"
        f"          name: {builder_name}\n"
        "          driver: remote\n"
        f"          endpoint: {endpoint}\n"
        "          use: false\n"
        "          install: false\n"
        "          cache-binary: false\n"
        "          cleanup: true\n\n"
    )
    if block != expected:
        fail(f"{context} must use the exact reviewed remote Buildx input block.")
    return block.replace(
        f"          name: {builder_name}\n",
        "          name: <run-scoped-builder>\n",
        1,
    ).replace(
        f"          endpoint: {endpoint}\n",
        "          endpoint: docker-container://<explicit-daemon>\n",
        1,
    )


def validate_remote_buildkit_helper(root: Path) -> None:
    helper = (root / REMOTE_BUILDKIT_HELPER).read_text(encoding="utf-8")
    context = "remote BuildKit boundary helper"
    for fragment in (
        f'BUILDKIT_IMAGE = (\n    "moby/buildkit:v0.32.2@"',
        'BUILDKIT_COMMAND = ("--log-format=text",)',
        '"allow-insecure-entitlement"',
        '"network.host"',
        '"security.insecure"',
        'from .bounded_verifier_process import BoundedProcessError, run_bounded',
        'from bounded_verifier_process import BoundedProcessError, run_bounded',
        'MAX_COMMAND_OUTPUT_BYTES = 4 * 1024 * 1024',
        'COMMAND_TIMEOUT_SECONDS = 300',
        'result = run_bounded(',
        'timeout=COMMAND_TIMEOUT_SECONDS, maximum=MAX_COMMAND_OUTPUT_BYTES',
        'except (BoundedProcessError, UnicodeDecodeError)',
        'if check and result.returncode != 0:',
        '"docker", "container", "ls", "--all", "--no-trunc", "--format", "{{json .Names}}"',
        '"docker", "buildx", "ls", "--no-trunc", "--format", "json"',
        'result = run(BUILDER_INVENTORY if builder else CONTAINER_INVENTORY, check=False)',
        'if result.returncode != 0:',
        'return name in inventory_names(result.stdout, builder=builder)',
        'object_pairs_hook=inventory_object',
        'parse_constant=reject_inventory_constant',
        '"run",\n            "--detach",\n            "--pull=always"',
        '"--privileged"',
        '"--network",\n            "bridge"',
        '"--restart=no"',
        '"Config.Cmd": list(BUILDKIT_COMMAND)',
        '"HostConfig.Privileged": True',
        '"HostConfig.NetworkMode": "bridge"',
        '"HostConfig.RestartPolicy.Name": "no"',
        '"State.Running": True',
        're.search(r"(?m)^Driver:\\s+remote\\s*$", inspect_text)',
        'subparsers.add_parser("start")',
        'for command in ("verify", "capture")',
        'subparsers.add_parser("cleanup")',
        'run(("docker", "buildx", "rm", builder))',
        'run(("docker", "container", "rm", "--force", container))',
        'sys.platform != "linux"',
        'workspace.anchor != "/"',
        'os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC',
        'os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC',
        'dir_fd=current_fd',
        'follow_symlinks=False',
        'value.st_nlink != 1',
        'os.fsync(file_fd)',
        'os.fsync(directory_fd)',
        'Refusing to replace pre-existing BuildKit evidence',
    ):
        require(helper, fragment, context)
    cleanup = helper.partition("def cleanup(")[2].partition("\ndef parse_args(")[0]
    for fragment in (
        'failures: list[str] = []',
        'failures.append("builder cleanup")',
        'failures.append("container cleanup")',
        'failures.append("builder absence verification")',
        'failures.append("container absence verification")',
        'failures.append(f"Remote Buildx builder survived explicit cleanup: {builder}")',
        'failures.append(f"Explicit BuildKit container survived cleanup: {container}")',
        'if failures:',
        'raise BoundaryError("Remote BuildKit cleanup failed: " + "; ".join(failures)) from None',
    ):
        require(cleanup, fragment, context)
    require_count(cleanup, 'except (BoundaryError, OSError, subprocess.SubprocessError):\n        failures.append(', 4, context)
    require_count(cleanup, 'if resource_exists(("docker", "buildx", "inspect", builder)):', 2, context)
    require_count(cleanup, 'if resource_exists(("docker", "container", "inspect", container)):', 2, context)
    require_count(cleanup, 'raise BoundaryError(', 1, context)
    require_before(cleanup, 'failures.append("container absence verification")', 'if failures:', context)
    reject(cleanup, 'return', context)
    reject(helper, "--allow-insecure-entitlement=", context)

    reject(helper, "subprocess.run(", context)
    reject(helper, "result.returncode == 1", context)
    collector = (root / "tools/ci/bounded_verifier_process.py").read_text(encoding="utf-8")
    for fragment in (
        "stdin=subprocess.DEVNULL", "shell=False", "close_fds=True",
        "if len(data) > self.maximum - len(self.buffers[fd]):",
        "raise BoundedProcessError(capture.reason)",
        "deadline = loop.time() + timeout",
        "if loop.time() >= deadline:",
        "transport.close()",
        "cleanup_deadline = loop.time() + CLEANUP_TIMEOUT_SECONDS",
        "max(0, cleanup_deadline - loop.time())",
        "if loop.time() >= cleanup_deadline:\n                    raise BoundedProcessError(FailureReason.CLEANUP) from None",
    ):
        require(collector, fragment, "remote BuildKit bounded subprocess collector")


def validate_release_artifact_custody_helper(root: Path) -> None:
    helper = (root / RELEASE_ARTIFACT_CUSTODY_HELPER).read_text(encoding="utf-8")
    context = "release artifact custody helper"
    for fragment in (
        'SCHEMA = "coding-agent-release-artifact-custody/v1"',
        'MANIFEST_NAME = "artifact-custody-manifest.json"',
        'MAX_TOTAL_BYTES = 512 * 1024 * 1024',
        '"pushed-image-v1": tuple(sorted((',
        'sys.platform != "linux"',
        'workspace.anchor != "/"',
        'os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC',
        'os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC',
        'os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC',
        'os.listdir(directory_fd)',
        'follow_symlinks=False',
        'value.st_nlink != 1',
        'identity = (before.st_dev, before.st_ino)',
        'before.st_size != total',
        'remaining_total_bytes: int = MAX_TOTAL_BYTES',
        'if before.st_size > remaining_total_bytes:',
        'read_limit = min(MAX_FILE_BYTES, remaining_total_bytes)',
        'min(1024 * 1024, read_limit + 1 - total)',
        'if total > remaining_total_bytes:',
        'remaining_total_bytes=MAX_TOTAL_BYTES - total',
        'os.fchmod(file_fd, 0o400)',
        'os.fchmod(directory_fd, 0o500)',
        'os.fsync(file_fd)',
        'os.fsync(directory_fd)',
        'Refusing to replace a pre-existing release artifact custody manifest',
        'Release artifact membership differs from the reviewed contract',
        'Release artifact membership drifted before directory lock',
        'subparsers.add_parser(command)',
        'for command in ("finalize", "verify")',
        'Downloaded release artifact membership differs from its finalized contract',
        'Downloaded release artifact bytes differ from the canonical custody manifest',
        'Release artifact custody manifest contains duplicate key',
        'canonical_manifest(args, files) != payload',
        'if sum(item["size"] for item in files) > MAX_TOTAL_BYTES:',
        'Release artifact custody manifest exceeds the reviewed aggregate size bound',
        'if total > MAX_TOTAL_BYTES:',
        'Release artifact exceeds the reviewed aggregate size bound',
        'read_stable_bytes(directory_fd, MANIFEST_NAME, MAX_MANIFEST_BYTES)',
        'def validate_reopened_directory_identity(',
        'Release evidence path identity drifted before custody completion',
        'manifest_payload = canonical_manifest(args, files)',
        'terminal_payload = read_stable_bytes(directory_fd, MANIFEST_NAME, MAX_MANIFEST_BYTES)',
        'terminal_manifest_files = validate_manifest(terminal_payload, args, expected)',
        'terminal_files = hash_contract_files(directory_fd, expected)',
        'terminal_observed_files = hash_contract_files(directory_fd, expected)',
        'terminal_payload != manifest_payload',
        'terminal_payload != payload',
        'terminal_manifest_files != files or terminal_files != files',
        'terminal_manifest_files != manifest_files or terminal_observed_files != manifest_files',
        'validate_reopened_directory_identity(args.workspace, args.evidence_dir, directory_fd)',
        'Release artifact membership drifted during terminal reconciliation',
        'Downloaded release artifact membership drifted during terminal reconciliation',
    ):
        require(helper, fragment, context)
    require_count(helper, 'hash_contract_files(directory_fd, expected)', 4, context)
    require_count(
        helper,
        'read_stable_bytes(directory_fd, MANIFEST_NAME, MAX_MANIFEST_BYTES)',
        3,
        context,
    )
    require_count(
        helper,
        'validate_reopened_directory_identity(args.workspace, args.evidence_dir, directory_fd)',
        2,
        context,
    )

    finalize_start = helper.index('def finalize(args: argparse.Namespace) -> None:')
    verify_start = helper.index('def verify(args: argparse.Namespace) -> None:')
    parse_start = helper.index('def parse_args(')
    finalize_source = helper[finalize_start:verify_start]
    verify_source = helper[verify_start:parse_start]
    for source, label, first, second in (
        (finalize_source, 'finalize', 'write_manifest(directory_fd, manifest_payload)', 'os.fchmod(directory_fd, 0o500)'),
        (finalize_source, 'finalize', 'os.fsync(directory_fd)', 'terminal_payload = read_stable_bytes'),
        (finalize_source, 'finalize', 'terminal_payload = read_stable_bytes', 'terminal_files = hash_contract_files'),
        (finalize_source, 'finalize', 'terminal_files = hash_contract_files', 'validate_reopened_directory_identity'),
        (verify_source, 'verify', 'os.fsync(directory_fd)', 'terminal_payload = read_stable_bytes'),
        (verify_source, 'verify', 'terminal_payload = read_stable_bytes', 'terminal_observed_files = hash_contract_files'),
        (verify_source, 'verify', 'terminal_observed_files = hash_contract_files', 'validate_reopened_directory_identity'),
    ):
        require_before(source, first, second, f'{context} {label}')

def normalized_build_inputs(
    step: str,
    builder: str,
    *,
    context: str,
) -> str:
    require(step, "uses: docker/build-push-action@10e90e3645eae34f1e60eeb005ba3a3d33f178e8", context)
    block = read_with_block(step, context)
    builder_line = f"          builder: {builder}\n"
    if block.count(builder_line) != 1:
        fail(f"{context} must use exactly the expected builder output {builder!r}.")
    no_cache_line = "          no-cache: true\n"
    observed_no_cache = block.count(no_cache_line)
    if observed_no_cache != 1:
        fail(f"{context} must perform exactly one no-cache build.")
    block = block.replace(builder_line, "          builder: <isolated-builder>\n", 1)
    block = block.replace(no_cache_line, "", 1)
    return block


def validate(workflow: str) -> None:
    forbidden_entitlement = re.search(
        r"(?mi)^\s+allow[ \t]*:|allow-insecure-entitlement|security\.insecure|network\.host|(?:^|\s)--allow(?:[=\s]|$)",
        workflow,
    )
    if forbidden_entitlement:
        fail(
            "Release workflow grants or requests a forbidden BuildKit entitlement: "
            f"{forbidden_entitlement.group(0).strip()!r}."
        )
    jobs = read_jobs(workflow)
    required_jobs = {
        "quality-gate",
        "publish",
        "pushed-sandbox-production-gate",
        "sign",
        "promote",
    }
    observed_jobs = set(jobs)
    if observed_jobs != required_jobs:
        missing = sorted(required_jobs - observed_jobs)
        unexpected = sorted(observed_jobs - required_jobs)
        fail(
            "Release workflow jobs must match the fail-closed production topology exactly; "
            f"missing={missing}, unexpected={unexpected}."
        )

    quality = jobs["quality-gate"]
    publish = jobs["publish"]
    gate = jobs["pushed-sandbox-production-gate"]
    sign = jobs["sign"]
    promote = jobs["promote"]

    require_permissions(quality, {"contents": "read"}, "quality gate")
    node_setup = read_step(
        quality,
        "Install Node.js for browser control-plane contract tests",
        "quality gate",
    )
    require(
        node_setup,
        "uses: actions/setup-node@a0853c24544627f65ddf259abe73b1d18a591444",
        "quality gate Node.js setup",
    )
    expected_node_inputs = (
        '          node-version: "24.12.0"\n'
        "          check-latest: false\n"
        "          package-manager-cache: false\n\n"
    )
    if read_with_block(node_setup, "quality gate Node.js setup") != expected_node_inputs:
        fail(
            "Release quality gate Node.js setup must disable the setup-node implicit "
            "package-manager cache with the exact reviewed input block."
        )
    reject(workflow, "actions/cache@", "release workflow cross-run cache boundary")
    hygiene_command = "run: python3 tools/ci/validate_repository_text_hygiene.py ."
    hygiene_step = read_step(quality, "Validate repository text hygiene", "quality gate")
    require(hygiene_step, hygiene_command, "repository text hygiene step")
    require_count(quality, hygiene_command, 1, "quality gate")
    require_before(quality, "- name: Check out source", hygiene_command, "quality gate")
    require_before(quality, hygiene_command, "- name: Install .NET SDK", "quality gate")
    require_before(quality, hygiene_command, "- name: Restore release source", "quality gate")
    require_before(quality, hygiene_command, "- name: Verify formatting", "quality gate")

    require_needs(publish, {"quality-gate"}, "publish job")
    require_permissions(publish, {"contents": "read", "packages": "write"}, "publish job")
    require(publish, "timeout-minutes: 90", "publish job")
    require(publish, 'BUILDX_NO_DEFAULT_ATTESTATIONS: "1"', "publish job")
    require(publish, 'UBUNTU_SNAPSHOT: "20260819T000000Z"', "publish job")
    require(
        publish,
        'UBUNTU_BASE_SOURCES_SHA256: "9a4af756e974a7a6b0a447705d1d12366cfa4d860d8722b652d69d8e1b44e34f"',
        "publish job",
    )
    require(publish, 'CA_CERTIFICATES_VERSION: "20260601~24.04.1"', "publish job")
    require(publish, 'GIT_VERSION: "1:2.43.0-1ubuntu7.3"', "publish job")
    require(publish, 'UTIL_LINUX_VERSION: "2.39.3-9ubuntu6.5"', "publish job")
    require(publish, "Derive immutable source build metadata", "publish job")
    require(publish, "git rev-parse --verify 'HEAD^{commit}'", "publish job")
    require(publish, '"${source_commit}" != "${GITHUB_SHA}"', "publish job")
    require(publish, 'git show --no-patch --format=%ct "${source_commit}"', "publish job")
    require(publish, "source-date-epoch=${source_date_epoch}", "publish job")
    require(publish, "created=${source_created}", "publish job")

    primary_setup = read_step(publish, "Set up primary remote Docker Buildx client", "publish job")
    repro_setup = read_step(
        publish,
        "Set up independent reproducibility remote Docker Buildx client",
        "publish job",
    )
    primary_inputs = validate_remote_setup(
        primary_setup,
        "coding-agent-primary-${{ github.run_id }}-${{ github.run_attempt }}",
        "docker-container://${{ steps.buildkit-primary.outputs.container }}",
        "primary remote builder setup",
    )
    repro_inputs = validate_remote_setup(
        repro_setup,
        "coding-agent-repro-${{ github.run_id }}-${{ github.run_attempt }}",
        "docker-container://${{ steps.buildkit-repro.outputs.container }}",
        "reproducibility remote builder setup",
    )
    if primary_inputs != repro_inputs:
        fail("Primary and reproducibility remote builders must have identical reviewed inputs.")
    remote_steps = (
        ("Start primary explicit entitlement-free BuildKit daemon", "buildkit-primary", "coding-agent-primary-buildkit", "start"),
        ("Verify primary remote BuildKit entitlement boundary", "buildx-primary", "coding-agent-primary", "verify"),
        ("Capture primary remote BuildKit evidence", "buildx-primary", "coding-agent-primary", "capture"),
        ("Remove primary remote Buildx and BuildKit resources", "buildx-primary", "coding-agent-primary", "cleanup"),
        ("Start independent reproducibility explicit entitlement-free BuildKit daemon", "buildkit-repro", "coding-agent-repro-buildkit", "start"),
        ("Verify independent reproducibility remote BuildKit entitlement boundary", "buildx-repro", "coding-agent-repro", "verify"),
        ("Capture independent reproducibility remote BuildKit evidence", "buildx-repro", "coding-agent-repro", "capture"),
        ("Remove independent reproducibility remote Buildx and BuildKit resources", "buildx-repro", "coding-agent-repro", "cleanup"),
    )
    for title, _step_id, resource, command in remote_steps:
        step = read_step(publish, title, "publish job")
        require(step, f"python3 {REMOTE_BUILDKIT_HELPER} {command}", title)
        if command == "start":
            require(step, resource, title)
            require(step, '--container "${BUILDKIT_CONTAINER}"', title)
            reject(step, '--container "${{ env.BUILDKIT_CONTAINER }}"', title)
        if command in {"verify", "capture"}:
            require(step, '--workspace "${GITHUB_WORKSPACE}"', title)
        if command == "verify":
            buildkit_step = _step_id.replace("buildx-", "buildkit-", 1)
            require(
                step,
                "        env:\n"
                f"          BUILDKIT_CONTAINER: ${{{{ steps.{buildkit_step}.outputs.container }}}}\n"
                f"          BUILDX_BUILDER: ${{{{ steps.{_step_id}.outputs.name }}}}\n"
                "        run:",
                f"{title} trusted environment binding",
            )
            run_script = read_run_script(step, title)
            require(run_script, '--container "${BUILDKIT_CONTAINER}"', title)
            require(run_script, '--builder "${BUILDX_BUILDER}"', title)
            reject(run_script, "${{", f"{title} shell script")
        if command in {"capture", "cleanup"}:
            require(step, "if: always()", title)
    require_count(publish, f"uses: docker/setup-buildx-action@8d2750c68a42422c14e847fe6c8ac0403b4cbd6f", 2, "publish job")
    require_count(publish, "driver: remote", 2, "publish job")
    require_count(publish, "endpoint: docker-container://", 2, "publish job")
    require_count(publish, "cache-binary: false", 2, "publish job")
    require_count(publish, "cleanup: true", 2, "publish job")
    reject(publish, "cache-binary: true", "publish job")
    reject(publish, "cleanup: false", "publish job")
    require_count(publish, '--workspace "${GITHUB_WORKSPACE}"', 5, "publish job")
    for forbidden in ("driver: docker-container", "driver-opts:", "buildkitd-flags:"):
        reject(publish, forbidden, "publish job")

    require(publish, "evidence_artifact_id: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-id }}", "publish outputs")
    require(publish, "evidence_artifact_digest: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-digest }}", "publish outputs")
    finalizer = read_step(publish, "Finalize exact pushed-candidate artifact custody", "publish job")
    for fragment in (
        "id: finalize-pushed-candidate-evidence",
        "if: always()",
        f"python3 {RELEASE_ARTIFACT_CUSTODY_HELPER} finalize",
        '--workspace "${GITHUB_WORKSPACE}"',
        "--evidence-dir artifacts/published-images",
        "--contract pushed-image-v1",
        "EVIDENCE_ARTIFACT_NAME: release-pushed-image-evidence-${{ github.run_id }}-${{ github.run_attempt }}",
        "SOURCE_COMMIT: ${{ github.sha }}",
        "RUN_ID: ${{ github.run_id }}",
        "RUN_ATTEMPT: ${{ github.run_attempt }}",
        '--artifact-name "${EVIDENCE_ARTIFACT_NAME}"',
        '--source-commit "${SOURCE_COMMIT}"',
        '--run-id "${RUN_ID}"',
        '--run-attempt "${RUN_ATTEMPT}"',
    ):
        require(finalizer, fragment, "pushed-candidate artifact finalizer")
    for forbidden in (
        '--artifact-name "release-pushed-image-evidence-${{ github.run_id }}-${{ github.run_attempt }}"',
        '--source-commit "${{ github.sha }}"',
        '--run-id "${{ github.run_id }}"',
        '--run-attempt "${{ github.run_attempt }}"',
    ):
        reject(finalizer, forbidden, "pushed-candidate artifact finalizer")
    upload = read_step(publish, "Upload finalized untagged pushed-candidate evidence", "publish job")
    for fragment in (
        "id: upload-pushed-candidate-evidence",
        "if: always() && steps.finalize-pushed-candidate-evidence.outcome == 'success'",
        "uses: actions/upload-artifact@043fb46d1a93c77aae656e7c1c64a875d1fc6a0a",
        "name: release-pushed-image-evidence-${{ github.run_id }}-${{ github.run_attempt }}",
        "path: artifacts/published-images/",
        "if-no-files-found: error",
        "include-hidden-files: false",
        "overwrite: false",
        "retention-days: 30",
    ):
        require(upload, fragment, "pushed-candidate artifact upload")
    reject(upload, "if-no-files-found: warn", "pushed-candidate artifact upload")
    output_validation = read_step(publish, "Validate immutable pushed-candidate artifact outputs", "publish job")
    for fragment in (
        "id: validate-pushed-candidate-artifact-outputs",
        "if: always() && steps.upload-pushed-candidate-evidence.outcome == 'success'",
        "EVIDENCE_ARTIFACT_ID: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-id }}",
        "EVIDENCE_ARTIFACT_DIGEST: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-digest }}",
        "EVIDENCE_ARTIFACT_URL: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-url }}",
        '[[ "${EVIDENCE_ARTIFACT_ID}" =~ ^[1-9][0-9]{0,19}$ ]]',
        '[[ "${EVIDENCE_ARTIFACT_DIGEST}" =~ ^[0-9a-f]{64}$ ]]',
        'expected_url="${GITHUB_SERVER_URL}/${GITHUB_REPOSITORY}/actions/runs/${GITHUB_RUN_ID}/artifacts/${EVIDENCE_ARTIFACT_ID}"',
        '[[ "${EVIDENCE_ARTIFACT_URL}" == "${expected_url}" ]]',
    ):
        require(output_validation, fragment, "pushed-candidate artifact output validation")
    prepare_download = read_step(
        publish,
        "Prepare isolated pushed-candidate artifact verification destination",
        "publish job",
    )
    for fragment in (
        "id: prepare-pushed-candidate-artifact-verification",
        "if: always() && steps.validate-pushed-candidate-artifact-outputs.outcome == 'success'",
        'VERIFY_DIRECTORY: ${{ runner.temp }}/release-pushed-image-evidence-${{ github.run_id }}-${{ github.run_attempt }}',
        'expected_directory="${RUNNER_TEMP}/release-pushed-image-evidence-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}"',
        '[[ ! -e "${VERIFY_DIRECTORY}" && ! -L "${VERIFY_DIRECTORY}" ]]',
        'install -d -m 0700 -- "${VERIFY_DIRECTORY}"',
    ):
        require(prepare_download, fragment, "pushed-candidate artifact verification destination")
    download = read_step(publish, "Download immutable pushed-candidate artifact by ID", "publish job")
    for fragment in (
        "id: download-pushed-candidate-evidence",
        "if: always() && steps.prepare-pushed-candidate-artifact-verification.outcome == 'success'",
        "uses: actions/download-artifact@3e5f45b2cfb9172054b4087a40e8e0b5a5461e7c",
        "artifact-ids: ${{ steps.upload-pushed-candidate-evidence.outputs.artifact-id }}",
        "path: ${{ runner.temp }}/release-pushed-image-evidence-${{ github.run_id }}-${{ github.run_attempt }}",
        "merge-multiple: false",
        "digest-mismatch: error",
    ):
        require(download, fragment, "pushed-candidate artifact download")
    downloaded_verification = read_step(
        publish, "Verify downloaded pushed-candidate artifact custody", "publish job"
    )
    for forbidden in (
        "\n          name:",
        "\n          pattern:",
        "\n          github-token:",
        "\n          repository:",
        "\n          run-id:",
        "\n          skip-decompress:",
    ):
        reject(download, forbidden, "pushed-candidate artifact download")
    for fragment in (
        "id: verify-downloaded-pushed-candidate-evidence",
        "if: always() && steps.download-pushed-candidate-evidence.outcome == 'success'",
        f"python3 {RELEASE_ARTIFACT_CUSTODY_HELPER} verify",
        '--workspace "${RUNNER_TEMP}"',
        '--evidence-dir "release-pushed-image-evidence-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}"',
        "--contract pushed-image-v1",
        '--artifact-name "release-pushed-image-evidence-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}"',
        '--source-commit "${GITHUB_SHA}"',
        '--run-id "${GITHUB_RUN_ID}"',
        '--run-attempt "${GITHUB_RUN_ATTEMPT}"',
    ):
        require(downloaded_verification, fragment, "downloaded pushed-candidate artifact verification")
    require_adjacent_steps(
        publish,
        "Finalize exact pushed-candidate artifact custody",
        "Upload finalized untagged pushed-candidate evidence",
        "publish job",
    )
    require_adjacent_steps(
        publish,
        "Upload finalized untagged pushed-candidate evidence",
        "Validate immutable pushed-candidate artifact outputs",
        "publish job",
    )
    require_adjacent_steps(
        publish,
        "Validate immutable pushed-candidate artifact outputs",
        "Prepare isolated pushed-candidate artifact verification destination",
        "publish job",
    )
    require_adjacent_steps(
        publish,
        "Prepare isolated pushed-candidate artifact verification destination",
        "Download immutable pushed-candidate artifact by ID",
        "publish job",
    )
    require_adjacent_steps(
        publish,
        "Download immutable pushed-candidate artifact by ID",
        "Verify downloaded pushed-candidate artifact custody",
        "publish job",
    )
    require_before(
        publish,
        "Remove independent reproducibility remote Buildx and BuildKit resources",
        "Finalize exact pushed-candidate artifact custody",
        "publish job",
    )

    app_primary = read_step(
        publish,
        "Build and push untagged unattested app candidate by digest",
        "publish job",
    )
    sandbox_primary = read_step(
        publish,
        "Build and push untagged unattested sandbox candidate by digest",
        "publish job",
    )
    app_rebuild = read_step(
        publish,
        "Rebuild and push app candidate with independent builder and no cache",
        "publish job",
    )
    sandbox_rebuild = read_step(
        publish,
        "Rebuild and push sandbox candidate with independent builder and no cache",
        "publish job",
    )
    require(app_primary, "id: app-build", "primary app build")
    require(sandbox_primary, "id: sandbox-build", "primary sandbox build")
    require(app_rebuild, "id: app-rebuild", "reproducibility app rebuild")
    require(sandbox_rebuild, "id: sandbox-rebuild", "reproducibility sandbox rebuild")
    app_primary_inputs = normalized_build_inputs(
        app_primary,
        "${{ steps.buildx-primary.outputs.name }}",
        context="primary app build",
    )
    app_rebuild_inputs = normalized_build_inputs(
        app_rebuild,
        "${{ steps.buildx-repro.outputs.name }}",
        context="reproducibility app rebuild",
    )
    if app_primary_inputs != app_rebuild_inputs:
        fail("Primary and no-cache app rebuild inputs must be byte-for-byte identical except builder and no-cache.")
    sandbox_primary_inputs = normalized_build_inputs(
        sandbox_primary,
        "${{ steps.buildx-primary.outputs.name }}",
        context="primary sandbox build",
    )
    sandbox_rebuild_inputs = normalized_build_inputs(
        sandbox_rebuild,
        "${{ steps.buildx-repro.outputs.name }}",
        context="reproducibility sandbox rebuild",
    )
    if sandbox_primary_inputs != sandbox_rebuild_inputs:
        fail("Primary and no-cache sandbox rebuild inputs must be byte-for-byte identical except builder and no-cache.")

    require_count(publish, "uses: docker/build-push-action@", 4, "publish job")
    require_count(publish, "push-by-digest=true", 4, "publish job")
    require_count(publish, "name-canonical=true", 4, "publish job")
    require_count(publish, "push=true", 4, "publish job")
    require_count(publish, "rewrite-timestamp=true", 4, "publish job")
    require_count(publish, "oci-mediatypes=true", 4, "publish job")
    require_count(publish, "compatibility-version=30", 4, "publish job")
    require_count(publish, "provenance: false", 4, "publish job")
    require_count(publish, "sbom: false", 4, "publish job")
    require_count(publish, "platforms: linux/amd64", 4, "publish job")
    require_count(publish, "no-cache: true", 4, "publish job")
    require_count(
        publish,
        "SOURCE_DATE_EPOCH=${{ steps.source.outputs.source-date-epoch }}",
        4,
        "publish job",
    )
    require_count(publish, "UBUNTU_SNAPSHOT=${{ env.UBUNTU_SNAPSHOT }}", 4, "publish job")
    require_count(
        publish,
        "UBUNTU_BASE_SOURCES_SHA256=${{ env.UBUNTU_BASE_SOURCES_SHA256 }}",
        4,
        "publish job",
    )
    require_count(publish, "CA_CERTIFICATES_VERSION=${{ env.CA_CERTIFICATES_VERSION }}", 2, "publish job")
    require_count(publish, "GIT_VERSION=${{ env.GIT_VERSION }}", 2, "publish job")
    require_count(publish, "UTIL_LINUX_VERSION=${{ env.UTIL_LINUX_VERSION }}", 2, "publish job")
    require_count(
        publish,
        "io.coding-agent.build.ubuntu-snapshot=${{ env.UBUNTU_SNAPSHOT }}",
        4,
        "publish job",
    )
    require_count(publish, "io.coding-agent.build.ubuntu-packages=", 4, "publish job")
    require_count(
        publish,
        "org.opencontainers.image.revision=${{ steps.source.outputs.commit }}",
        4,
        "publish job",
    )
    require_count(
        publish,
        "org.opencontainers.image.created=${{ steps.source.outputs.created }}",
        4,
        "publish job",
    )
    require_count(
        publish,
        "outputs: type=image,name=${{ steps.image.outputs.app }},push-by-digest=true,name-canonical=true,push=true,rewrite-timestamp=true,oci-mediatypes=true,compatibility-version=30",
        2,
        "publish job",
    )
    require_count(
        publish,
        "outputs: type=image,name=${{ steps.image.outputs.sandbox }},push-by-digest=true,name-canonical=true,push=true,rewrite-timestamp=true,oci-mediatypes=true,compatibility-version=30",
        2,
        "publish job",
    )
    require_count(publish, 'BUILD_DATE=${{ steps.source.outputs.created }}', 2, "publish job")
    reject(publish, "cache-from:", "publish job")
    reject(publish, "cache-to:", "publish job")

    equality = read_step(
        publish,
        "Verify independent no-cache rebuild digest equality",
        "publish job",
    )
    require(equality, "PRIMARY_BUILDER: ${{ steps.buildx-primary.outputs.name }}", "digest equality gate")
    require(equality, "REPRO_BUILDER: ${{ steps.buildx-repro.outputs.name }}", "digest equality gate")
    require(equality, "APP_PRIMARY_DIGEST: ${{ steps.app-build.outputs.digest }}", "digest equality gate")
    require(equality, "APP_REBUILD_DIGEST: ${{ steps.app-rebuild.outputs.digest }}", "digest equality gate")
    require(equality, "SANDBOX_PRIMARY_DIGEST: ${{ steps.sandbox-build.outputs.digest }}", "digest equality gate")
    require(equality, "SANDBOX_REBUILD_DIGEST: ${{ steps.sandbox-rebuild.outputs.digest }}", "digest equality gate")
    require(equality, '^sha256:[0-9a-f]{64}$', "digest equality gate")
    require(equality, 'if [[ "${PRIMARY_BUILDER}" == "${REPRO_BUILDER}" ]]', "digest equality gate")
    require_count(equality, "docker buildx inspect --bootstrap", 2, "digest equality gate")
    require(equality, 'app_equal = os.environ["APP_PRIMARY_DIGEST"] == os.environ["APP_REBUILD_DIGEST"]', "digest equality gate")
    require(equality, 'sandbox_equal = os.environ["SANDBOX_PRIMARY_DIGEST"] == os.environ["SANDBOX_REBUILD_DIGEST"]', "digest equality gate")
    require(equality, '"schema": "coding-agent-build-reproducibility/v2"', "digest equality gate")
    require(equality, '"independentBuildersVerified": os.environ["PRIMARY_BUILDER"] != os.environ["REPRO_BUILDER"]', "digest equality gate")
    require(equality, '"noCacheRebuild": True', "digest equality gate")
    require(equality, '"snapshot": os.environ["UBUNTU_SNAPSHOT"]', "digest equality gate")
    require(equality, '"baseSourcesSha256": os.environ["UBUNTU_BASE_SOURCES_SHA256"]', "digest equality gate")
    require(equality, '"signatureVerificationDisabled": False', "digest equality gate")
    require(equality, '"checkValidUntil": True', "digest equality gate")
    require(equality, '"ca-certificates": os.environ["CA_CERTIFICATES_VERSION"]', "digest equality gate")
    require(equality, '"git": os.environ["GIT_VERSION"]', "digest equality gate")
    require(equality, '"util-linux": os.environ["UTIL_LINUX_VERSION"]', "digest equality gate")
    require_count(equality, '"primaryDigest": os.environ[', 2, "digest equality gate")
    require_count(equality, '"rebuildDigest": os.environ[', 2, "digest equality gate")
    require(equality, '"digestEqualityVerified": app_equal and sandbox_equal', "digest equality gate")
    require(equality, 'if not evidence["digestEqualityVerified"]:', "digest equality gate")
    require(equality, "refusing registry inspection, scanning, signing, or promotion", "digest equality gate")
    require(equality, "not cross-time bit-for-bit reproducibility", "digest equality gate")

    package_manifest_gate = read_step(
        publish,
        "Verify fixed Ubuntu snapshot package manifests in pushed images",
        "publish job",
    )
    require_count(package_manifest_gate, "docker pull --platform linux/amd64", 2, "Ubuntu package manifest gate")
    require_count(package_manifest_gate, "docker run --rm --platform linux/amd64", 2, "Ubuntu package manifest gate")
    require_count(
        package_manifest_gate,
        "tools/ci/validate_ubuntu_package_manifest.py",
        2,
        "Ubuntu package manifest gate",
    )
    require(package_manifest_gate, 'app_reference="${APP_IMAGE}@${APP_DIGEST}"', "Ubuntu package manifest gate")
    require(
        package_manifest_gate,
        'sandbox_reference="${SANDBOX_IMAGE}@${SANDBOX_DIGEST}"',
        "Ubuntu package manifest gate",
    )
    require(package_manifest_gate, '--package "ca-certificates=${CA_CERTIFICATES_VERSION}@all"', "Ubuntu package manifest gate")
    require(package_manifest_gate, '--package "git=${GIT_VERSION}@amd64"', "Ubuntu package manifest gate")
    require(package_manifest_gate, '--package "util-linux=${UTIL_LINUX_VERSION}@amd64"', "Ubuntu package manifest gate")

    vulnerability_scan = read_step(
        publish,
        "Scan pushed app and sandbox digests before production gate",
        "publish job",
    )
    require(
        vulnerability_scan,
        "        env:\n"
        "          APP_IMAGE: ${{ steps.image.outputs.app }}\n"
        "          APP_DIGEST: ${{ steps.app-build.outputs.digest }}\n"
        "          SANDBOX_IMAGE: ${{ steps.image.outputs.sandbox }}\n"
        "          SANDBOX_DIGEST: ${{ steps.sandbox-build.outputs.digest }}\n"
        "        run:",
        "exact-digest Trivy trusted environment binding",
    )
    vulnerability_scan_script = read_run_script(vulnerability_scan, "exact-digest Trivy scan")
    require(vulnerability_scan_script, '"${APP_IMAGE}@${APP_DIGEST}"', "exact-digest Trivy scan")
    require(
        vulnerability_scan_script,
        '"${SANDBOX_IMAGE}@${SANDBOX_DIGEST}"',
        "exact-digest Trivy scan",
    )
    reject(vulnerability_scan_script, "${{", "exact-digest Trivy shell script")

    require(publish, '"schema": "coding-agent-published-image-subjects/v4"', "publish job")
    require(publish, f"BUILDKIT_IMAGE: {BUILDKIT_IMAGE}", "publish job")
    require(publish, '"buildkitImage": os.environ["BUILDKIT_IMAGE"]', "publish job")
    require(publish, '"sourceDateEpoch": int(source_date_epoch)', "publish job")
    require(publish, '"rewriteTimestamp": True', "publish job")
    require(publish, '"compatibilityVersion": "30"', "publish job")
    require(publish, 'builders_independent = os.environ["PRIMARY_BUILDER"] != os.environ["REPRO_BUILDER"]', "publish job")
    require(publish, 'if not (app_equal and sandbox_equal and builders_independent):', "publish job")
    require(publish, '"independentBuildersVerified": builders_independent', "publish job")
    require(publish, '"noCacheRebuild": True', "publish job")
    require_count(publish, '"snapshot": os.environ["UBUNTU_SNAPSHOT"]', 2, "publish job")
    require_count(
        publish,
        '"baseSourcesSha256": os.environ["UBUNTU_BASE_SOURCES_SHA256"]',
        2,
        "publish job",
    )
    require_count(publish, '"signatureVerificationDisabled": False', 2, "publish job")
    require_count(publish, '"checkValidUntil": True', 2, "publish job")
    require_count(publish, '"rebuildDigest": os.environ[', 4, "publish job")
    require_count(publish, '"digestEqualityVerified":', 6, "publish job")
    require(publish, "app_digest: ${{ steps.app-build.outputs.digest }}", "publish job")
    require(publish, "sandbox_digest: ${{ steps.sandbox-build.outputs.digest }}", "publish job")
    reject(publish, "push: true", "publish job")
    reject(publish, "\n          tags:", "publish job")
    reject(publish, "docker/metadata-action@", "publish job")
    reject(publish, "type=semver", "publish job")
    reject(publish, "type=sha", "publish job")
    reject(publish, "docker buildx imagetools create", "publish job")
    reject(publish, "docker tag", "publish job")
    reject(publish, "docker push", "publish job")
    reject(publish, "provenance: mode=max", "publish job")
    reject(publish, "sbom: true", "publish job")
    reject(publish, "id-token: write", "publish job")
    reject(publish, "attestations: write", "publish job")
    reject(publish, "actions/attest@", "publish job")
    reject(
        publish,
        "github.event.head_commit.timestamp || github.event.repository.updated_at",
        "publish job",
    )
    reject(publish, "image=moby/buildkit:buildx-stable-1", "publish job")
    require_before(publish, "Derive immutable source build metadata", "Start primary explicit entitlement-free BuildKit daemon", "publish job")
    require_before(publish, "Verify primary remote BuildKit entitlement boundary", "Build and push untagged unattested app candidate by digest", "publish job")
    require_before(publish, "Build and push untagged unattested sandbox candidate by digest", "Start independent reproducibility explicit entitlement-free BuildKit daemon", "publish job")
    require_before(publish, "Verify independent reproducibility remote BuildKit entitlement boundary", "Rebuild and push app candidate with independent builder and no cache", "publish job")
    require_before(publish, "Rebuild and push sandbox candidate with independent builder and no cache", "Verify independent no-cache rebuild digest equality", "publish job")
    require_before(publish, "Verify independent no-cache rebuild digest equality", "Validate pushed digest identities and registry availability", "publish job")
    require_before(publish, "Verify independent no-cache rebuild digest equality", "Verify fixed Ubuntu snapshot package manifests in pushed images", "publish job")
    require_before(publish, "Validate pushed digest identities and registry availability", "Verify fixed Ubuntu snapshot package manifests in pushed images", "publish job")
    require_before(publish, "Verify fixed Ubuntu snapshot package manifests in pushed images", "Scan pushed app and sandbox digests before production gate", "publish job")

    require_needs(gate, {"publish"}, "pushed sandbox production gate")
    require_permissions(
        gate,
        {"contents": "read", "packages": "read"},
        "pushed sandbox production gate",
    )
    reject(gate, "id-token: write", "pushed sandbox production gate")
    reject(gate, "attestations: write", "pushed sandbox production gate")
    require(
        gate,
        "CODING_AGENT_DOCKER_TEST_IMAGE: ${{ needs.publish.outputs.sandbox_image }}@${{ needs.publish.outputs.sandbox_digest }}",
        "pushed sandbox production gate",
    )
    require(
        gate,
        'docker pull --platform linux/amd64 "${CODING_AGENT_DOCKER_TEST_IMAGE}"',
        "pushed sandbox production gate",
    )
    require(gate, "tools/ci/validate_pushed_image_reference.py", "pushed sandbox production gate")
    docker_test_step = read_step(
        gate,
        "Run mandatory Docker durable lifecycle against pushed digest",
        "pushed sandbox production gate",
    )
    docker_acceptance_step = read_step(
        gate,
        "Validate pushed-digest Docker acceptance evidence",
        "pushed sandbox production gate",
    )
    docker_leak_audit_step = read_step(
        gate,
        "Audit pushed-digest Docker acceptance resource leaks",
        "pushed sandbox production gate",
    )
    reject(docker_test_step, "#", "mandatory Docker lifecycle step")
    reject(docker_acceptance_step, "#", "Docker acceptance validation step")
    reject(docker_leak_audit_step, "#", "Docker acceptance leak-audit step")
    for fragment in (
        'CODING_AGENT_REQUIRE_DOCKER_TESTS: "true"',
        "CODING_AGENT_DOCKER_TEST_RUNTIME_PROBE_OUTPUT: ${{ github.workspace }}/artifacts/docker-acceptance/sandbox-runtime-probe.json",
        "FullyQualifiedName~CodingAgent.IntegrationTests.DockerDurableCommandLifecycleTests",
        "--settings tests/docker-acceptance.runsettings",
        '--logger "trx;LogFileName=docker-durable-lifecycle.trx"',
        "--results-directory artifacts/docker-acceptance",
    ):
        require_count(docker_test_step, fragment, 1, "mandatory Docker lifecycle step")
    for fragment in (
        "if: always()",
        "python3 tools/ci/validate_docker_acceptance.py",
        "--trx artifacts/docker-acceptance/docker-durable-lifecycle.trx",
        "--expected-tests tests/docker-acceptance-tests.txt",
        "--image-inspect artifacts/docker-acceptance/sandbox-image-inspect.json",
        "--runtime-probe artifacts/docker-acceptance/sandbox-runtime-probe.json",
        '--expected-image "${CODING_AGENT_DOCKER_TEST_LOCAL_IMAGE_ID}"',
        '--expected-image-reference "${CODING_AGENT_DOCKER_TEST_IMAGE}"',
        '--expected-daemon-id "${CODING_AGENT_DOCKER_TEST_DAEMON_ID}"',
        '--expected-container-user "1654:1654"',
        "--expected-memory-bytes 1073741824",
        "--expected-pids-limit 128",
        "--expected-cpu-millicores 1000",
        "--expected-tmpfs-bytes 134217728",
        '--instance-id "${DOCKER_ACCEPTANCE_INSTANCE_ID}"',
        "--output artifacts/docker-acceptance/validated-evidence.json",
    ):
        require_count(docker_acceptance_step, fragment, 1, "Docker acceptance validation step")
    for fragment in (
        "if: always()",
        "python3 tools/ci/audit_docker_acceptance_leaks.py",
        "--artifact-dir artifacts/docker-acceptance",
        '--instance-id "${DOCKER_ACCEPTANCE_INSTANCE_ID}"',
        "--acceptance-evidence artifacts/docker-acceptance/validated-evidence.json",
    ):
        require_count(docker_leak_audit_step, fragment, 1, "Docker acceptance leak-audit step")
    require_count(gate, "tools/ci/validate_docker_acceptance.py", 1, "pushed sandbox production gate")
    require_count(gate, "tools/ci/audit_docker_acceptance_leaks.py", 1, "pushed sandbox production gate")
    require_before(
        gate,
        'docker pull --platform linux/amd64 "${CODING_AGENT_DOCKER_TEST_IMAGE}"',
        "tools/ci/validate_pushed_image_reference.py",
        "pushed sandbox production gate",
    )
    require_before(
        gate,
        "tools/ci/validate_pushed_image_reference.py",
        "FullyQualifiedName~CodingAgent.IntegrationTests.DockerDurableCommandLifecycleTests",
        "pushed sandbox production gate",
    )
    require_before(
        gate,
        "docker logout ghcr.io",
        "FullyQualifiedName~CodingAgent.IntegrationTests.DockerDurableCommandLifecycleTests",
        "pushed sandbox production gate",
    )

    require_needs(sign, {"publish", "pushed-sandbox-production-gate"}, "sign job")
    require_permissions(
        sign,
        {
            "contents": "read",
            "actions": "read",
            "packages": "write",
            "id-token": "write",
            "attestations": "write",
        },
        "sign job",
    )
    require(sign, "APP_DIGEST: ${{ needs.publish.outputs.app_digest }}", "sign job")
    require(sign, "SANDBOX_DIGEST: ${{ needs.publish.outputs.sandbox_digest }}", "sign job")
    require_count(sign, "uses: actions/attest@", 4, "sign job")
    require_count(sign, "push-to-registry: true", 4, "sign job")
    require_count(sign, "create-storage-record: false", 4, "sign job")
    installer = read_step(sign, GH_INSTALL_STEP, "sign job")
    attestation_verifier = read_step(sign, GH_VERIFY_STEP, "sign job")
    for fragment in (
        "set -euo pipefail",
        f'version="{GH_VERSION}"',
        'archive="gh_${version}_linux_amd64.tar.gz"',
        f'archive_expected="{GH_LINUX_AMD64_SHA256}"',
        f'binary_expected="{GH_LINUX_AMD64_BINARY_SHA256}"',
        'https://github.com/cli/cli/releases/download/v${version}/${archive}',
        "--proto '=https'",
        "--proto-redir '=https'",
        "--tlsv1.2",
        'echo "${archive_expected}  ${archive}" | sha256sum --check --strict',
        'echo "${binary_expected}  gh_${version}_linux_amd64/bin/gh" | sha256sum --check --strict',
        'sudo install --mode 0755 "gh_${version}_linux_amd64/bin/gh" /usr/local/bin/gh',
        'echo "${binary_expected}  /usr/local/bin/gh" | sha256sum --check --strict',
        "test \"$(stat --format='%u:%g:%a:%F' /usr/local/bin/gh)\" = \"0:0:755:regular file\"",
        '/usr/local/bin/gh version | grep --fixed-strings "gh version ${version} "',
        "printf '%s\\n' '/usr/local/bin' >> \"${GITHUB_PATH}\"",
    ):
        require(installer, fragment, "GitHub CLI installer step")
    require_count(installer, "sha256sum --check --strict", 3, "GitHub CLI installer step")
    reject(installer, "        if:", "GitHub CLI installer step")
    reject(installer, "continue-on-error:", "GitHub CLI installer step")
    for fragment in (
        "set -euo pipefail",
        f'echo "{GH_LINUX_AMD64_BINARY_SHA256}  /usr/local/bin/gh" | sha256sum --check --strict',
        "test \"$(stat --format='%u:%g:%a:%F' /usr/local/bin/gh)\" = \"0:0:755:regular file\"",
        f'/usr/local/bin/gh version | grep --fixed-strings "gh version {GH_VERSION} "',
    ):
        require(attestation_verifier, fragment, "GitHub attestation verifier step")
    require_count(attestation_verifier, "sha256sum --check --strict", 1, "GitHub attestation verifier step")
    reject(attestation_verifier, "        if:", "GitHub attestation verifier step")
    reject(attestation_verifier, "continue-on-error:", "GitHub attestation verifier step")
    require_adjacent_steps(sign, GH_INSTALL_STEP, GH_VERIFY_STEP, "sign job")
    require_count(sign, "/usr/local/bin/gh attestation verify", 2, "sign job")
    require_count(sign, "verify_current_bundle", 5, "sign job")
    require_count(sign, "verify_registry_bundle", 5, "sign job")
    require_count(sign, '--bundle "${bundle}"', 1, "sign job")
    require_count(sign, "--bundle-from-oci", 1, "sign job")
    require_count(sign, "--predicate-type", 2, "sign job")
    require_count(sign, "--signer-workflow", 2, "sign job")
    require_count(sign, "--source-ref", 2, "sign job")
    require_count(sign, "--source-digest", 2, "sign job")
    require_count(sign, "--deny-self-hosted-runners", 2, "sign job")
    require(sign, 'provenance_type="https://slsa.dev/provenance/v1"', "sign job")
    require(sign, 'sbom_type="https://cyclonedx.org/bom"', "sign job")
    require(
        sign,
        'verify_current_bundle app-provenance "${APP_IMAGE}" "${APP_DIGEST}" "${provenance_type}" "${APP_PROVENANCE_BUNDLE}"',
        "sign job",
    )
    require(
        sign,
        'verify_current_bundle app-sbom "${APP_IMAGE}" "${APP_DIGEST}" "${sbom_type}" "${APP_SBOM_BUNDLE}"',
        "sign job",
    )
    require(
        sign,
        'verify_current_bundle sandbox-provenance "${SANDBOX_IMAGE}" "${SANDBOX_DIGEST}" "${provenance_type}" "${SANDBOX_PROVENANCE_BUNDLE}"',
        "sign job",
    )
    require(
        sign,
        'verify_current_bundle sandbox-sbom "${SANDBOX_IMAGE}" "${SANDBOX_DIGEST}" "${sbom_type}" "${SANDBOX_SBOM_BUNDLE}"',
        "sign job",
    )
    require(
        sign,
        'verify_registry_bundle app-provenance "${APP_IMAGE}" "${APP_DIGEST}" "${provenance_type}"',
        "sign job",
    )
    require(
        sign,
        'verify_registry_bundle app-sbom "${APP_IMAGE}" "${APP_DIGEST}" "${sbom_type}"',
        "sign job",
    )
    require(
        sign,
        'verify_registry_bundle sandbox-provenance "${SANDBOX_IMAGE}" "${SANDBOX_DIGEST}" "${provenance_type}"',
        "sign job",
    )
    require(
        sign,
        'verify_registry_bundle sandbox-sbom "${SANDBOX_IMAGE}" "${SANDBOX_DIGEST}" "${sbom_type}"',
        "sign job",
    )
    require_count(sign, 'cosign sign --yes "${', 2, "sign job")
    require_count(sign, "cosign verify", 2, "sign job")
    require(sign, "Install checksum-verified keyless cosign", "sign job")
    require(
        sign,
        "uses: sigstore/cosign-installer@6f9f17788090df1f26f669e9d70d6ae9567deba6",
        "sign job",
    )
    require(sign, 'cosign-release: "v3.1.3"', "sign job")
    reject(sign, "actions/checkout@", "sign job")
    reject(sign, "dotnet test", "sign job")
    reject(sign, "docker buildx imagetools create", "sign job")
    reject(sign, "Publish immutable deployment references", "sign job")
    require_before(
        sign,
        "Generate SBOMs for the gated immutable digests",
        "Attest gated app build provenance",
        "sign job",
    )
    require_before(
        sign,
        "Attest gated sandbox SBOM",
        GH_INSTALL_STEP,
        "sign job",
    )
    require_before(
        sign,
        "Verify current and registry-published GitHub attestations",
        "Install checksum-verified keyless cosign",
        "sign job",
    )
    require_before(
        sign,
        "Install checksum-verified keyless cosign",
        "Sign immutable app and sandbox digests",
        "sign job",
    )
    require_before(
        sign,
        "Sign immutable app and sandbox digests",
        "Verify the just-created signature identities",
        "sign job",
    )

    require_needs(promote, {"publish", "sign"}, "promote job")
    require_permissions(promote, {"packages": "write"}, "promote job")
    promote_setup = read_step(
        promote,
        "Install checksum-pinned Docker Buildx client for tag promotion",
        "promote job",
    )
    for fragment in (
        'version="v0.36.1"',
        'binary="buildx-${version}.linux-amd64"',
        f'expected="{BUILDX_LINUX_AMD64_SHA256}"',
        'https://github.com/docker/buildx/releases/download/${version}/${binary}',
        'sha256sum --check --strict',
        '/usr/local/lib/docker/cli-plugins/docker-buildx',
        f'github.com/docker/buildx v0.36.1 {BUILDX_COMMIT}',
    ):
        require(promote_setup, fragment, "promotion Buildx client install")
    reject(promote, "docker/setup-buildx-action@", "promote job")
    reject(promote, "driver:", "promote job")
    reject(promote, "buildkitd", "promote job")
    require(promote, "APP_IMAGE: ${{ needs.publish.outputs.app_image }}", "promote job")
    require(promote, "APP_DIGEST: ${{ needs.publish.outputs.app_digest }}", "promote job")
    require(promote, "SANDBOX_IMAGE: ${{ needs.publish.outputs.sandbox_image }}", "promote job")
    require(promote, "SANDBOX_DIGEST: ${{ needs.publish.outputs.sandbox_digest }}", "promote job")
    require(promote, "GHCR_USERNAME: ${{ github.actor }}", "promote job")
    require(promote, "GHCR_PASSWORD: ${{ github.token }}", "promote job")
    require(promote, "preflight_release_tag()", "promote job")
    require(promote, '"https://ghcr.io/token?{query}"', "promote job")
    require(promote, '"scope": f"repository:{repository}:pull"', "promote job")
    require(promote, '"HEAD"', "promote job")
    require(promote, '"Docker-Content-Digest"', "promote job")
    require(promote, "TRANSIENT_STATUS = {408, 425, 429, 500, 502, 503, 504}", "promote job")
    require(promote, "for attempt in range(1, 4):", "promote job")
    require(promote, "{200, 404}", "promote job")
    require(promote, "if manifest_status == 404:", "promote job")
    require(promote, 'evidence["state"] = "absent"', "promote job")
    require(promote, 'evidence["state"] = "already-target"', "promote job")
    require(promote, 'evidence["state"] = "conflict"', "promote job")
    require(promote, "if observed_digest != expected_digest:", "promote job")
    require(promote, "Refusing to overwrite existing tag", "promote job")
    require(promote, "auth, rate-limit, service, and transport failures block", "promote job")
    require(promote, 'preflight_subject app "${APP_IMAGE}" "${APP_DIGEST}"', "promote job")
    require(promote, 'preflight_subject sandbox "${SANDBOX_IMAGE}" "${SANDBOX_DIGEST}"', "promote job")
    require_count(promote, "docker buildx imagetools create", 1, "promote job")
    require(promote, "--prefer-index=false", "promote job")
    require_count(promote, '--tag "${', 2, "promote job")
    require(promote, '"${image}@${digest}"', "promote job")
    require(promote, "--format '{{json .Manifest.Digest}}'", "promote job")
    require(promote, 'if [[ "${actual_digest}" != "${expected_digest}" ]]', "promote job")
    require(promote, 'promote_subject app "${APP_IMAGE}" "${APP_DIGEST}"', "promote job")
    require(promote, 'promote_subject sandbox "${SANDBOX_IMAGE}" "${SANDBOX_DIGEST}"', "promote job")
    require(promote, '"schema": "coding-agent-release-tag-preflight/v1"', "promote job")
    require(promote, '"schema": "coding-agent-release-tag-promotion/v2"', "promote job")
    require(promote, '"tagOverwritePreflightVerified": True', "promote job")
    require(promote, '"digestEqualityVerified": True', "promote job")
    require(
        promote,
        "Registry preflight and tag creation are not an atomic compare-and-swap operation.",
        "promote job",
    )
    require(promote, "Deployments must continue to use the digest references above.", "promote job")
    reject(promote, "id-token: write", "promote job")
    reject(promote, "attestations: write", "promote job")
    reject(promote, "actions/attest@", "promote job")
    reject(promote, "cosign sign", "promote job")
    reject(promote, "actions/checkout@", "promote job")
    reject(promote, "dotnet test", "promote job")
    require_before(
        promote,
        'preflight_subject app "${APP_IMAGE}" "${APP_DIGEST}"',
        'promote_subject app "${APP_IMAGE}" "${APP_DIGEST}"',
        "promote job",
    )
    require_before(
        promote,
        'preflight_subject sandbox "${SANDBOX_IMAGE}" "${SANDBOX_DIGEST}"',
        'promote_subject app "${APP_IMAGE}" "${APP_DIGEST}"',
        "promote job",
    )
    require_before(
        promote,
        "Promote verified digests after fail-closed tag preflight",
        "Publish immutable deployment references",
        "promote job",
    )
    require_before(
        promote,
        "Publish immutable deployment references",
        "Upload verified tag-promotion evidence",
        "promote job",
    )

    require_count(workflow, "driver: remote", 2, "release workflow")
    require_count(workflow, "endpoint: docker-container://", 2, "release workflow")
    require_count(workflow, f"python3 {REMOTE_BUILDKIT_HELPER} start", 2, "release workflow")
    require_count(workflow, f"python3 {REMOTE_BUILDKIT_HELPER} verify", 2, "release workflow")
    require_count(workflow, f"python3 {REMOTE_BUILDKIT_HELPER} capture", 2, "release workflow")
    require_count(workflow, f"python3 {REMOTE_BUILDKIT_HELPER} cleanup", 2, "release workflow")
    for forbidden in ("driver: docker-container", "driver-opts:", "buildkitd-flags:"):
        reject(workflow, forbidden, "release workflow")

    for job_name, job in jobs.items():
        if job_name != "sign":
            reject(job, "actions/attest@", f"non-sign job {job_name!r}")
            reject(job, "id-token: write", f"non-sign job {job_name!r}")
        if job_name != "promote":
            reject(job, "docker buildx imagetools create", f"non-promote job {job_name!r}")

    action_references = re.findall(r"(?m)^\s*uses:\s*([^\s#]+)\s*$", workflow)
    mutable = [reference for reference in action_references if not PINNED_ACTION.fullmatch(f"uses: {reference}")]
    if mutable:
        fail("Release workflow contains mutable action references: " + ", ".join(mutable))


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("workflow", type=Path)
    args = parser.parse_args()
    try:
        workflow = args.workflow.read_text(encoding="utf-8")
        validate(workflow)
        validate_remote_buildkit_helper(args.workflow.resolve().parents[2])
        validate_release_artifact_custody_helper(args.workflow.resolve().parents[2])
        validate_submission_admission_control_contract(args.workflow.resolve().parents[2])
        validate_dependency_review_contract(args.workflow.resolve().parents[2])
        validate_production_validation_shell_contract(args.workflow.resolve().parents[2])
        validate_release_workflow_shell_contract(args.workflow.resolve().parents[2])
        validate_codeql_contract(args.workflow.resolve().parents[2])
        validate_dependabot_contract(args.workflow.resolve().parents[2])
        validate_merge_queue_contract(args.workflow.resolve().parents[2])
        print("Release pushed-digest production gate contract passed.")
        return 0
    except (OSError, ValueError) as error:
        print(f"Release pushed-digest production gate contract failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())

