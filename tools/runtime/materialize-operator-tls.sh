#!/bin/sh
set -eu

SOURCE_DIRECTORY=${OPERATOR_TLS_SOURCE_DIRECTORY:-/var/run/coding-agent/operator-server-source}
DESTINATION_DIRECTORY=${OPERATOR_TLS_DESTINATION_DIRECTORY:-/var/run/coding-agent/operator-server}
MAX_FILE_BYTES=${OPERATOR_TLS_MAX_FILE_BYTES:-1048576}
POLL_SECONDS=${OPERATOR_TLS_POLL_SECONDS:-2}
MAX_BACKOFF_SECONDS=${OPERATOR_TLS_MAX_BACKOFF_SECONDS:-30}
RETAINED_OLD_GENERATIONS=${OPERATOR_TLS_RETAINED_OLD_GENERATIONS:-2}
MATERIALIZER_UID=$(id -u) || exit 1
MATERIALIZER_GID=$(id -g) || exit 1
case "${MATERIALIZER_UID}" in
    ''|*[!0-9]*) exit 1 ;;
esac
case "${MATERIALIZER_GID}" in
    ''|*[!0-9]*) exit 1 ;;
esac
[ "${MATERIALIZER_UID}" -gt 0 ] || exit 1
EXPECTED_FILE_IDENTITY="${MATERIALIZER_UID}:${MATERIALIZER_GID}:400"
PID=$$
STAGING_PATH=

log() {
    printf '%s\n' "operator-tls-materializer: $*" >&2
}

is_lower_sha256() {
    value=$1
    [ "${#value}" -eq 64 ] || return 1
    case "${value}" in
        *[!0-9a-f]*) return 1 ;;
    esac
}

