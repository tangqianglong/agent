# Local API/Worker systemd source profile

Status: **source assets, not an installed or accepted deployment**. This is the L1
service slice of `F:/kakou/docs/DELIVERY_PLAN.md`, not a new delivery plan. Installing
these files, creating identities/namespaces, provisioning SQL/keys/VM/storage and
opening submission admission require the separately reviewed implementation scope.
Nothing in this directory performs installation, certificate operations or cleanup.

## What runs

Both units run the actual framework-dependent publish entrypoint
`/usr/bin/dotnet /opt/coding-agent/app/CodingAgent.Api.dll` from
`src/CodingAgent.Api/CodingAgent.Api.csproj` (`net10.0`). They share one read-only
release tree, not two source copies. The package must also contain the four existing
preflight tools, pinned Replay manifest and SQL schema listed in `Dockerfile`.
The units are not a package builder or a substitute for release/signature checks.

Target: a system manager with **systemd 255 or later**, Linux namespaces and cgroup
v2. Current observations of the fixed Ubuntu 24.04 VM are recorded separately in
`F:/kakou/docs/DELIVERY_PLAN.md`; source validation never implies Guest readiness.
The matching ASP.NET runtime, Git and Docker CLI must already be approved and installed. No
unit downloads software, restores packages, installs schema, or creates a VM.
The source-only check on Windows does not prove any of those prerequisites.

| Boundary | API | Worker |
| --- | --- | --- |
| Dedicated non-login user/group | `coding-agent-api` | `coding-agent-worker` |
| Precreated network namespace | `/run/netns/agent-api` | `/run/netns/agent-worker` |
| Private full production config source | `/etc/coding-agent/api/appsettings.Production.json` | `/etc/coding-agent/worker/appsettings.Production.json` |
| Approved rotating TLS directory | `/etc/coding-agent/api/tls` | `/etc/coding-agent/worker/tls` |
| Writable private state/home | `/var/lib/coding-agent/api` | `/var/lib/coding-agent/worker` |
| Writable task tree | none (explicitly masked) | `/var/lib/coding-agent/workspaces` |
| CPU / hard memory / tasks | 1 CPU / 1 GiB / 256 | 2 CPUs / 2 GiB / 512 |

Do not give either user a docker group or supplementary membership in the other
identity. `sandboxd` is a third dedicated identity; the units neither run nor
control its lifecycle. The Worker uses the application's existing TLS/pin/daemon
identity checks, **never** a raw Docker socket. Sandbox containers must not receive
controller `/etc`, `/run/credentials`, private state, SQL/model secrets or signing
keys as mounts. The service resource limits do not limit the separate Docker daemon
or prove that its delegated cpu/memory/pids controllers work.

## Configuration without secrets in Environment or argv

`LoadCredential` requires two explicit files. The immutable publish `appsettings.json`
is the default layer. Each root-owned mode-0600 private production JSON must be
assembled from the **complete** checked-in `appsettings.Production.json`, then the
approved role-specific values. It is not a partial replacement containing only a
password: missing production settings could otherwise inherit development defaults.
No private JSON, certificate or key is committed or printed. Keep the combined
credential data below systemd's 1 MiB limit. Files are private read-only snapshots;
changing the source JSON requires an approved restart, not an assumed hot reload.

The process content root is `%d`, the service's credentials directory; its assembly
base remains the immutable publish tree. Only those two JSON files are loaded there.
The API separately pins `--webroot=/opt/coding-agent/app/wwwroot`. Without this,
ASP.NET resolves public assets under the credentials content root and the console
is unavailable. Never point webroot at `%d`, the app root (which contains config),
or a writable task tree. The Worker has no static-file middleware and needs no
webroot override. This changes neither API authentication nor the production config
providers; the existing public asset tree must be included in the approved package.
There is no EnvironmentFile, shell expansion, development fallback, or secret in the
unit. Role, Production environment, one-job concurrency and shutdown bounds are
also pinned on the command line so a JSON/environment value cannot change them.
This is **not** a guarantee that arbitrarily hostile administrator-supplied
configuration is safe: use the application validators and inspect the effective
configuration without exposing secret values before acceptance.

