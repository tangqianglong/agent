#!/usr/bin/env python3
"""Offline admission of the reviewed Node Windows image, not installation.

Trust anchors are reviewed source constants. The caller supplies a trusted gpgv
executable and private scratch directory. No key discovery, user keyring, network,
executable launch, deployment, or current revocation/vulnerability claim is made.
"""
from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile

if __package__:
    from .bounded_verifier_process import run_bounded
else:
    from bounded_verifier_process import run_bounded
import time

RELEASE = "v24.20.0"
ARTIFACT = "win-x64/node.exe"
IMAGE_SIZE = 93381448
IMAGE_SHA256 = "5c976096e04e5c2c1f091938926234cc9fbebfe9787ddd149351b3b0ecc707b5"
MANIFEST_SHA256 = "c614a913a302d35d1c3a1348d07d84c52e28dceb0b97fd91e4ade05906ca2bd7"
KEYRING_SHA256 = "2733c3959ac2843194801dd7a17162439a996a1471e007624c27f2dda30206a6"
KEYRING_COMMIT = "5b7f55f4a7e35d1176d27a6b81b0c3c3b794216b"
SIGNER = "5BE8A3F6C8A5C01D106C0AD820B1A390B168D356"
SIGNATURE_TIME = 1787754336
MAX_METADATA = 256 * 1024
MAX_SIGNATURE = 16 * 1024
MAX_STATUS = 32 * 1024
TIMEOUT_SECONDS = 30
REJECTION = "Node release distribution verification failed."


class VerificationError(RuntimeError):
    pass


def require(condition: bool) -> None:
    if not condition:
        raise VerificationError(REJECTION)


def digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def checked_path(path: Path, *, directory: bool = False) -> Path:
    # Admission-time no-follow checks, not a lease against hostile namespace
    # mutation. Packaging must run in a private trusted workspace; the runtime
    # candidate's handle lease remains necessary at eventual launch.
    require(path.is_absolute() and ".." not in path.parts)
    for current in (path, *path.parents):
        require(not current.is_symlink() and not current.is_junction())
        require(not (getattr(current.lstat(), "st_file_attributes", 0) & 0x400))
    info = path.lstat()
    require(stat.S_ISDIR(info.st_mode) if directory else stat.S_ISREG(info.st_mode))
    if not directory:
        require(info.st_nlink == 1)
    return path


def identity(info: os.stat_result) -> tuple[int, ...]:
    return (info.st_dev, info.st_ino, info.st_mode, info.st_nlink,
            info.st_size, info.st_mtime_ns, info.st_ctime_ns)


def cross_api_identity(info: os.stat_result) -> tuple[int, ...]:
    if sys.platform != "win32":
        return identity(info)
    # Windows path stat synthesizes executable bits from .exe/.cmd/etc.; fd
    # stat has no filename. Both full observations are still checked separately.
    dev, inode, mode, links, size, modified, _changed = identity(info)
    return (dev, inode, mode & ~0o111, links, size, modified)


def file_digest(path: Path, maximum: int, *, snapshot: bool = False) -> tuple[str, int, bytes]:
    checked_path(path)
    before = path.lstat()
    require(0 < before.st_size <= maximum)
    h = hashlib.sha256()
    chunks = []
    size = 0
    with path.open("rb") as source:
        # Python 3.12.10 Windows lstat uses creation time as ctime, while
        # fstat can use change time. Compare common identity across APIs, and
        # retain each API's complete time-inclusive before/after observation.
        opened = os.fstat(source.fileno())
        require(cross_api_identity(before) == cross_api_identity(opened))
        while chunk := source.read(min(65536, maximum + 1 - size)):
            size += len(chunk)
            require(size <= maximum)
            h.update(chunk)
            if snapshot:
                chunks.append(chunk)
        require(identity(opened) == identity(os.fstat(source.fileno())))
    checked_path(path)
    require(size == before.st_size and identity(before) == identity(path.lstat()))
    return h.hexdigest(), size, b"".join(chunks)


