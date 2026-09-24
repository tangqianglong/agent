#!/usr/bin/env python3
"""Stage a reviewed Windows Node/helper bundle; never activate or execute it.

Only source-pinned payloads may be published. The supplied destination root,
OS/namespace, gpgv and its native dependencies must be trusted. A same-parent
no-replace rename is the commit point, not a power-loss durability guarantee.
"""
from __future__ import annotations

import argparse
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

if __package__:
    from . import validate_node_release_distribution as release
else:
    import validate_node_release_distribution as release

REJECTION = "Node helper bundle staging failed."
MANIFEST_NAME = "bundle-manifest.json"
STAGING_PREFIX = ".node-otlp-staging-"
WORKER_SHA256 = "057a49546424fbffe1b05f4f79fb531d63e112739b02edce25ab287c6df3a4e4"
SIGNATURE_SHA256 = "5a7fc9409213d5b08c232c683cae2c018b8985fecd4fdeed5c2314a1f902607b"
FILES = {
    "node.exe": (release.IMAGE_SIZE, release.IMAGE_SHA256),
    "agent-otlp-node-worker.cjs": (15161, WORKER_SHA256),
    "SHASUMS256.txt": (3171, release.MANIFEST_SHA256),
    "SHASUMS256.txt.sig": (119, SIGNATURE_SHA256),
    "nodejs-keyring.kbx": (95960, release.KEYRING_SHA256),
}
RECEIPT_PINS = {
    "schema": "coding-agent-node-release-distribution/v1",
    "status": "verified", "release": release.RELEASE, "artifact": release.ARTIFACT,
    "imageSha256": release.IMAGE_SHA256, "imageBytes": release.IMAGE_SIZE,
    "manifestSha256": release.MANIFEST_SHA256, "signatureSha256": SIGNATURE_SHA256,
    "keyringSha256": release.KEYRING_SHA256, "keyringSourceCommit": release.KEYRING_COMMIT,
    "signerFingerprint": release.SIGNER, "primaryFingerprint": release.SIGNER,
    "signatureCreatedUnix": release.SIGNATURE_TIME, "productionAccepted": False,
}


def require(condition: bool) -> None:
    if not condition:
        raise release.VerificationError(REJECTION)


def manifest_bytes() -> bytes:
    manifest = {
        "schema": "coding-agent-reviewed-node-helper-bundle/v1",
        "release": release.RELEASE, "keyringSourceCommit": release.KEYRING_COMMIT,
        "primaryFingerprint": release.SIGNER,
        "files": {name: {"bytes": size, "sha256": sha}
                  for name, (size, sha) in sorted(FILES.items())},
    }
    return (json.dumps(manifest, sort_keys=True, separators=(",", ":")) + "\n").encode("ascii")


def bundle_name() -> str:
    return "node-otlp-v1-" + hashlib.sha256(manifest_bytes()).hexdigest()


def require_fixed_ntfs(root: Path) -> None:
    # No UNC, network/removable drive, cross-volume copy fallback, or other FS
    # semantics. Existing ancestors are checked separately for reparse points.
    require(os.name == "nt" and re.fullmatch(r"[A-Za-z]:\\", root.anchor) is not None)
    from ctypes import wintypes
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    drive_type = kernel.GetDriveTypeW
    drive_type.argtypes = [wintypes.LPCWSTR]
    drive_type.restype = wintypes.UINT
    volume_info = kernel.GetVolumeInformationW
    volume_info.argtypes = [wintypes.LPCWSTR, wintypes.LPWSTR, wintypes.DWORD,
                           ctypes.POINTER(wintypes.DWORD), ctypes.POINTER(wintypes.DWORD),
                           ctypes.POINTER(wintypes.DWORD), wintypes.LPWSTR, wintypes.DWORD]
    volume_info.restype = wintypes.BOOL
    name = ctypes.create_unicode_buffer(64)
    require(drive_type(root.anchor) == 3)
    require(bool(volume_info(root.anchor, None, 0, None, None, None, name, len(name))))
    require(name.value == "NTFS")