Keep all existing Production validators. Required real inputs include separate
least-privilege SQL identities (encrypted/validated connections), scoped API/operator
credentials, signed source/deployment bindings, actual Replay/writer identities,
allowed workspace roots, immutable sandbox image/daemon/TLS pins, local-pem receipt
signing trust, provider budget/configuration and mandatory OTLP mTLS. Do not fill
expected digests with dummy values or turn features off to make startup succeed.
API must not get the Worker's receipt-signing private key or Docker client key.

Configure filesystem paths absolutely: the Worker's `Agent:WorkspaceRoot` is under
`/var/lib/coding-agent/workspaces`, with matching explicit security roots and the
same canonical path visible to the sandbox daemon. Its signing key may be under
`/etc/coding-agent/worker/signing`. TLS stays under the appropriate role's `tls`
directory with reviewed read-only access, preserving operator atomic generations,
expiry/rotation checks and the fixed operator SAN. No materializer is executed or
installed by these units. The existing signed deployment bundle is read-only under
`/opt/coding-agent/deployment-route`. User/group/ACL, TLS path and mapping acceptance
remain live work; do not solve permissions with world-writable directories.

`AgentSubmissionAdmission:Mode=Frozen` is the required **bootstrap fallback**.
With the SQL provider, the SQL row is authoritative: an already Open row is **not**
forced Frozen by this argument. First deployment must verify an explicitly Frozen
SQL state before exposing any endpoint or permitting a real task. These source
checks do not query SQL, change admission or authorize a model call.

## Fail-closed networking and lifecycle

There is no ConditionPathExists (which would skip startup) and no optional `-`
namespace prefix, PrivateNetwork substitute, JoinsNamespaceOf or host-network
fallback. A missing/invalid namespace must fail setup before ExecStart. Distinct
path strings are not proof of distinct namespace inodes: the live check must compare
both namespaces and the host. Missing mandatory credential/DNS/TLS/bundle sources
must also fail. Do not introduce overriding drop-ins to suppress these failures.

NetworkNamespacePath does not implement `ip netns exec`'s resolver-file convention;
the units explicitly bind each `/etc/netns/agent-{role}/resolv.conf` and `hosts` onto
`/etc/resolv.conf` and `/etc/hosts`. Those files, namespace lifetime, interfaces,
routes and egress rules must be provisioned and verified separately. Keep 8080/8081
(and API operator 8443) inside the distinct namespaces; do not use ASPNETCORE_URLS
to evade fixed-listener contracts. No public/LAN forwarding is created here.

`Type=exec` confirms exec succeeded, **not application readiness**. Verify the
existing liveness/readiness endpoints using the existing Host/auth/listener policy;
never use `systemctl is-active` alone as startup acceptance. Restart-on-failure is
bounded to 3 starts per 300 seconds, 10 seconds apart. SIGTERM reaches the main
process first; KillMode=mixed eventually kills remaining cgroup processes.
The pinned shutdown budget is 120s drain + 30s finalization + 65s telemetry = 215s,
with TimeoutStopSec=240s. Actual leases, cancellation, restart and telemetry flush
must still be exercised. The bounded tmpfs mounts use up to 288 MiB per role;
state/workspace disk quotas and journald total-size retention are not configured
by this profile. Rate-limited log emission is not a disk quota.

## Verification sequence

Within the existing Windows checkout (no generated fixtures/outputs needed):

```powershell
python -B tools/ci/validate_local_systemd_contract.py
python -B -m unittest tools.ci.tests.test_local_systemd_contract -v
python -B tools/ci/validate_local_systemd_install_contract.py
python -B -m unittest tools.ci.tests.test_local_systemd_install_contract -v
python -B tools/ci/validate_local_app_install_contract.py
python -B -m unittest tools.ci.tests.test_local_app_install_contract -v
```

The .NET `LocalSystemdWebRootTests` additionally reads the actual API unit argv
and exercises the Production hosting/static-file pipeline with `TestServer`, mapping
only the credential/public roots to existing repository directories. It verifies
HTML/JS/CSS byte identity and rejection of private-root JSON requests without
starting `Program`, opening a socket, creating fixtures or accessing SQL/keys.
It is framework wiring evidence, not live systemd or full Agent authentication evidence.

