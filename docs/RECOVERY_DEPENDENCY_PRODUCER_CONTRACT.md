# Recovery dependency producer contract

Updated: 2026-09-07 (round471).

## One exact production graph, not a platform allowlist

The isolated recovery publish step in `.github/workflows/production-ci.yml` runs
on `ubuntu-24.04`. It uses the commit-pinned `actions/setup-dotnet` action and the
strict SDK identity in `global.json` (10.0.400, roll-forward disabled). This is a
hosted Linux SDK installation, not an SDK-container publish step. The production
operator remains Docker-only; the Host operator path is trusted local development/
dry-run, not permission to publish Windows-built recovery artifacts for production.

The previous reviewed fixture was byte-structure equivalent to our actual Windows
SDK output. Hosted run **34112459707**, commit
`df0bac01a6637863c12a11205a204de495c8495a`, validation job **101711565893**, rejected
its actual Linux output. The round470 safe diagnostic established:

- 22 of 24 library node fingerprints and 40 of 44 asset fingerprints matched.
- Exactly four **present** `fileVersion` fields differed; no field was absent.
- Replacing only the four scalars below reconstructs the exact hosted canonical
  target-graph digest. No dependency edge, package version, asset path, RID,
  assembly version, file inventory or package-content hash is changed.

| Runtime asset | Historical Windows value | Reviewed Linux value |
| --- | --- | --- |
| `runtimes/win-arm64/native/Microsoft.Data.SqlClient.SNI.dll` | `6.2.0.0` | `0.0.0.0` |
| `runtimes/win-x64/native/Microsoft.Data.SqlClient.SNI.dll` | `6.2.0.0` | `0.0.0.0` |
| `runtimes/win-x86/native/Microsoft.Data.SqlClient.SNI.dll` | `6.2.0.0` | `0.0.0.0` |
| `runtimes/win/lib/net9.0/System.Diagnostics.EventLog.Messages.dll` | `0.0.0.0` | `9.0.1326.6317` |

The single reviewed graph SHA256 is now
`4b921a41153ea123e728d1bbcde3dae3fa306cec0d2b1e82bc1160df5fd780b1`.
The historical Windows graph
`0aaaa5d652bd8cee68ee5c6398f23ea940b18f356f87b1c9597d25da84f05505`
is **not** an accepted fallback. The library metadata SHA256 remains
`4c3705b72c1941c85959d180fe893532f07499cf7f10b468210b3994c3d638b4`.

The raw hosted deps manifest was not retained by that failed job. This review
uses an exact full-graph digest reconstruction, not a claim that the raw manifest
was downloaded. Digest equality does not prove producer origin or binary contents;
existing package locks, publisher attestation and protected publication gates
remain independently required. Future SDK/dependency changes require a new review.

## Upstream explanation and limits

The installed SDK's build commit resolves in the official dotnet/dotnet VMR.
Its [DependencyContextBuilder](https://github.com/dotnet/dotnet/blob/14fbf8d5271c98133561eb55185fdb05b286f578/src/sdk/src/Tasks/Microsoft.NET.Build.Tasks/DependencyContextBuilder.cs)
obtains runtime-file versions through `FileUtilities.GetFileVersion`.
The inspected official SDK [FileUtilities implementation](https://github.com/dotnet/sdk/blob/main/src/Tasks/Common/FileUtilities.cs)
constructs the version from `FileVersionInfo` numeric components. That latter
reference is main-branch explanatory source, not proof of the exact installed SDK.

The .NET 10.0.0 [Unix implementation](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Diagnostics.FileVersionInfo/src/System/Diagnostics/FileVersionInfo.Unix.cs)
reads managed assembly metadata; native Win32 version resources are not parsed.
The [Windows implementation](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Diagnostics.FileVersionInfo/src/System/Diagnostics/FileVersionInfo.Windows.cs)
uses Win32 version resources. Thus platform-specific metadata for native/resource
assemblies is consistent with this mechanism. These runtime sources explain the
mechanism but are **not** exact-source attestation for the installed 10.0.11 runtime
or proof of every upstream build transformation. No native-loading workaround,
SDK downgrade, global tool installation or metadata normalization is introduced.

## Fail-closed invariants and regression scope

Only four fixture values and the one reviewed target digest change admission.
Every existing graph-shape, identity/type/content-hash closure, edge/reachability,
asset mapping, collision and metadata digest check remains in force. There is no
host-OS switch, second accepted digest, omitted-field tolerance or skip. A Windows
local build deliberately cannot substitute for this production producer profile.
The validator does not rewrite any input to make it fit the expected profile.

The new regression suite covers the exact hosted hash, historical reconstruction,
unchanged 24-library metadata closure, Linux admission, historical Windows rejection,
all 14 mixed profiles, every changed field's deletion, unknown versions, assembly
metadata drift, unrelated-asset drift and JSON key reordering. Rejections leave
input hashes unchanged and create no success report. Report schema and all fields
except the actual manifest hash and its six-byte size increase are checked against
the previous full canonical report digest. Existing bounded diagnostics remain.

Local synthetic tests are not a real Linux publish or production acceptance. The
next hosted source-branch run must execute the actual publish and validator. No
workflow command, lockfile, audit, release/signing condition or Replay tuple changes.
See REPOSITORY_STATUS.md for current verification and remaining failures.

**repository/local contract NOT passed; live production acceptance pending**