def parse_manifest(data: bytes) -> dict[str, str]:
    require(0 < len(data) <= MAX_METADATA and data.endswith(b"\n"))
    try:
        text = data.decode("ascii")
    except UnicodeError:
        raise VerificationError(REJECTION) from None
    entries: dict[str, str] = {}
    folded: set[str] = set()
    for line in text.split("\n")[:-1]:
        match = re.fullmatch(r"([0-9a-f]{64})  ([A-Za-z0-9][A-Za-z0-9._/-]{0,159})", line)
        require(match is not None)
        checksum, name = match.groups()
        parts = name.split("/")
        require(all(p and p not in (".", "..") and not p.endswith(".") for p in parts))
        require(name.casefold() not in folded)
        entries[name] = checksum
        folded.add(name.casefold())
    require(entries.get(ARTIFACT) == IMAGE_SHA256)
    return entries


def signature_status(data: bytes, returncode: int, *, now: float | None = None) -> dict[str, object]:
    require(returncode == 0 and 0 < len(data) <= MAX_STATUS and data.endswith(b"\n"))
    require(not any((value < 32 and value not in (10, 13)) or value == 127 for value in data))
    try:
        require(b"\r" not in data.replace(b"\r\n", b"\n"))
        text = data.decode("utf-8")
    except UnicodeError:
        raise VerificationError(REJECTION) from None
    lines = text.splitlines()
    require(all(line.startswith("[GNUPG:] ") for line in lines))
    records = [line[9:].split(" ") for line in lines]
    allowed = {"NEWSIG", "KEY_CONSIDERED", "SIG_ID", "GOODSIG", "VALIDSIG"}
    require(all(r and r[0] in allowed for r in records))
    kinds = [r[0] for r in records]
    require(kinds.count("NEWSIG") == kinds.count("GOODSIG") == kinds.count("VALIDSIG") == 1)
    require(records[0] == ["NEWSIG"] and kinds[-1] == "VALIDSIG" and
            kinds.index("GOODSIG") < kinds.index("VALIDSIG"))
    good = next(r for r in records if r[0] == "GOODSIG")
    require(len(good) >= 3 and good[1] in (SIGNER, SIGNER[-16:]))
    valid = next(r[1:] for r in records if r[0] == "VALIDSIG")
    require(len(valid) == 10)
    signer, date, created, expiry, version, reserved, algorithm, hash_algorithm, signature_class, primary = valid
    require(signer == primary == SIGNER)
    require(created == str(SIGNATURE_TIME) and date == "2026-08-26")
    require(version == "4" and reserved == "0" and algorithm == "22" and
            hash_algorithm in ("8", "9", "10", "11") and signature_class == "00")
    require(re.fullmatch(r"0|[1-9][0-9]{0,11}", expiry) is not None)
    clock = time.time() if now is None else now
    require(SIGNATURE_TIME <= clock and (expiry == "0" or int(expiry) > clock))
    for record in records:
        if record[0] == "KEY_CONSIDERED":
            require(record == ["KEY_CONSIDERED", SIGNER, "0"])
    return {"signerFingerprint": signer, "primaryFingerprint": primary,
            "signatureCreatedUnix": SIGNATURE_TIME, "digestAlgorithm": int(hash_algorithm)}