def require_runtime_compatible_path(path: Path) -> None:
    # Match the existing candidate lease's Windows path admission before
    # returning a staged bundle that the runtime would be unable to open.
    value = str(path)
    require(not any(ord(c) < 32 or 127 <= ord(c) <= 159 or 0xD800 <= ord(c) <= 0xDFFF for c in value))
    # .NET String.Length counts UTF-16 code units, not Python code points.
    require(7 <= len(value.encode("utf-16-le")) // 2 <= 240
            and re.fullmatch(r"[A-Za-z]:\\", path.anchor) is not None)
    require(not any(c in value[3:] for c in '/:\"<>|?*'))
    for part in value[3:].split("\\"):
        require(bool(part) and part not in (".", "..") and not part.endswith((".", " ")))
        stem = part.split(".")[0].upper()
        require(stem not in {"CON", "PRN", "AUX", "NUL"})
        require(not (len(stem) == 4 and stem[:3] in {"COM", "LPT"} and stem[3] in "123456789¹²³"))


def _copy_file(source: Path, destination: Path, size: int, digest: str) -> None:
    release.checked_path(source)
    before = source.lstat()
    require(before.st_size == size)
    total = 0
    hasher = hashlib.sha256()
    with source.open("rb") as incoming, destination.open("xb") as outgoing:
        opened = os.fstat(incoming.fileno())
        require(release.cross_api_identity(opened) == release.cross_api_identity(before))
        while block := incoming.read(min(65536, size + 1 - total)):
            total += len(block)
            require(total <= size)
            outgoing.write(block)
            hasher.update(block)
        require(release.identity(opened) == release.identity(os.fstat(incoming.fileno())))
        require(total == size and hasher.hexdigest() == digest)
        outgoing.flush()
        os.fsync(outgoing.fileno())
    release.checked_path(source)
    require(release.identity(before) == release.identity(source.lstat()))


def verify_directory(directory: Path) -> None:
    # Receipt/sidecar metadata is not a trust anchor. Exact expected bytes, names
    # and payload hashes are regenerated from reviewed source constants.
    release.checked_path(directory, directory=True)
    require({p.name for p in directory.iterdir()} == set(FILES) | {MANIFEST_NAME})
    for name, (size, digest) in FILES.items():
        actual_hash, actual_size, _ = release.file_digest(directory / name, size)
        require(actual_hash == digest and actual_size == size)
    expected = manifest_bytes()
    digest, size, data = release.file_digest(directory / MANIFEST_NAME, len(expected), snapshot=True)
    require(size == len(expected) and data == expected and digest == release.digest(expected))


def _rename_no_replace(source: Path, destination: Path) -> None:
    # CPython on Windows calls MoveFileExW with flags=0 for os.rename (unlike
    # os.replace). An existing target causes failure, including a race after
    # our earlier existence check. Do not substitute replace, shutil.move or
    # a cross-volume copy-and-delete fallback.
    require(os.name == "nt" and source.parent == destination.parent)
    os.rename(source, destination)


def _publish(stage: Path, root: Path, target: Path) -> None:
    # Verify both resolved absolute targets before moving this call's own
    # staging directory. No recursive deletion or movement of caller inputs.
    release.checked_path(root, directory=True)
    release.checked_path(stage, directory=True)
    require(stage.is_absolute() and root.is_absolute() and target.is_absolute())
    require(stage.parent == root == target.parent and stage.name.startswith(STAGING_PREFIX))
    require(stage.resolve(strict=True).parent == root.resolve(strict=True))
    require(target.name == bundle_name() and not os.path.lexists(target))
    _rename_no_replace(stage, target)