This strict source gate rejects missing/extra assets and unreviewed directive
changes. It intentionally is **not** a full systemd parser. It does not read secrets,
contact services, inspect the host service database or execute commands from units.
It is a local additional check, not a replacement for any mandatory CI/Gate.

After the approved Linux environment is available, stage only these two unit files
in a dedicated root-owned, non-group/world-writable directory. Transfer the reviewed
`tools/ci/verify_local_systemd_guest.sh` separately and run its single read-only,
offline entrypoint (the verifier is not installed and must not share the unit directory):

```bash
bash tools/ci/verify_local_systemd_guest.sh /absolute/root-owned/unit-staging
```

The verifier requires Ubuntu 24.04 x86_64, active SDK 10.0.400, .NET/ASP.NET
runtimes 10.0.11 and systemd 255+, binds both staged unit SHA-256 values to this
repository revision, runs actual `dotnet --info` and `systemd-analyze --recursive-errors=yes verify`, rejects
any verifier diagnostics, and requires the installed systemd 255 offline security
assessment for both units to remain at or below the reviewed 35% exposure threshold
(current guest baseline: 3.2/10 per role). It rehashes both units afterward to detect
observation drift. Its bounded JSON success receipt records versions, hashes, syntax
and security exit status and the threshold; it
does not install, enable, start, stop or query an Agent service, access credentials,
use the network or write an evidence file. The script's static contract and inclusion
in the mandatory ShellCheck gate are checked by the Windows source tests, but only a
real guest execution supplies Linux/systemd evidence. Keep effective installed
unit/drop-in evidence separate from this source-only validation.

For a first installation only, the reviewed root entrypoint below re-runs that pinned
Guest verifier and checks every systemd v255 system-unit load root. It refuses existing
units, aliases/target dependencies, and exact, dash-prefix or type-wide drop-ins that
could alter either role, then admits the two unit files with no-replacement hard links
from a private same-filesystem staging directory. It performs `daemon-reload`, then
requires both units to remain `disabled` and `inactive`; it never creates identities or
namespaces, copies application artifacts/configuration, enables, starts, stops or restarts
a service, or reads secrets:

```bash
sudo bash tools/ci/install_local_systemd_units.sh /absolute/root-owned/unit-staging /absolute/root-owned/verify_local_systemd_guest.sh
```

A failure after either no-replacement link now rolls back only unit files created by
that invocation whose regular-file, non-symlink inode identity still matches the private
staging link. If identity drift or removal/reload failure prevents that exact rollback, the
script fails closed, emits no success receipt and requires manual recovery; it never deletes
or overwrites an unknown path. Both roles remain disabled and inactive throughout admission.
The installer writes the success receipt while the rollback trap and private staging
identity links are still present. A stdout publication failure therefore enters the same
identity-bound rollback path. This protects the admitted files when publication reports a
synchronous error, but a downstream sink may already have observed a partial receipt line.
HUP, INT and TERM are converted to a failing exit while unit rollback remains armed.
Cleanup disarms EXIT/HUP/INT/TERM before unit identity-bound rollback to prevent re-entry.
It does not recover from SIGKILL, host power loss or a kernel crash.
This entrypoint has now run once on the fixed Ubuntu Guest. The retained receipts
prove only inert unit admission: both exact fragments are loaded, disabled,
inactive/dead and have no effective drop-ins, while the fixed transfer/staging
paths are absent.
Service enablement and startup have not yet been executed on the Guest.

Before application admission, a separate first-install entrypoint verifies the two
installed unit hashes and their disabled/inactive state, rejects any pre-existing
role identity or managed path, then creates only the two locked service identities and the reviewed empty directory scaffold:

```bash
sudo bash tools/ci/install_local_service_prerequisites.sh
```