def run_gpgv(executable: Path, work: Path) -> subprocess.CompletedProcess[bytes]:
    # Relative input names avoid MSYS gpgv treating a Windows drive letter as a
    # key-resource URL. This directory contains only verified local snapshots.
    command = [str(executable), "--homedir", ".", "--keyring", "./keyring.kbx",
               "--status-fd", "1", "--", "release.sig", "SHASUMS256.txt"]
    env = {key: value for key, value in os.environ.items()
           if key.upper() in {"SYSTEMROOT", "WINDIR"}}
    env.update({"GNUPGHOME": str(work), "TEMP": str(work), "TMP": str(work),
                "LANG": "C", "LC_ALL": "C"})
    # Bound bytes during collection, not only after communicate() has buffered
    # everything. Retain the existing per-pipe 32 KiB cap and 30-second deadline.
    # This trusted verifier boundary does not admit tools or contain descendants.
    return run_bounded(command, cwd=work, env=env,
                       maximum=MAX_STATUS, timeout=TIMEOUT_SECONDS)


def verify_distribution(*, image: Path, manifest: Path, signature: Path,
                        keyring: Path, gpgv: Path, scratch: Path) -> dict[str, object]:
    checked_path(scratch, directory=True)
    checked_path(gpgv)
    gpg_before = file_digest(gpgv, 64 * 1024 * 1024)[:2]
    manifest_hash, _, manifest_bytes = file_digest(manifest, MAX_METADATA, snapshot=True)
    signature_hash, _, signature_bytes = file_digest(signature, MAX_SIGNATURE, snapshot=True)
    keyring_hash, _, keyring_bytes = file_digest(keyring, MAX_METADATA, snapshot=True)
    require(keyring_hash == KEYRING_SHA256)
    work = Path(tempfile.mkdtemp(prefix="node-release-", dir=scratch))
    require(work.resolve().parent == scratch.resolve())
    for name, content in (("SHASUMS256.txt", manifest_bytes), ("release.sig", signature_bytes),
                          ("keyring.kbx", keyring_bytes)):
        with (work / name).open("xb") as stream:
            stream.write(content)
    result = run_gpgv(gpgv, work)
    require(len(result.stdout) <= MAX_STATUS and len(result.stderr) <= MAX_STATUS)
    # Keep original diagnostics inside the private evidence directory only; never
    # echo untrusted signer names/paths into a successful machine-readable receipt.
    (work / "gpgv-status.txt").write_bytes(result.stdout)
    (work / "gpgv-stderr.txt").write_bytes(result.stderr)
    status = signature_status(result.stdout, result.returncode)
    require(file_digest(gpgv, 64 * 1024 * 1024)[:2] == gpg_before)
    for name, content in (("SHASUMS256.txt", manifest_bytes), ("release.sig", signature_bytes),
                          ("keyring.kbx", keyring_bytes)):
        require(file_digest(work / name, MAX_METADATA, snapshot=True)[2] == content)
    require(manifest_hash == MANIFEST_SHA256)
    entries = parse_manifest(manifest_bytes)
    image_hash, image_size, _ = file_digest(image, IMAGE_SIZE)
    require(image_size == IMAGE_SIZE and image_hash == entries[ARTIFACT] == IMAGE_SHA256)
    return {"schema": "coding-agent-node-release-distribution/v1", "status": "verified",
            "release": RELEASE, "artifact": ARTIFACT, "imageSha256": image_hash,
            "imageBytes": image_size, "manifestSha256": manifest_hash,
            "signatureSha256": signature_hash, "keyringSha256": keyring_hash,
            "keyringSourceCommit": KEYRING_COMMIT, "gpgvSha256": gpg_before[0],
            **status, "verifiedAtUtc": dt.datetime.now(dt.timezone.utc).isoformat(),
            "evidenceDirectory": str(work), "productionAccepted": False,
            "scope": "offline signed release identity only; not install, launch, current revocation, native DLL or vulnerability acceptance"}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("image", "manifest", "signature", "keyring", "gpgv", "scratch"):
        parser.add_argument("--" + name, required=True, type=Path)
    args = parser.parse_args(argv)
    try:
        receipt = verify_distribution(**vars(args))
    except (VerificationError, OSError, ValueError, subprocess.SubprocessError):
        print(REJECTION, file=sys.stderr)
        return 1
    print(json.dumps(receipt, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
