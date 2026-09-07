#!/usr/bin/env bash
set -Eeuo pipefail

fail() {
  printf 'Ubuntu snapshot package installation failed: %s\n' "$*" >&2
  exit 1
}

if (( $# < 4 )); then
  fail "usage: $0 SNAPSHOT BASE_SOURCES_SHA256 MANIFEST_PATH PACKAGE=VERSION [...]"
fi

snapshot="$1"
base_sources_sha256="$2"
manifest_path="$3"
shift 3
requested_specs=("$@")

if [[ ! "${snapshot}" =~ ^[0-9]{8}T[0-9]{6}Z$ ]]; then
  fail "snapshot must be a canonical UTC timestamp (YYYYMMDDTHHMMSSZ): ${snapshot}"
fi
snapshot_iso="${snapshot:0:4}-${snapshot:4:2}-${snapshot:6:2}T${snapshot:9:2}:${snapshot:11:2}:${snapshot:13:2}Z"
if [[ "$(date --utc --date="${snapshot_iso}" +'%Y%m%dT%H%M%SZ')" != "${snapshot}" ]]; then
  fail "snapshot is not a real canonical UTC timestamp: ${snapshot}"
fi
if [[ ! "${base_sources_sha256}" =~ ^[0-9a-f]{64}$ ]]; then
  fail "base ubuntu.sources SHA-256 is malformed: ${base_sources_sha256}"
fi

ubuntu_sources=/etc/apt/sources.list.d/ubuntu.sources
ubuntu_keyring=/usr/share/keyrings/ubuntu-archive-keyring.gpg
[[ -f "${ubuntu_sources}" ]] || fail "expected deb822 source file is missing: ${ubuntu_sources}"
[[ -s "${ubuntu_keyring}" ]] || fail "Ubuntu archive signing keyring is missing: ${ubuntu_keyring}"

while IFS= read -r -d '' source_file; do
  if [[ "${source_file}" != "${ubuntu_sources}" ]]; then
    fail "unexpected APT source file in digest-pinned base image: ${source_file}"
  fi
done < <(find /etc/apt/sources.list.d -maxdepth 1 -type f \( -name '*.list' -o -name '*.sources' \) -print0)

if [[ -f /etc/apt/sources.list ]] && grep --extended-regexp --quiet \
  '^[[:space:]]*(deb(-src)?[[:space:]]|Types:[[:space:]]*deb)' /etc/apt/sources.list; then
  fail "legacy /etc/apt/sources.list unexpectedly contains an active repository"
fi

actual_base_sources_sha256="$(sha256sum "${ubuntu_sources}" | awk '{print $1}')"
if [[ "${actual_base_sources_sha256}" != "${base_sources_sha256}" ]]; then
  fail "digest-pinned base image ubuntu.sources changed: ${actual_base_sources_sha256} != ${base_sources_sha256}"
fi

declare -A expected_versions=()
for spec in "${requested_specs[@]}"; do
  if [[ ! "${spec}" =~ ^([a-z0-9][a-z0-9+.-]*)=(.+)$ ]]; then
    fail "requested package must be exact PACKAGE=VERSION: ${spec}"
  fi
  package_name="${BASH_REMATCH[1]}"
  package_version="${BASH_REMATCH[2]}"
  [[ -n "${package_version}" ]] || fail "requested package version is empty: ${spec}"
  if [[ -n "${expected_versions[${package_name}]+x}" ]]; then
    fail "requested package is duplicated: ${package_name}"
  fi
  expected_versions["${package_name}"]="${package_version}"
done

snapshot_uri="https://snapshot.ubuntu.com/ubuntu/${snapshot}/"
cat > "${ubuntu_sources}" <<EOF
Types: deb
URIs: ${snapshot_uri}
Suites: noble noble-updates noble-security
Components: main
Signed-By: ${ubuntu_keyring}
EOF
chmod 0444 "${ubuntu_sources}"
rm -f /etc/apt/sources.list

cat > /etc/apt/apt.conf.d/99zz-coding-agent-snapshot <<'EOF'
Acquire::AllowInsecureRepositories "false";
Acquire::AllowDowngradeToInsecureRepositories "false";
Acquire::Check-Date "true";
Acquire::Check-Valid-Until "true";
Acquire::https::Verify-Peer "true";
Acquire::https::Verify-Host "true";
APT::Get::AllowUnauthenticated "false";
EOF
chmod 0444 /etc/apt/apt.conf.d/99zz-coding-agent-snapshot

if grep --extended-regexp --ignore-case --quiet \
  '(trusted[[:space:]]*=[[:space:]]*yes|allow-insecure[[:space:]]*=[[:space:]]*yes|check-valid-until[[:space:]]*=[[:space:]]*no)' \
  "${ubuntu_sources}"; then
  fail "rewritten source unexpectedly disables repository verification"
fi
if grep --extended-regexp --quiet \
  '(archive\.ubuntu\.com|security\.ubuntu\.com|ports\.ubuntu\.com)' \
  "${ubuntu_sources}"; then
  fail "rewritten source still references a mutable Ubuntu archive endpoint"
fi

apt_config="$(apt-config dump)"
for required_policy in \
  'Acquire::AllowInsecureRepositories "false";' \
  'Acquire::AllowDowngradeToInsecureRepositories "false";' \
  'Acquire::Check-Date "true";' \
  'Acquire::Check-Valid-Until "true";' \
  'Acquire::https::Verify-Peer "true";' \
  'Acquire::https::Verify-Host "true";' \
  'APT::Get::AllowUnauthenticated "false";'; do
  grep --fixed-strings --line-regexp --quiet "${required_policy}" <<<"${apt_config}" \
    || fail "effective APT policy is missing: ${required_policy}"
done

export DEBIAN_FRONTEND=noninteractive
apt-get update -o Acquire::Retries=3
apt-get install --yes --no-install-recommends --no-remove "${requested_specs[@]}"
apt-get check

for package_name in "${!expected_versions[@]}"; do
  actual_version="$(dpkg-query --show --showformat='${Version}' "${package_name}")"
  actual_status="$(dpkg-query --show --showformat='${db:Status-Status}' "${package_name}")"
  [[ "${actual_status}" == "installed" ]] || fail "requested package is not installed: ${package_name} (${actual_status})"
  [[ "${actual_version}" == "${expected_versions[${package_name}]}" ]] \
    || fail "requested package version drifted: ${package_name}=${actual_version}, expected ${expected_versions[${package_name}]}"
done

post_sources_sha256="$(sha256sum "${ubuntu_sources}" | awk '{print $1}')"
manifest_tmp="$(mktemp)"
trap 'rm -f -- "${manifest_tmp}"' EXIT
{
  printf 'schema\tcoding-agent-ubuntu-package-manifest/v1\n'
  printf 'snapshot\t%s\n' "${snapshot}"
  printf 'source\t%s\n' "${snapshot_uri}"
  printf 'source-sha256\t%s\n' "${post_sources_sha256}"
  printf 'signed-by\t%s\n' "${ubuntu_keyring}"
  printf 'check-valid-until\ttrue\n'
  printf 'allow-insecure\tfalse\n'
  printf 'allow-unauthenticated\tfalse\n'
  while IFS= read -r package_name; do
    package_version="$(dpkg-query --show --showformat='${Version}' "${package_name}")"
    package_architecture="$(dpkg-query --show --showformat='${Architecture}' "${package_name}")"
    printf 'requested\t%s\t%s\t%s\n' "${package_name}" "${package_version}" "${package_architecture}"
  done < <(printf '%s\n' "${!expected_versions[@]}" | LC_ALL=C sort)
  dpkg-query --show --showformat='${db:Status-Status}\t${binary:Package}\t${Version}\t${Architecture}\n' \
    | awk -F '\t' '$1 == "installed" { print "package\t" $2 "\t" $3 "\t" $4 }' \
    | LC_ALL=C sort
} > "${manifest_tmp}"
install -D -m 0444 "${manifest_tmp}" "${manifest_path}"

apt-get clean
rm -rf /var/lib/apt/lists/*