It uses distinct system users/groups, leaves their StateDirectory homes absent, and
creates the fixed application parent, private role configuration roots and a
Worker-owned private workspace root. Guest system-account tools allocate the numeric
IDs; exact local-files entries must then round-trip uniquely through both name and
numeric NSS lookups, so the installer neither pins host-specific IDs nor accepts an
ambiguous collision. It does not create network namespaces, credentials, certificates
or service configuration, and it does not enable or start either service.
A failed process-level invocation rolls back only the exact identities and empty
directories created by that invocation, in reverse admission order. Before deleting,
it compares captured local passwd, shadow, primary-group and group-file state, exact
directory device/inode identity and the absence of supplementary memberships. Identity
drift, supplementary-group drift, non-empty directories or removal failure fails
closed, emits no success receipt and preserves the remainder for exact manual recovery.
HUP, INT and TERM are converted to a failing exit while prerequisite rollback remains
armed. Cleanup disarms EXIT/HUP/INT/TERM before identity-bound rollback to prevent
re-entry.
The prerequisite success receipt is synchronously written while the EXIT rollback trap remains
active; failure to publish the prerequisite receipt to stdout therefore enters the same rollback path, although
a sink may already have observed a partial line. This prerequisite-installation process-level ordering cannot
recover from SIGKILL, host power loss or a kernel crash. A successfully published
prerequisite receipt records `"rollbackOnFailure":true`; an incomplete run must not be retried
blindly.

The application publish has a separate first-install-only admission entrypoint. It
accepts only a canonical `coding-agent-local-release/v1` manifest and artifact tree
that the independently pinned native release validator accepts. The package must
contain the API assembly, dependency/runtime descriptors, immutable base and
Production settings, all four reviewed public console assets, and the complete
operator payload. The local-native tree places the four preflight assemblies
(`CodingAgent.SourceIdentityPreflight`, `CodingAgent.DeveloperSessionResultPreflight`,
`CodingAgent.DeveloperSessionCleanupPreflight`, and `CodingAgent.ReplayContractPreflight`)
and their individual `.deps.json`/`.runtimeconfig.json` descriptors in the application
root. Invoke them with `/usr/bin/dotnet /opt/coding-agent/app/<assembly>.dll`.
Unlike the container's separate tool directories, this local layout shares only
published dependency paths whose bytes are exactly identical across all five
projects; conflicting files must reject assembly, never overwrite a dependency.
It must also contain `migrations/sql-server-schema.sql`,
`replay-contract-manifests/coding-agent-worker-v1.json`, and
`operator-tools/materialize-operator-tls.sh`. These are immutable operator inputs,
not permission to run migrations, read keys, or materialize certificates. The
installer rejects every missing or empty mandatory member before creating staging;
a console/API-only publish is not a complete local installation candidate. Presence
checks do not replace dependency resolution, signature verification, the pinned
release validator, or runtime acceptance. Inputs must be root-owned, private,
regular/non-linked files under a real root-owned artifact root.
The installer copies only manifest members into a private same-filesystem directory,
seals files/directories read-only, and requires identical release receipts for the
source, staged tree and fixed `/opt/coding-agent/app` target. Final admission uses
Linux `renameat2(RENAME_NOREPLACE)`; there is no overwrite, merge, symlink-following,
replacement-capable fallback or automatic recursive cleanup. It does not create the
parent directory, users, groups, namespaces or external role configuration, read
secrets, alter systemd, or enable/start/stop/restart either role.

Run it only with a fresh current-source manifest, explicit independent pins and a
still-valid UTC validation time:

```bash
sudo /usr/bin/python3 -I -B tools/ci/install_local_app_bundle.py \
  --manifest /absolute/root-owned/release/manifest.json \
  --artifact-root /absolute/root-owned/release/artifact \
  --release-validator /absolute/root-owned/release-tools/validate_local_native_release.py \
  --expected-manifest-sha256 <lowercase-sha256> \
  --expected-source-sha <40-character-commit> \
  --expected-change-id <approved-change-id> \
  --approved-sequence <positive-sequence> \
  --approved-rollback clean-stop:0 \
  --validation-time 2026-09-23T00:00:00Z
```

