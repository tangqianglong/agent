from __future__ import annotations

import importlib.util
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

REPOSITORY_ROOT = Path(__file__).resolve().parents[3]
VALIDATOR_PATH = REPOSITORY_ROOT / "tools/ci/validate_github_codeql_contract.py"
SPEC = importlib.util.spec_from_file_location("coding_agent_validate_github_codeql_contract", VALIDATOR_PATH)
if SPEC is None or SPEC.loader is None:
    raise RuntimeError(f"Could not load {VALIDATOR_PATH}.")
contract = importlib.util.module_from_spec(SPEC)
sys.modules[SPEC.name] = contract
SPEC.loader.exec_module(contract)


class GitHubCodeQLContractTests(unittest.TestCase):
    workflow_relative = Path(".github/workflows/production-ci.yml")

    def create_root(self, raw: str) -> Path:
        root = Path(raw)
        shutil.copytree(REPOSITORY_ROOT / ".github", root / ".github")
        return root

    def replace_and_reject(
        self,
        old: str,
        new: str,
        message: str = "CodeQL|codeql|security-events|workflow",
        *,
        relative: Path | None = None,
    ) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / (relative or self.workflow_relative)
            source = path.read_text(encoding="utf-8")
            self.assertEqual(1, source.count(old), old)
            path.write_text(source.replace(old, new, 1), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.CodeQLContractError, message):
                contract.validate(root)

    def replace_codeql_job_and_reject(
        self,
        old: str,
        new: str,
        message: str = "CodeQL|codeql|security-events|workflow",
    ) -> None:
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            path = root / self.workflow_relative
            source = path.read_text(encoding="utf-8")
            job = contract._read_jobs(source)[contract.CODEQL_JOB_ID]
            self.assertEqual(1, job.count(old), old)
            mutated_job = job.replace(old, new, 1)
            self.assertEqual(1, source.count(job), "CodeQL job must be uniquely addressable")
            path.write_text(source.replace(job, mutated_job, 1), encoding="utf-8", newline="\n")
            with self.assertRaisesRegex(contract.CodeQLContractError, message):
                contract.validate(root)

    def test_repository_contract_passes(self) -> None:
        result = contract.validate(REPOSITORY_ROOT)
        self.assertEqual(contract.CODEQL_SHA, result.codeql_sha)
        self.assertEqual(7, result.workflow_file_count)
        self.assertEqual(2, result.action_reference_count)
        self.assertEqual(1, result.security_events_write_count)
        self.assertEqual(64, len(result.workflow_sha256))
        self.assertEqual(64, len(result.codeql_job_sha256))

    def test_rejects_mutable_or_changed_codeql_action_refs(self) -> None:
        for old, new in (
            (f"github/codeql-action/init@{contract.CODEQL_SHA}", "github/codeql-action/init@v4"),
            (f"github/codeql-action/analyze@{contract.CODEQL_SHA}", "github/codeql-action/analyze@v4"),
            (f"github/codeql-action/init@{contract.CODEQL_SHA}", "github/codeql-action/init@" + "0" * 40),
            (f"github/codeql-action/analyze@{contract.CODEQL_SHA}", "github/codeql-action/analyze@" + "0" * 40),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)

    def test_rejects_missing_init_analyze_or_autobuild(self) -> None:
        for old, new in (
            ("        uses: github/codeql-action/init@", "        uses: actions/checkout@"),
            ("        uses: github/codeql-action/analyze@", "        uses: actions/checkout@"),
            (
                "      - name: Restore for CodeQL\n",
                "      - name: Autobuild CodeQL\n        uses: github/codeql-action/autobuild@"
                + contract.CODEQL_SHA
                + "\n\n      - name: Restore for CodeQL\n",
            ),
        ):
            with self.subTest(new=new[:80]):
                self.replace_and_reject(old, new)

    def test_rejects_language_build_mode_query_or_upload_drift(self) -> None:
        for old, new in (
            ("          languages: csharp\n", "          languages: javascript-typescript\n"),
            ("          build-mode: manual\n", "          build-mode: autobuild\n"),
            ("          queries: security-extended\n", "          queries: security-and-quality\n"),
            ('          category: "/language:csharp"\n', '          category: "/language:javascript"\n'),
            ("          upload: true\n", "          upload: false\n"),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)

    def test_rejects_permission_broadening_removal_or_escape(self) -> None:
        for old, new in (
            ("      actions: read # Read workflow metadata required by CodeQL.\n", "      actions: write\n"),
            ("      contents: read # Check out the exact source revision only.\n", "      contents: write\n"),
            ("      security-events: write # Upload CodeQL SARIF results only.\n", ""),
            ("      security-events: write # Upload CodeQL SARIF results only.\n", "      security-events: read\n"),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)
        self.replace_and_reject(
            "permissions:\n  contents: read\n",
            "permissions:\n  contents: read\n  security-events: write\n",
            relative=Path(".github/workflows/release-image.yml"),
        )

    def test_rejects_checkout_or_sdk_supply_chain_drift(self) -> None:
        for old, new in (
            ("          persist-credentials: false\n", "          persist-credentials: true\n"),
            (
                "actions/setup-dotnet@67a3573c9a986a3f9c594539f4ab511d57bb3ce9",
                "actions/setup-dotnet@v5",
            ),
            ("          global-json-file: global.json\n", "          dotnet-version: 10.x\n"),
        ):
            with self.subTest(new=new):
                self.replace_codeql_job_and_reject(old, new)

    def test_rejects_bash_startup_environment_or_shell_hardening_drift(self) -> None:
        for old, new in (
            (
                "    defaults:\n      run:\n        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n",
                "",
            ),
            (
                "        shell: /usr/bin/bash --noprofile --norc -euo pipefail {0}\n",
                "        shell: /usr/bin/bash -e {0}\n",
            ),
            ('      BASH_ENV: ""\n', ""),
            ('      BASH_ENV: ""\n', "      BASH_ENV: /tmp/ambient-bash-env\n"),
            ('      ENV: ""\n', ""),
            ('      ENV: ""\n', "      ENV: /tmp/ambient-sh-env\n"),
            (
                "      - name: Prepare fresh NuGet restore caches\n        run: |\n",
                "      - name: Prepare fresh NuGet restore caches\n        shell: bash\n        run: |\n",
            ),
        ):
            with self.subTest(new=new):
                self.replace_codeql_job_and_reject(old, new)
    def test_rejects_nuget_cache_restore_or_build_drift(self) -> None:
        for old, new in (
            ("-${{ github.run_attempt }}-codeql-analysis/packages\n", "-shared/packages\n"),
            (" --locked-mode --no-http-cache\n", " --no-http-cache\n"),
            (" --configuration Release --no-restore --nologo\n", " --configuration Release --nologo\n"),
            ("          set -euo pipefail\n", "          set -e\n"),
        ):
            with self.subTest(new=new):
                self.replace_codeql_job_and_reject(old, new)

    def test_rejects_required_gate_codeql_omission_or_weakening(self) -> None:
        for old, new in (
            ("      - codeql-analysis\n", ""),
            ("          CODEQL_ANALYSIS_RESULT: ${{ needs.codeql-analysis.result }}\n", ""),
            (
                "          if [[ \"${CODEQL_ANALYSIS_RESULT}\" != 'success' ]]; then\n",
                "          if [[ \"${CODEQL_ANALYSIS_RESULT}\" == 'failure' ]]; then\n",
            ),
            (
                "            echo \"CodeQL security analysis must succeed; observed '${CODEQL_ANALYSIS_RESULT}'.\" >&2\n",
                "            echo \"CodeQL warning only.\"\n",
            ),
        ):
            with self.subTest(new=new):
                self.replace_and_reject(old, new)

    def test_rejects_job_runner_timeout_or_error_suppression_drift(self) -> None:
        for old, new in (
            ("    runs-on: ubuntu-24.04\n", "    runs-on: ubuntu-latest\n"),
            ("    timeout-minutes: 45\n", "    timeout-minutes: 90\n"),
            ("    steps:\n      - name: Check out source without credential persistence for CodeQL\n", "    continue-on-error: true\n    steps:\n      - name: Check out source without credential persistence for CodeQL\n"),
        ):
            with self.subTest(new=new):
                if old == "    runs-on: ubuntu-24.04\n":
                    old = "  codeql-analysis:\n    name: CodeQL security analysis\n    permissions:\n      actions: read # Read workflow metadata required by CodeQL.\n      contents: read # Check out the exact source revision only.\n      security-events: write # Upload CodeQL SARIF results only.\n    runs-on: ubuntu-24.04\n"
                    new = old.replace("ubuntu-24.04", "ubuntu-latest")
                self.replace_and_reject(old, new)

    def test_rejects_duplicate_codeql_job_or_workflow_inventory_drift(self) -> None:
        self.replace_and_reject(
            "  codeql-analysis:\n",
            contract.EXPECTED_CODEQL_JOB + "  codeql-analysis:\n",
            "duplicate job",
        )
        with tempfile.TemporaryDirectory() as raw:
            root = self.create_root(raw)
            (root / ".github/workflows/extra.yml").write_text(
                "name: extra\non: workflow_dispatch\njobs: {}\n",
                encoding="utf-8",
                newline="\n",
            )
            with self.assertRaisesRegex(contract.CodeQLContractError, "inventory drifted"):
                contract.validate(root)

    def test_rejects_noncanonical_workflow_bytes(self) -> None:
        mutations = (
            (lambda data: data.replace(b"\n", b"\r\n"), "CR bytes"),
            (lambda data: b"\xef\xbb\xbf" + data, "BOM"),
            (lambda data: data.rstrip(b"\n"), "final LF"),
            (lambda data: data + b"\x00", "NUL"),
        )
        for mutate, message in mutations:
            with self.subTest(message=message), tempfile.TemporaryDirectory() as raw:
                root = self.create_root(raw)
                path = root / self.workflow_relative
                path.write_bytes(mutate(path.read_bytes()))
                with self.assertRaisesRegex(contract.CodeQLContractError, message):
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
            with self.assertRaisesRegex(contract.CodeQLContractError, "links are forbidden"):
                contract.validate(root)


if __name__ == "__main__":
    unittest.main()
