from __future__ import annotations

import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import textwrap
import unittest
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_github_dependency_review_contract.py"
spec = importlib.util.spec_from_file_location("github_dependency_review_contract", VALIDATOR_PATH)
if spec is None or spec.loader is None:
    raise RuntimeError(f"Unable to load {VALIDATOR_PATH}")
contract = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = contract
spec.loader.exec_module(contract)


class GitHubDependencyReviewContractTests(unittest.TestCase):
    workflow_relative = Path(".github/workflows/production-ci.yml")

    @classmethod
    def setUpClass(cls) -> None:
        cls.workflow = (REPOSITORY_ROOT / cls.workflow_relative).read_text(encoding="utf-8")
        marker = "          /usr/bin/python3 -I -S - <<'PY'\n"
        end_marker = "          PY\n"
        start = cls.workflow.index(marker) + len(marker)
        end = cls.workflow.index(end_marker, start)
        cls.guard_script = textwrap.dedent(cls.workflow[start:end])

    def create_root(self, raw: str) -> Path:
        root = Path(raw)
        target = root / self.workflow_relative
        target.parent.mkdir(parents=True)
        shutil.copyfile(REPOSITORY_ROOT / self.workflow_relative, target)
        return root

    def write(self, root: Path, text: str) -> None:
        (root / self.workflow_relative).write_text(text, encoding="utf-8", newline="\n")

    def replace_and_reject(self, old: str, new: str, message: str = "contract") -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            mutated = self.workflow.replace(old, new, 1)
            self.assertNotEqual(mutated, self.workflow)
            self.write(root, mutated)
            with self.assertRaisesRegex(contract.DependencyReviewContractError, message):
                contract.validate(root)

    def run_guard(self, payload: str | None) -> subprocess.CompletedProcess[str]:
        environment = os.environ.copy()
        environment.pop("INVALID_LICENSE_CHANGES", None)
        if payload is not None:
            environment["INVALID_LICENSE_CHANGES"] = payload
        return subprocess.run(
            [sys.executable, "-c", self.guard_script],
            cwd=REPOSITORY_ROOT,
            env=environment,
            check=False,
            capture_output=True,
            text=True,
            timeout=10,
        )

    def test_repository_contract_passes(self) -> None:
        result = contract.validate(REPOSITORY_ROOT)
        self.assertEqual(contract.ACTION_SHA, result.action_sha)
        self.assertEqual(
            "0df3f57e55ee27c45565724c591ff7b639da2def9de06b963f9be02d1f230dd4",
            result.action_job_sha256,
        )
        self.assertEqual(
            "5d9a443624bac63b11b970186ca33d48844d9ffb6b7437e4292412696fad28b0",
            result.license_job_sha256,
        )

    def test_license_guard_accepts_only_empty_exact_schema(self) -> None:
        result = self.run_guard(json.dumps({"unlicensed": [], "unresolved": [], "forbidden": []}))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("license admission passed", result.stdout)

    def test_license_guard_rejects_duplicate_top_level_members_that_can_hide_rejections(self) -> None:
        cases = (
            '{"unlicensed":[{"name":"hidden-canary"}],"unlicensed":[],"unresolved":[],"forbidden":[]}',
            '{"unlicensed":[],"unresolved":[{"name":"hidden-canary"}],"unresolved":[],"forbidden":[]}',
            '{"unlicensed":[],"unresolved":[],"forbidden":[{"name":"hidden-canary"}],"forbidden":[]}',
        )
        for payload in cases:
            with self.subTest(payload=payload):
                result = self.run_guard(payload)
                self.assertNotEqual(0, result.returncode)
                self.assertIn("duplicate-member", result.stderr)
                self.assertNotIn("hidden-canary", result.stderr)

    def test_license_guard_rejects_absent_malformed_oversized_or_wrong_schema(self) -> None:
        cases = (
            (None, "did not emit"),
            ("", "did not emit"),
            ("{", "malformed"),
            ("x" * 262145, "exceeds 262144 bytes"),
            (json.dumps([]), "contain exactly"),
            (json.dumps({"unlicensed": [], "unresolved": []}), "contain exactly"),
            (json.dumps({"unlicensed": [], "unresolved": [], "forbidden": [], "extra": []}), "contain exactly"),
            (json.dumps({"unlicensed": {}, "unresolved": [], "forbidden": []}), "must be an array"),
        )
        for payload, expected in cases:
            with self.subTest(payload=(payload[:20] if payload else payload), expected=expected):
                result = self.run_guard(payload)
                self.assertNotEqual(0, result.returncode)
                self.assertIn(expected, result.stderr)

    def test_license_guard_rejects_every_nonempty_invalid_category(self) -> None:
        for category in ("unlicensed", "unresolved", "forbidden"):
            payload = {"unlicensed": [], "unresolved": [], "forbidden": []}
            payload[category] = [{"name": "canary"}]
            result = self.run_guard(json.dumps(payload))
            self.assertNotEqual(0, result.returncode)
            self.assertIn(f"{category}=1", result.stderr)

    def test_rejects_missing_pr_trigger(self) -> None:
        self.replace_and_reject("  pull_request:\n", "  issues:\n", "pull_request trigger")

    def test_rejects_pull_request_target(self) -> None:
        self.replace_and_reject("  pull_request:\n", "  pull_request_target:\n", "pull_request")

    def test_rejects_non_pr_job_execution(self) -> None:
        self.replace_and_reject(
            "    if: github.event_name == 'pull_request'\n",
            "    if: always()\n",
        )

    def test_rejects_consumer_without_producer_success_binding(self) -> None:
        self.replace_and_reject(
            "      needs.dependency-review.result == 'success'\n",
            "      always()\n",
        )

    def test_rejects_consumer_without_dependency_need(self) -> None:
        self.replace_and_reject(
            "    needs: dependency-review\n",
            "    needs: test-build-scan\n",
        )

    def test_rejects_runner_and_timeout_drift(self) -> None:
        for old, new in (
            ("    runs-on: ubuntu-24.04\n", "    runs-on: ubuntu-latest\n"),
            ("    timeout-minutes: 10\n", "    timeout-minutes: 60\n"),
            ("    timeout-minutes: 5\n", "    timeout-minutes: 60\n"),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)

    def test_rejects_permission_weakening_or_broadening(self) -> None:
        for old, new in (
            (
                "      contents: read # Query only dependency metadata for the pull request.\n",
                "      contents: write # Broadened.\n",
            ),
            (
                "      contents: read # Query only dependency metadata for the pull request.\n",
                "      contents: read # Query only dependency metadata for the pull request.\n      pull-requests: write # Comment.\n",
            ),
            ("    permissions: {}\n", "    permissions:\n      contents: read\n"),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)

    def test_rejects_mutable_or_wrong_action_identity(self) -> None:
        for replacement in (
            "actions/dependency-review-action@v5",
            "actions/dependency-review-action@" + "0" * 40,
            "attacker/dependency-review-action@" + contract.ACTION_SHA,
        ):
            with self.subTest(replacement=replacement):
                self.replace_and_reject(contract.ACTION_REFERENCE, replacement)

    def test_rejects_vulnerability_gate_weakening(self) -> None:
        for old, new in (
            ("          vulnerability-check: true\n", "          vulnerability-check: false\n"),
            ("          fail-on-severity: low\n", "          fail-on-severity: high\n"),
            (
                "          fail-on-scopes: unknown, runtime, development\n",
                "          fail-on-scopes: runtime\n",
            ),
            ("          warn-only: false\n", "          warn-only: true\n"),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)

    def test_rejects_license_gate_or_allowlist_drift(self) -> None:
        for old, new in (
            ("          license-check: true\n", "          license-check: false\n"),
            ("          allow-licenses: Apache-2.0, MIT\n", "          allow-licenses: MIT\n"),
            ("          allow-licenses: Apache-2.0, MIT\n", "          allow-licenses: MIT, Apache-2.0\n"),
            ("          allow-licenses: Apache-2.0, MIT\n", "          allow-licenses: Apache-2.0, BSD-3-Clause, MIT\n"),
            ("          allow-licenses: Apache-2.0, MIT\n", "          allow-licenses: Apache-2.0, Not-SPDX, MIT\n"),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)

    def test_rejects_license_or_advisory_exceptions(self) -> None:
        insertion = "          allow-licenses: Apache-2.0, MIT\n"
        for extra in (
            "          deny-licenses: GPL-3.0-only\n",
            "          allow-dependencies-licenses: pkg:nuget/example\n",
            "          allow-ghsas: GHSA-abcd-1234-5678\n",
            "          config-file: .github/dependency-review.yml\n",
        ):
            with self.subTest(extra=extra):
                self.replace_and_reject(insertion, insertion + extra)

    def test_rejects_action_id_or_output_binding_drift(self) -> None:
        for old, new in (
            ("        id: dependency_review\n", "        id: review\n"),
            (
                "      invalid-license-changes: ${{ steps.dependency_review.outputs.invalid-license-changes }}\n",
                "      invalid-license-changes: ${{ steps.dependency_review.outputs.dependency-changes }}\n",
            ),
            (
                "          INVALID_LICENSE_CHANGES: ${{ needs.dependency-review.outputs.invalid-license-changes }}\n",
                "          INVALID_LICENSE_CHANGES: ${{ steps.dependency_review.outputs.invalid-license-changes }}\n",
            ),
            (
                "          INVALID_LICENSE_CHANGES: ${{ needs.dependency-review.outputs.invalid-license-changes }}\n",
                "          INVALID_LICENSE_CHANGES: ${{ github.event.pull_request.title }}\n",
            ),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)

    def test_rejects_license_guard_removal_or_fail_open_drift(self) -> None:
        for old, new in (
            (
                "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n",
                "        shell: bash\n",
            ),
            (
                "          /usr/bin/python3 -I -S - <<'PY'\n",
                "          python3 - <<'PY'\n",
            ),
            (
                "          /usr/bin/python3 -I -S - <<'PY'\n",
                "          /usr/bin/python3 -S - <<'PY'\n",
            ),
            (
                "          /usr/bin/python3 -I -S - <<'PY'\n",
                "          /usr/bin/python3 -I - <<'PY'\n",
            ),
            ('          BASH_ENV: ""\n', "          BASH_ENV: /tmp/poison\n"),
            ('          ENV: ""\n', "          ENV: /tmp/poison\n"),
            (
                "              payload = json.loads(raw, object_pairs_hook=reject_duplicate_members)\n",
                "              payload = json.loads(raw)\n",
            ),
            ("                  if name in seen:\n", "                  if False:\n"),
            (
                '          for category in ("unlicensed", "unresolved", "forbidden"):\n',
                '          for category in ("forbidden",):\n',
            ),
            ("          if populated:\n", "          if False:\n"),
            ("      - name: Enforce dependency license admission\n", "      - name: License report only\n"),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)

    def test_rejects_comment_retry_scorecard_and_token_drift(self) -> None:
        for old, new in (
            ("          comment-summary-in-pr: never\n", "          comment-summary-in-pr: always\n"),
            ("          retry-on-snapshot-warnings: false\n", "          retry-on-snapshot-warnings: true\n"),
            ("          show-openssf-scorecard: false\n", "          show-openssf-scorecard: true\n"),
            ("          repo-token: ${{ github.token }}\n", "          repo-token: ${{ secrets.ADMIN_TOKEN }}\n"),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)

    def test_rejects_execution_or_error_suppression(self) -> None:
        step_anchor = "      - name: Enforce dependency license admission\n"
        for injected in (
            "        continue-on-error: true\n",
            "        if: always()\n",
            "      - name: Check out untrusted pull request\n        uses: actions/checkout@" + "0" * 40 + "\n",
            "      - name: Execute pull request file\n        run: ./untrusted-pr-script.sh\n",
        ):
            with self.subTest(injected=injected):
                if injected.startswith("        "):
                    self.replace_and_reject(step_anchor, step_anchor + injected)
                else:
                    self.replace_and_reject(step_anchor, injected + step_anchor)

    def test_rejects_any_action_in_isolated_consumer(self) -> None:
        self.replace_and_reject(
            "    steps:\n      - name: Enforce dependency license admission\n",
            "    steps:\n      - uses: actions/checkout@" + "0" * 40 + "\n      - name: Enforce dependency license admission\n",
        )

    def test_rejects_guard_moved_back_into_producer_job(self) -> None:
        self.replace_and_reject(
            "\n  dependency-license-admission:\n",
            "\n      - name: Enforce dependency license admission\n        run: exit 1\n\n  dependency-license-admission-renamed:\n",
        )

    def test_rejects_duplicate_job_and_jobs_root(self) -> None:
        self.replace_and_reject(
            "  test-build-scan:\n",
            contract.EXPECTED_ACTION_JOB + "  test-build-scan:\n",
            "duplicate job",
        )
        self.replace_and_reject("jobs:\n", "jobs:\njobs:\n", "exactly one jobs root")

    def test_rejects_unknown_job_key(self) -> None:
        self.replace_and_reject(
            "    timeout-minutes: 10\n",
            "    timeout-minutes: 10\n    continue-on-error: true\n",
        )

    def test_rejects_noncanonical_text(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            path.write_bytes(path.read_bytes().replace(b"\n", b"\r\n"))
            with self.assertRaisesRegex(contract.DependencyReviewContractError, "CR bytes"):
                contract.validate(root)
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            path.write_bytes(b"\xef\xbb\xbf" + path.read_bytes())
            with self.assertRaisesRegex(contract.DependencyReviewContractError, "BOM"):
                contract.validate(root)
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            path.write_bytes(path.read_bytes().rstrip(b"\n"))
            with self.assertRaisesRegex(contract.DependencyReviewContractError, "final LF"):
                contract.validate(root)

    @unittest.skipUnless(hasattr(Path, "symlink_to"), "symlinks unsupported")
    def test_rejects_symlink_workflow(self) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            target = root / "production-ci-target.yml"
            path.replace(target)
            try:
                path.symlink_to(target)
            except OSError as error:
                self.skipTest(f"symlink creation unavailable: {error}")
            with self.assertRaisesRegex(contract.DependencyReviewContractError, "symlinks are forbidden"):
                contract.validate(root)


if __name__ == "__main__":
    unittest.main()