The application bundle installer has not been executed on the Guest. Current
candidate source identities, complete member inventories, storage measurements and
remaining admission requirements are recorded in `F:/kakou/docs/DELIVERY_PLAN.md`.
A successful local build or tool `--help` does not admit a release. Do not substitute
a stale binary, enlarge the budget automatically, use another output root, or
interpret this source contract as application installation/readiness evidence. A
failed invocation automatically rolls back only the private staging or admitted tree
created by that invocation, after two complete no-follow scans bind every member and the
root to the original device/inode identity. Staging rollback accepts only a subset of
manifest paths with the installer-created root-owned modes; admitted rollback additionally
requires the complete manifest inventory. Any parent/root/member identity drift, rollback-tree mode drift, unsafe mode, linked or
special entry, unexpected path, removal failure or ambiguous rename result fails closed,
emits no success receipt and preserves the remainder for exact manual recovery rather than
deleting or overwriting an unknown path. After final admitted-tree verification, the
installer constructs the success receipt and synchronously writes and flushes it while
the invocation-created tree is still eligible for the same identity-bound rollback. A
stdout write or flush exception therefore enters that rollback before commit; the sink
may already have observed a partial line, so receipt bytes alone are not durable install
evidence. HUP, INT and TERM are converted to a typed installation failure from before
private staging creation through synchronous success receipt publication. On any failure,
the installer ignores those signals before identity-bound rollback to prevent re-entry, then
restores the inherited handlers before returning or failing. This process-level ordering
cannot recover from SIGKILL, host power loss or a kernel crash. A successfully published
receipt records `"rollbackOnFailure":true`;
services remain disabled/inactive throughout. The success path independently requires
the staged and admitted trees to contain exactly
the manifest-derived directory/file inventory with root:root ownership, `0555` directories,
`0444` single-link files and no linked or non-regular entries.

Before creating a staging directory, the installer calls descriptor-relative
`os.fstatvfs(parent_fd)` on the identity-checked fixed parent. It reserves each manifest
file's fragment-rounded allocation plus a fixed 64 MiB byte headroom, and one inode per
manifest file and derived directory plus 32 inode headroom. Missing, non-integer, negative
or out-of-contract counters, zero fragment size, insufficient available fragments or
insufficient available inodes fail closed before filesystem mutation. This point-in-time
admission is not a filesystem quota, runtime growth allowance, or live
capacity/readiness acceptance; space can change after inspection and the rollback contract
still applies.

Then, only in the approved test window, exercise
missing namespace/credential failure, namespace inode separation, real UID/ACL and
socket isolation, cgroup enforcement, live readiness, termination/restart and the
controlled .NET task. These commands/tests have **not** run on Windows. Do not use
another user's service, CRM resources, or a host-network fallback to obtain a pass.

Reference semantics reviewed against the upstream systemd **v255** primary source:
`man/systemd.unit.xml` (system-unit load paths, aliases and exact/dash-prefix/type-wide
drop-ins), `man/systemd.exec.xml` (NetworkNamespacePath, LoadCredential, ProtectSystem,
TemporaryFileSystem) and `man/systemd.service.xml` (Type=exec), in the
`systemd/systemd` GitHub repository. Review the actual installed version before use.

**repository/local contract passed; live production acceptance pending**

### Fail-closed first-deployment network topology policy

`deploy/local-network-topology-policy.json` freezes the minimum network shape for
the first Ubuntu Hyper-V Guest deployment before any host networking is changed.
The namespace lifecycle now binds the reviewed topology helper into its fail-closed
start, verification and removal sequence. Repository validation does not create veth
links, routes, relays, firewall rules or live acceptance evidence.
It requires per-role point-to-point admission with no default route, forwarding,
NAT, ambient proxy fallback, unrestricted DNS or inter-role routing; installation-
specific addresses must be root-owned, hash-bound, collision-checked inputs rather
than committed defaults.

The API admits only host-local public, management and TLS-pass-through operator
relays on 8080, 8081 and 8443. The Worker admits only host-local management probing
on 8081. Both roles require role-dedicated DNS, SQL and OTLP relays.
Worker model traffic must use the application's explicit CONNECT proxy contract; direct
model sockets denied, and sandboxd remains a separate mTLS/pinned-identity channel.
Every host-veth boundary is default-drop and may allow only the reviewed role ports.
The policy deliberately leaves runtime status pending until live allowed/denied
traffic, TLS identities, readiness and restart recovery are exercised.