is_safe_projected_generation() {
    value=$1
    [ -n "${value}" ] || return 1
    case "${value}" in
        .|..|*/*|*\\*) return 1 ;;
        ..*) ;;
        *) return 1 ;;
    esac
}

is_safe_staging_path() {
    value=$1
    case "${value}" in
        "${DESTINATION_DIRECTORY}/generations/.staging-"*"-${PID}") return 0 ;;
        *) return 1 ;;
    esac
}

cleanup_staging() {
    if [ -n "${STAGING_PATH}" ] && is_safe_staging_path "${STAGING_PATH}"; then
        rm -rf -- "${STAGING_PATH}"
    fi
    STAGING_PATH=
}

terminate() {
    exit 0
}

trap cleanup_staging EXIT
trap terminate HUP INT TERM

validate_source_file() {
    path=$1
    [ -f "${path}" ] || return 1
    [ ! -L "${path}" ] || return 1
    size=$(wc -c < "${path}") || return 1
    [ "${size}" -gt 0 ] || return 1
    [ "${size}" -le "${MAX_FILE_BYTES}" ] || return 1
}

file_sha256() {
    output=$(sha256sum -- "$1") || return 1
    digest=${output%% *}
    is_lower_sha256 "${digest}" || return 1
    printf '%s' "${digest}"
}

verify_destination_file() {
    path=$1
    [ -f "${path}" ] || return 1
    [ ! -L "${path}" ] || return 1
    size=$(wc -c < "${path}") || return 1
    [ "${size}" -gt 0 ] || return 1
    [ "${size}" -le "${MAX_FILE_BYTES}" ] || return 1
    [ "$(stat -c '%u:%g:%a' -- "${path}")" = "${EXPECTED_FILE_IDENTITY}" ] || return 1
}

verify_materialized_file() {
    path=$1
    expected_digest=$2
    verify_destination_file "${path}" || return 1
    observed_digest=$(file_sha256 "${path}") || return 1
    [ "${observed_digest}" = "${expected_digest}" ] || return 1
}

cleanup_old_generations() {
    current=$1
    old_generations=$(
        find "${DESTINATION_DIRECTORY}/generations" \
            -mindepth 1 -maxdepth 1 -type d ! -name "${current}" \
            -printf '%T@ %f\n' \
            | sort -nr \
            | awk -v retained="${RETAINED_OLD_GENERATIONS}" 'NR > retained { print $2 }'
    ) || return 1

    for old_generation in ${old_generations}; do
        if is_lower_sha256 "${old_generation}"; then
            rm -rf -- "${DESTINATION_DIRECTORY}/generations/${old_generation}"
        else
            log "refusing to remove a noncanonical generation directory"
            return 1
        fi
    done
}

publish_once() {
    cleanup_staging
    [ -d "${SOURCE_DIRECTORY}" ] || return 1
    [ -d "${DESTINATION_DIRECTORY}" ] || return 1
    install -d -m 0700 -- "${DESTINATION_DIRECTORY}/generations" || return 1

    projected_generation=$(readlink "${SOURCE_DIRECTORY}/..data") || return 1
    is_safe_projected_generation "${projected_generation}" || return 1
    source_generation_directory="${SOURCE_DIRECTORY}/${projected_generation}"
    [ -d "${source_generation_directory}" ] || return 1
    [ ! -L "${source_generation_directory}" ] || return 1

    for name in ca.pem cert.pem key.pem; do
        validate_source_file "${source_generation_directory}/${name}" || return 1
    done

    ca_sha256=$(file_sha256 "${source_generation_directory}/ca.pem") || return 1
    cert_sha256=$(file_sha256 "${source_generation_directory}/cert.pem") || return 1
    key_sha256=$(file_sha256 "${source_generation_directory}/key.pem") || return 1
    manifest=$(printf 'ca.pem:%s\ncert.pem:%s\nkey.pem:%s\n' \
        "${ca_sha256}" "${cert_sha256}" "${key_sha256}") || return 1
    manifest_hash_output=$(printf '%s' "${manifest}" | sha256sum) || return 1
    generation=${manifest_hash_output%% *}
    is_lower_sha256 "${generation}" || return 1

    generation_directory="${DESTINATION_DIRECTORY}/generations/${generation}"
    if [ ! -d "${generation_directory}" ]; then
        STAGING_PATH="${DESTINATION_DIRECTORY}/generations/.staging-${generation}-${PID}"
        cleanup_staging
        STAGING_PATH="${DESTINATION_DIRECTORY}/generations/.staging-${generation}-${PID}"
        install -d -m 0700 -- "${STAGING_PATH}" || return 1
        for name in ca.pem cert.pem key.pem; do
            case "${name}" in
                ca.pem) expected_digest=${ca_sha256} ;;
                cert.pem) expected_digest=${cert_sha256} ;;
                key.pem) expected_digest=${key_sha256} ;;
                *) return 1 ;;
            esac
            install -m 0400 -- \
                "${source_generation_directory}/${name}" \
                "${STAGING_PATH}/${name}" || return 1
            verify_materialized_file "${STAGING_PATH}/${name}" "${expected_digest}" || return 1
        done
        printf '%s\n' "${generation}" > "${STAGING_PATH}/generation" || return 1
        chmod 0400 -- "${STAGING_PATH}/generation" || return 1
        verify_destination_file "${STAGING_PATH}/generation" || return 1
        [ "$(wc -c < "${STAGING_PATH}/generation")" -eq 65 ] || return 1
        mv -- "${STAGING_PATH}" "${generation_directory}" || return 1
        STAGING_PATH=
    else
        for name in ca.pem cert.pem key.pem; do
            case "${name}" in
                ca.pem) expected_digest=${ca_sha256} ;;
                cert.pem) expected_digest=${cert_sha256} ;;
                key.pem) expected_digest=${key_sha256} ;;
                *) return 1 ;;
            esac
            verify_materialized_file "${generation_directory}/${name}" "${expected_digest}" || return 1
        done
        verify_destination_file "${generation_directory}/generation" || return 1
        [ "$(wc -c < "${generation_directory}/generation")" -eq 65 ] || return 1
        [ "$(cat "${generation_directory}/generation")" = "${generation}" ] || return 1
    fi

    temporary_link="${DESTINATION_DIRECTORY}/.current-${PID}"
    rm -f -- "${temporary_link}" || return 1
    ln -s "generations/${generation}" "${temporary_link}" || return 1
    mv -Tf -- "${temporary_link}" "${DESTINATION_DIRECTORY}/current" || return 1
    [ "$(readlink "${DESTINATION_DIRECTORY}/current")" = "generations/${generation}" ] || return 1
    cleanup_old_generations "${generation}" || return 1
}

failure_count=0
while :; do
    if publish_once; then
        if [ "${failure_count}" -gt 0 ]; then
            log "recovered after ${failure_count} failed publication attempt(s)"
        fi
        failure_count=0
        sleep "${POLL_SECONDS}"
    else
        cleanup_staging
        failure_count=$((failure_count + 1))
        backoff=$((failure_count * POLL_SECONDS))
        if [ "${backoff}" -gt "${MAX_BACKOFF_SECONDS}" ]; then
            backoff=${MAX_BACKOFF_SECONDS}
        fi
        log "publication attempt failed; retaining the last-known-good generation and retrying in ${backoff}s"
        sleep "${backoff}"
    fi
done