def _verify_release_directory(directory: Path, *, gpgv: Path, scratch: Path) -> Path:
    verify_directory(directory)
    receipt = release.verify_distribution(
        image=directory / "node.exe", manifest=directory / "SHASUMS256.txt",
        signature=directory / "SHASUMS256.txt.sig", keyring=directory / "nodejs-keyring.kbx",
        gpgv=gpgv, scratch=scratch)
    require(isinstance(receipt, dict))
    require(all(type(receipt.get(key)) is type(value) and receipt[key] == value
                for key, value in RECEIPT_PINS.items()))
    require(isinstance(receipt.get("evidenceDirectory"), str))
    evidence = Path(receipt["evidenceDirectory"])
    require(evidence.is_absolute() and evidence.parent == scratch)
    release.checked_path(evidence, directory=True)
    # Re-read *every* member after the external verifier, not only node.exe.
    verify_directory(directory)
    return evidence


def _staging_receipt(target: Path, evidence: Path, *, publication_performed: bool) -> dict[str, object]:
    return {"schema": "coding-agent-node-helper-staging/v1", "status": "staged",
            "bundleId": bundle_name(), "publishedDirectory": str(target),
            "manifestSha256": release.digest(manifest_bytes()),
            "files": json.loads(manifest_bytes())["files"],
            "releaseEvidenceDirectory": str(evidence),
            "publicationDisposition": "published" if publication_performed else "verified-existing",
            "publicationPerformed": publication_performed, "activationPerformed": False,
            "productionAccepted": False,
            "scope": "verified same-volume Windows directory publication or exact-target recovery only; not activation, power-loss durability, runtime lease, current key lifecycle, native DLL or vulnerability acceptance"}


def stage_bundle(*, image: Path, worker: Path, manifest: Path, signature: Path,
                 keyring: Path, gpgv: Path, scratch: Path,
                 destination_root: Path) -> dict[str, object]:
    release.checked_path(destination_root, directory=True)
    require(destination_root != Path(destination_root.anchor))
    require_fixed_ntfs(destination_root)
    release.checked_path(scratch, directory=True)
    release.checked_path(gpgv)
    sources = {"node.exe": image, "agent-otlp-node-worker.cjs": worker,
               "SHASUMS256.txt": manifest, "SHASUMS256.txt.sig": signature,
               "nodejs-keyring.kbx": keyring}
    for path in sources.values():
        release.checked_path(path)
    target = destination_root / bundle_name()
    require_runtime_compatible_path(target / "node.exe")
    require(str(destination_root.resolve(strict=True)).casefold() == str(destination_root).casefold())
    if os.path.lexists(target):
        # A previous invocation may have committed the exact deterministic
        # directory and then lost its process receipt. Never overwrite it:
        # re-run the complete verifier and return a recovery-specific receipt.
        evidence = _verify_release_directory(target, gpgv=gpgv, scratch=scratch)
        return _staging_receipt(target, evidence, publication_performed=False)
    stage = Path(tempfile.mkdtemp(prefix=STAGING_PREFIX, dir=destination_root))
    require(stage.resolve(strict=True).parent == destination_root.resolve(strict=True))
    # On failure retain only this owned incomplete directory for inspection;
    # never remove/overwrite an existing target or attempt automatic rollback.
    for name, source in sources.items():
        _copy_file(source, stage / name, *FILES[name])
    with (stage / MANIFEST_NAME).open("xb") as output:
        output.write(manifest_bytes())
        output.flush()
        os.fsync(output.fileno())
    evidence = _verify_release_directory(stage, gpgv=gpgv, scratch=scratch)
    _publish(stage, destination_root, target)
    verify_directory(target)
    return _staging_receipt(target, evidence, publication_performed=True)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("image", "worker", "manifest", "signature", "keyring", "gpgv", "scratch", "destination-root"):
        parser.add_argument("--" + name, required=True, type=Path)
    arguments = parser.parse_args(argv)
    try:
        receipt = stage_bundle(**vars(arguments))
    except (release.VerificationError, OSError, ValueError, KeyError, subprocess.SubprocessError):
        print(REJECTION, file=sys.stderr)
        return 1
    print(json.dumps(receipt, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