`tools/ci/manage_local_network_topology.py` is the hash-bound runtime helper for
creating the two reviewed `/30` veth links and namespace-local default-drop nftables
rules. It accepts only a root-owned `0600` input at
`/etc/coding-agent/network-topology.json`, writes bounded state below
`/run/coding-agent-network-topology`, rejects non-RFC1918 or colliding subnets, and
proves rollback returned each namespace to loopback-only state. The lifecycle invokes
the hash-pinned helper only after exact input admission, rejects any non-canonical
receipt, and will not delete namespaces until verified topology removal succeeds.
Repository validation alone does not establish which revision is installed on a Guest;
the bounded runtime verifier must prove the exact installed inputs before any live claim.

The repository-only policy, runtime-helper and mutation checks are:

```powershell
python -B tools/ci/validate_local_network_topology_policy.py
python -B -m unittest tools.ci.tests.test_local_network_topology_policy -v
python -B -m unittest tools.ci.tests.test_manage_local_network_topology -v
```

A pass protects the design boundary only. It neither makes the current loopback-only
namespaces usable by the Agent nor proves DNS, SQL, model, OTLP, sandbox, ingress or
recovery acceptance.

### Role-dedicated SQL TCP relay source contract

`deploy/local-sql-relay-policy.json` and
`tools/ci/render_local_sql_relay_units.py` define the first bounded relay slice: one
API socket/service pair and one Worker socket/service pair using the Guest's existing
`systemd-socket-proxyd`. Each listener address is derived from that role's admitted
network-topology role host address, while the exact RFC1918 backend and proxy binary
SHA-256 come from a separate root-owned, hash-bound relay input. No secret is accepted.
No wildcard listener is rendered, the two role units use independent `DynamicUser`
identities, and the renderer fixes port 1433, backlog 64, 64 concurrent connections,
a 30-second idle exit, memory/task/CPU bounds, no capabilities and no `[Install]`
section. The first-install admission adds exact role-service dependencies and
leaves all relay units static and inactive before any runtime cycle.

The relay is TCP pass-through only. It neither terminates nor inspects SQL TLS and
does not prove SQL connectivity or TLS/server/user identity. Application connection
policy remains responsible for encrypted SQL, server-name validation and separate API,
Worker and operator database identities. The current Windows SQL instance still has
TCP disabled, so an inert source or systemd syntax pass cannot be reported as a live
1433 connection.

Repository-only validation is deterministic and does not write generated units:

```powershell
python -B tools/ci/validate_local_sql_relay_contract.py
python -B -m unittest tools.ci.tests.test_local_sql_relay_contract -v
python -B tools/ci/validate_local_sql_relay_install_contract.py
python -B -m unittest tools.ci.tests.test_local_sql_relay_install_contract -v
```

For a first installation, read and hash the already installed
`/etc/coding-agent/network-topology.json`; do not substitute the repository's test
addresses. Prepare a separate root-owned `0600`, single-link relay input bound to
those exact topology bytes and to the Guest's current reviewed proxy-binary hash.
Use the reviewed renderer to create a root-owned private directory containing exactly
the four role relay units and `sql-relay-proxyd.sha256`, then invoke:

```bash
sudo bash tools/ci/install_local_sql_relay_units.sh /absolute/root-owned/sql-relay-artifacts /absolute/root-owned/sql-relay-input.json <relay-input-sha256> <installed-topology-sha256> /absolute/root-owned/render_local_sql_relay_units.py
```

The installer hash-pins the renderer and the already installed API, Worker and
network-lifecycle units; re-renders and byte-compares all five staged artifacts;
verifies the installed proxy through its exact manifest; rejects existing relay
units, aliases, dependencies and applicable drop-ins across the systemd search
roots; and admits files only through no-replacement links. It creates one exact
role-service drop-in per role so starting that role later pulls in only its matching
relay socket. It then runs `daemon-reload` and recursive `systemd-analyze verify`,
requires all four relay units to report `UnitFileState=static`, and verifies that the
API, Worker, lifecycle, relay sockets and relay services remain inactive.
Installation does not start, stop, restart or enable any Agent or relay unit.

