from __future__ import annotations

import os
import tempfile
import unittest
from pathlib import Path

from tools.ci import validate_repository_text_hygiene as hygiene


REPOSITORY_ROOT = Path(__file__).resolve().parents[3]


class RepositoryTextHygieneTests(unittest.TestCase):
    def validate_bytes(self, relative_path: str, content: bytes) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            path = root / relative_path
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
            hygiene.validate(root)

    def test_repository_passes(self) -> None:
        checked = hygiene.validate(REPOSITORY_ROOT)
        self.assertGreater(checked, 0)

    def test_rejects_utf8_bom(self) -> None:
        with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "UTF-8 BOM"):
            self.validate_bytes("source.cs", b"\xef\xbb\xbfclass Example {}\n")

    def test_rejects_nul(self) -> None:
        with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "NUL bytes"):
            self.validate_bytes("source.cs", b"class\x00Example {}\n")

    def test_rejects_crlf_and_lone_carriage_return(self) -> None:
        for content in (b"line one\r\nline two\n", b"line one\rline two\n"):
            with self.subTest(content=content):
                with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "LF-only"):
                    self.validate_bytes("README.md", content)

    def test_rejects_horizontal_tab(self) -> None:
        with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "horizontal-tab"):
            self.validate_bytes("README.md", b"field\tvalue\n")

    def test_rejects_other_ascii_control_bytes(self) -> None:
        for byte_value in (0x01, 0x08, 0x0B, 0x0C, 0x1B, 0x1F, 0x7F):
            with self.subTest(byte_value=byte_value):
                content = b"prefix" + bytes((byte_value,)) + b"suffix\n"
                with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "ASCII control byte"):
                    self.validate_bytes("README.md", content)

    def test_rejects_unresolved_replay_tuple_placeholder(self) -> None:
        placeholder = b"$" + b"tuple"
        with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "unresolved repository placeholder"):
            self.validate_bytes("README.md", b"Replay tuple: " + placeholder + b".\n")

    def test_allows_unrelated_shell_dollar_variables(self) -> None:
        self.validate_bytes("script.sh", b'printf "%s\n" "$HOME"\n')

    def test_rejects_invalid_utf8(self) -> None:
        with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "strict UTF-8"):
            self.validate_bytes("settings.json", b'{"invalid":"\xff"}\n')

    def test_ignored_generated_directories_do_not_participate(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            (root / "valid.py").write_text("print('valid')\n", encoding="utf-8", newline="\n")
            for directory in ("bin", "obj", "artifacts", "TestResults", "node_modules"):
                path = root / directory / "invalid.cs"
                path.parent.mkdir(parents=True)
                path.write_bytes(b"\xef\xbb\xbfinvalid\r\n\x00")

            self.assertEqual(1, hygiene.validate(root))

    def test_javascript_sources_are_scanned(self) -> None:
        for relative_path in ("app.js", "module.mjs", "contract.cjs"):
            with self.subTest(relative_path=relative_path):
                with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "LF-only"):
                    self.validate_bytes(relative_path, b"const valid = true;\r\n")

    def test_dockerfile_and_dotfile_are_scanned(self) -> None:
        for relative_path in ("Dockerfile", "Dockerfile.sandbox", ".gitattributes"):
            with self.subTest(relative_path=relative_path):
                with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "NUL bytes"):
                    self.validate_bytes(relative_path, b"valid\ninvalid\x00\n")

    def test_rejects_candidate_symlink(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            target = root / "target.bin"
            target.write_bytes(b"valid\n")
            link = root / "linked.cs"
            try:
                os.symlink(target, link)
            except (NotImplementedError, OSError) as error:
                self.skipTest(f"Symbolic links are unavailable: {error}")

            with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "symbolic link"):
                hygiene.validate(root)

    def test_rejects_symlinked_source_directory(self) -> None:
        with tempfile.TemporaryDirectory() as raw_directory:
            root = Path(raw_directory)
            target = root / "outside"
            target.mkdir()
            (target / "source.cs").write_text("valid\n", encoding="utf-8", newline="\n")
            link = root / "src"
            try:
                os.symlink(target, link, target_is_directory=True)
            except (NotImplementedError, OSError) as error:
                self.skipTest(f"Directory symbolic links are unavailable: {error}")

            with self.assertRaisesRegex(hygiene.RepositoryTextHygieneError, "symbolic links"):
                hygiene.validate(root)

    def test_missing_final_lf_is_currently_allowed(self) -> None:
        self.validate_bytes("legacy.json", b'{"legacy":true}')


if __name__ == "__main__":
    unittest.main()
