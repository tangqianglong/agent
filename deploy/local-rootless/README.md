# Rootless sandbox bootstrap source assets (not installed)

`coding-agent-sandbox.service` is a **systemd user-manager** unit for the distinct
`sandboxd` identity, not a system unit with `User=sandboxd`. Its first-stage endpoint
is private Unix-only; neither API nor Worker may use that raw socket. It does not
open port 2376, generate TLS material or replace the Worker mTLS/daemon-pin contract.
The existing API/Worker units are unchanged. No daemon or container was started by
adding these source files.

The bounded implementation order inside the existing Guest is:

1. Verify signed, version-specific daemon/rootless packages and their dependencies;
   do not install/start a rootful system Docker service or run curl-pipe-shell.
   Reuse the installed CLI. Confirm AppArmor permits the exact rootlesskit path;
   do not disable its user-namespace restriction. Verify native overlay2 works;
   no automatic storage-driver or privileged fallback is allowed.
2. Create only the dedicated non-root/non-login account and mode-0700 home
   `/var/lib/coding-agent/sandboxd`; grant no docker/API/Worker/sudo groups. Assign
   non-overlapping subuid/subgid ranges of at least 65536 each, after checking actual
   allocation. Account creation and package installation are separate from these
   source contracts and have not been performed by the verifier.
3. For the **actual allocated UID**, install administrator-owned drop-ins:
   `user@<UID>.service`: `[Service] Delegate=cpu memory pids`;
   `user-<UID>.slice`: `[Slice] CPUQuota=200%`, `MemoryMax=2G`, `MemorySwapMax=0`,
   `TasksMax=512`. These are account-wide limits: container scopes created by the
   systemd driver may be siblings of the daemon unit. A limit only on the daemon
   service does not establish the aggregate bound. Do not change all users' slices.
4. Install the reviewed unit as `/etc/systemd/user/coding-agent-sandbox.service`,
   the JSON as `/etc/coding-agent/sandbox-daemon.json`, and
   `tools/ci/check_local_rootless_cgroup.py` as
   `/opt/coding-agent/check-local-rootless-cgroup.py`, root-owned and non-writable
   by sandboxd. The checker is read-only, takes no alternate path/snapshot, rejects
   root/wrong-user/system-service execution, and requires delegated cpu/memory/pids
   plus non-writable bounded **ancestor account** controls before Docker starts.
   Do not apply `NoNewPrivileges=yes` to the daemon's mapper-helper invocation;
   the container default remains `no-new-privileges=true` in its pinned JSON.
5. Only then verify actual rootless daemon identity, private socket custody,
   cgroup-v2/systemd driver and container CPU/memory/swap/PID enforcement. Inspect
   read-denial of role secrets, mounts, UID mapping and recovery. The preflight
   does **not** execute any of these acceptance checks. User-linger/start decisions
   must respect the VM's existing no-auto-start policy and reviewed lifecycle.

`python -B -m unittest tools.ci.tests.test_local_rootless_cgroup -v` covers the
source profile and rejection boundaries with in-memory snapshots; it is not live
container evidence. No template UID, successful fixture, root controller listing
or `docker --version` result may be substituted for the real service observation.

The Docker 29 bootstrap explicitly sets `features.containerd-snapshotter=false`
to preserve the reviewed native `overlay2` backend on a fresh daemon. Neither the
new default image store nor a fallback driver is admitted implicitly. The existing
Docker 28.3.3 CLI pin is unchanged; actual client/server negotiation must be verified.

`package-pins.json` binds the first Guest bootstrap to the official signed Noble
repository metadata and exactly six executable members. This is a selective binary
installation, not a claim that docker-ce/containerd.io are dpkg-managed. Do not run
package maintainer scripts, install rootful service units, the optional setup tool,
or replace the existing CLI. Retain package notices and the administrator-owned
member manifest for inventory/upgrade verification; future patches require another
authenticated, explicitly pinned update, not an unattended unpinned download.