A failed process-level invocation rolls back the seven admitted hard links and two
role-service drop-in directories created by that invocation. Files must still share
the private staging inode; directories must retain their recorded device/inode and
be empty. It reverses admissions, removes staging and directories, then reloads
systemd only after complete removal. Drift, a non-empty directory, removal failure
or rollback reload failure fails closed, emits no receipt and preserves the
remainder. The SQL-relay success receipt is synchronously written while the EXIT
rollback trap and private staging identity links remain active; a stdout write
failure triggers rollback even though partial bytes may escape. HUP, INT and TERM
are converted to a failing exit before private render staging is created and remain
armed across the installation transaction. Both cleanup paths disarm
EXIT/HUP/INT/TERM before render or identity-bound rollback to prevent re-entry. This
SQL-relay installation process-level ordering cannot recover from SIGKILL, host
power loss or a kernel crash. A successfully published SQL-relay receipt records
`"rollbackOnFailure":true`; an incomplete run requires exact inspection.

This installation proves only immutable admission and systemd dependency/syntax
state. It does not prove that Windows SQL listens on TCP 1433, that either role can
connect, or that application SQL TLS/server/user identity succeeds.

**repository/local contract passed; live production acceptance pending**

### Restart-safe network namespace lifecycle

The API and Worker units refer to volatile `/run/netns/agent-api` and
`/run/netns/agent-worker` paths. The reviewed lifecycle closes the reboot gap
without weakening that fail-closed dependency: it installs an inert namespace
lifecycle and exact Requires dependencies without enabling or starting any
service. The lifecycle source is a oneshot unit with no `[Install]` section, ordered before both roles; when
no role needs it, systemd stops it after the dependents. Its manager verifies
root-owned hash-bound resolver/hosts and topology inputs, creates isolated
namespaces plus exactly two reviewed filtered role links with no default route,
records relayConfigured=false and egressConfigured=false, verifies distinct
namespace inodes, and removes the pair only after both dependent namespaces contain
no processes and the helper proves the topology was completely removed. The
runtime-start receipt is synchronously written while failure cleanup remains armed;
a stdout publication failure removes the topology and both invocation-created
namespaces before systemd observes start failure. A published runtime-start receipt
records `"rollbackOnFailure":true`. This runtime process-level cleanup cannot recover
from SIGKILL, host power loss or a kernel crash.

Prepare a root-owned asset directory containing exactly `network-namespaces`
(the reviewed lifecycle manager), `network-topology` (the reviewed Python helper)
and `coding-agent-network-namespaces.service`, plus a separate root-owned
configuration directory containing exactly `agent-api/{resolv.conf,hosts}`,
`agent-worker/{resolv.conf,hosts}` and `network-topology.json`. The topology input
is deployment-specific and must supply two distinct RFC1918 `/30` networks; the
repository intentionally provides no default subnets. Supply independently calculated
lowercase SHA-256 values for all five configuration files:

```bash
sudo bash tools/ci/install_local_network_namespace_lifecycle.sh /absolute/root-owned/netns-assets /absolute/root-owned/netns-config <api-resolv-sha256> <api-hosts-sha256> <worker-resolv-sha256> <worker-hosts-sha256> <topology-config-sha256>
```

The installer is first-install-only. It pins both managers, the lifecycle unit and
already installed API/Worker units, installs the topology helper as root-owned `0644`
and the topology input as root-owned `0600`, rejects alternate units/drop-ins/dependency
directories and pre-existing named namespaces, admits all five inputs through a
root-only SHA-256 manifest, uses no-replacement file links, adds only the two
`.requires` links, runs `daemon-reload` plus `systemd-analyze verify`, and then
requires all three services to remain inactive while the API and Worker remain
disabled. Those exact `.requires` links make systemd report the lifecycle as
`UnitFileState=enabled`; the installer separately requires an empty `WantedBy` and
exactly the API/Worker pair in `RequiredBy`, so no boot target is admitted. The later
reviewed SQL-relay installation adds only the two role-dedicated relay sockets to that
reverse dependency set. Runtime verification therefore admits exactly either the
pre-relay API/Worker pair or the relay-bound four-member set; a partial relay set,
duplicate or fifth member fails closed. A
failed process-level invocation rolls back only hard links, dependency symlinks and
directories created by that invocation: hard links must still share the private
staging inode, symlinks must retain the recorded link inode and exact relative target,
and directories must retain the recorded device/inode and be empty. Rollback runs in
reverse admission order and reloads systemd only after a complete identity-bound
removal. Identity drift, non-empty directories, removal failure or rollback reload
failure fails closed, emits no success receipt and preserves the remainder for exact
manual recovery. The success receipt is synchronously written while the EXIT rollback
trap and private staging identity links remain active; stdout publication failure
therefore enters the same rollback path, although a sink may already have observed a
partial line. HUP, INT and TERM are converted to a failing exit while lifecycle rollback
remains armed. Cleanup disarms EXIT/HUP/INT/TERM before lifecycle identity-bound rollback
to prevent re-entry. This network-namespace installation process-level ordering cannot
recover from SIGKILL, host power loss or a kernel crash. A successfully published
network-namespace receipt records `"rollbackOnFailure":true`; an incomplete run must
not be retried blindly.

The lifecycle manager compares created namespace identities with `/proc/self/ns/net`: its execution context remains in the host network namespace, and this avoids granting `CAP_SYS_PTRACE` merely to inspect PID 1. The independently invoked read-only verifier still compares against `/proc/1/ns/net` from the host context.

After the inert installation, the separate runtime verifier remains read-only.
`StopWhenUnneeded=yes` intentionally makes a bare lifecycle start short-lived while
both roles are inactive, so the bounded cycle creates one fixed transient validation
anchor with `Upholds=`, `RuntimeMaxSec=30s` and automatic collection. It verifies the
initial stopped state, the held pair of empty namespaces with the two exact filtered
role links, distinct namespace identities, absence of default routes, exact nftables
policy and inactive API/Worker units, then removes the anchor and verifies the
lifecycle's automatic stop plus complete topology and namespace cleanup. Between the
started-state and cleanup checks, the cycle hash-pins its sibling
`validate_local_network_topology_traffic.py` and executes ten synthetic TCP probes across
the admitted host-peer and no-route boundaries: four reviewed allows, four firewall drops
and two no-route denials. The probes bind only short-lived listeners and do not start the
API or Worker:

```bash
sudo bash tools/ci/validate_local_network_namespace_runtime_cycle.sh
```

The read-only verifier admits its started state only when the exact transient anchor
is active; stopped verification rejects any remaining `UpheldBy` relationship or
loaded anchor. The cycle never starts, stops or reconfigures the API or Worker and
never changes persistent unit files and does not start either role. The started-state
and traffic receipts prove only the admitted veth/address/nftables lifecycle plus the
synthetic allow/drop/no-route decisions on the inspected Guest. They do not prove real
DNS, SQL, model, OTLP, sandbox, ingress relay, external egress or application readiness.
During this bounded validation cycle, HUP, INT and TERM are converted to a failing exit
while EXIT cleanup remains armed; cleanup first disarms EXIT/HUP/INT/TERM to prevent
re-entry and then restores the anchor and lifecycle to inert state. The success receipt
is synchronously written while the runtime-cycle cleanup trap remains active, so a
stdout publication failure enters the same cleanup path; that receipt records
`"rollbackOnFailure":true`. This runtime-cycle process-level cleanup cannot recover
from SIGKILL, host power loss or a kernel crash.
This source contract configures only the reviewed role links and namespace-local
firewall boundary. It does not configure relays, NAT, default routes,
SQL/model connectivity or production readiness. It does not enable,
start, stop or restart the API or Worker, and it does not infer that DNS,
egress, readiness, restart recovery or a controlled .NET task works. Those
remain separate, bounded live acceptance steps after an explicit network policy
has been admitted. This remains a local source contract; live runtime acceptance is still pending.
