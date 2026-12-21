#!/usr/bin/env bash
set -Eeuo pipefail

umask 077
BACKUP_DIR="${BACKUP_DIR:?Set a dedicated absolute RinconV2 backup directory}"
UPLOADS_DIR="${UPLOADS_DIR:?Set the absolute RinconV2 uploads directory}"
DB_HOST="${DB_HOST:-127.0.0.1}"
DB_PORT="${DB_PORT:-5432}"
DB_NAME="${DB_NAME:?Set the RinconV2 database name}"
DB_USER="${DB_USER:?Set the RinconV2 backup user}"
LOCAL_RETENTION_DAYS="${LOCAL_RETENTION_DAYS:-7}"
REMOTE_RETENTION_DAYS="${REMOTE_RETENTION_DAYS:-30}"
RETENTION_ENABLED="${RETENTION_ENABLED:-false}"
REMOTE_ENABLED="${REMOTE_ENABLED:-true}"
RCLONE_REMOTE="${RCLONE_REMOTE:-}"
RCLONE_CONFIG="${RCLONE_CONFIG:-}"
LOCK_FILE="${LOCK_FILE:-/run/lock/rinconv2-backup.lock}"
STATE_FILE="${STATE_FILE:-/var/lib/rinconv2/backup/status.env}"
MIN_FREE_SPACE_MB="${MIN_FREE_SPACE_MB:-128}"

started_epoch="$(date +%s)"
started_at="$(date --iso-8601=seconds)"
final_status="BACKUP_INTERNAL_FAILED"
backup_file="" uploads_file="" manifest_file=""
partials=()

log() { printf '%s [%s] %s\n' "$(date --iso-8601=seconds)" "$1" "$2"; }
is_true() { [[ "$1" == "true" ]]; }

write_state() {
    local exit_code="$1" finished_epoch finished_at duration state_tmp
    finished_epoch="$(date +%s)"; finished_at="$(date --iso-8601=seconds)"
    duration="$((finished_epoch - started_epoch))"
    mkdir -p "$(dirname "$STATE_FILE")"
    state_tmp="${STATE_FILE}.partial"
    {
        printf 'STATUS=%q\n' "$final_status"
        printf 'EXIT_CODE=%q\n' "$exit_code"
        printf 'STARTED_AT=%q\n' "$started_at"
        printf 'FINISHED_AT=%q\n' "$finished_at"
        printf 'DURATION_SECONDS=%q\n' "$duration"
        printf 'DATABASE_BACKUP=%q\n' "${backup_file##*/}"
        printf 'UPLOADS_BACKUP=%q\n' "${uploads_file##*/}"
        printf 'MANIFEST=%q\n' "${manifest_file##*/}"
    } >"$state_tmp"
    chmod 600 "$state_tmp"; mv -f "$state_tmp" "$STATE_FILE"
    log INFO "status=$final_status duration_seconds=$duration exit_code=$exit_code"
}

cleanup() {
    local exit_code="$?" partial
    for partial in "${partials[@]:-}"; do [[ -n "$partial" ]] && rm -f -- "$partial"; done
    write_state "$exit_code" || true
}
trap cleanup EXIT
fail() { final_status="$1"; log ERROR "$2"; exit 1; }
require_command() { command -v "$1" >/dev/null 2>&1 || fail BACKUP_VALIDATION_FAILED "required_command_missing=$1"; }

validate_settings() {
    [[ "$BACKUP_DIR" = /* && "$BACKUP_DIR" != / ]] || fail BACKUP_VALIDATION_FAILED "invalid_backup_directory"
    [[ "$UPLOADS_DIR" = /* && "$UPLOADS_DIR" != / && -d "$UPLOADS_DIR" ]] || fail BACKUP_UPLOADS_FAILED "invalid_uploads_directory"
    [[ "$LOCK_FILE" = /* && "$STATE_FILE" = /* ]] || fail BACKUP_VALIDATION_FAILED "lock_and_state_paths_must_be_absolute"
    [[ "$DB_NAME" =~ ^[a-zA-Z0-9_]+$ ]] || fail BACKUP_VALIDATION_FAILED "invalid_database_name"
    [[ "$LOCAL_RETENTION_DAYS" =~ ^[0-9]+$ && "$REMOTE_RETENTION_DAYS" =~ ^[0-9]+$ && "$MIN_FREE_SPACE_MB" =~ ^[0-9]+$ ]] || fail BACKUP_VALIDATION_FAILED "invalid_numeric_setting"
    [[ "$RETENTION_ENABLED" == "true" || "$RETENTION_ENABLED" == "false" ]] || fail BACKUP_VALIDATION_FAILED "invalid_retention_enabled"
    [[ "$REMOTE_ENABLED" == "true" || "$REMOTE_ENABLED" == "false" ]] || fail BACKUP_VALIDATION_FAILED "invalid_remote_enabled"
    [[ -n "${PGPASSWORD:-}" ]] || fail BACKUP_DATABASE_FAILED "database_password_missing"
}

rclone_run() {
    if [[ -n "$RCLONE_CONFIG" ]]; then rclone --config "$RCLONE_CONFIG" "$@"; else rclone "$@"; fi
}

verify_remote_file() {
    local local_file="$1" remote_file="$2" local_size remote_size
    local_size="$(stat -c %s "$local_file")"
    remote_size="$(rclone_run lsf "$remote_file" --files-only --format s 2>/dev/null | head -n 1)"
    [[ "$remote_size" == "$local_size" ]]
}

retention() {
    local find_action rclone_args
    if is_true "$RETENTION_ENABLED"; then
        find_action=(-delete); rclone_args=(); log INFO "retention_mode=active"
    else
        find_action=(-print); rclone_args=(--dry-run -v); log INFO "retention_mode=dry-run"
    fi
    find "$BACKUP_DIR" -maxdepth 1 -type f \
        \( -name "${DB_NAME}_*.dump" -o -name "${DB_NAME}_uploads_*.tar.gz" -o -name "${DB_NAME}_*.manifest" \) \
        -mtime "+$LOCAL_RETENTION_DAYS" "${find_action[@]}"
    if is_true "$REMOTE_ENABLED"; then
        rclone_run delete "$RCLONE_REMOTE" --min-age "${REMOTE_RETENTION_DAYS}d" \
            --filter "+ ${DB_NAME}_*.dump" \
            --filter "+ ${DB_NAME}_uploads_*.tar.gz" \
            --filter "+ ${DB_NAME}_*.manifest" \
            --filter '- *' "${rclone_args[@]}"
    fi
}

main() {
    local available_mb timestamp db_partial uploads_partial manifest_partial
    local db_size uploads_size db_hash uploads_hash remote_db remote_uploads remote_manifest
    for command_name in flock pg_isready pg_dump pg_restore tar sha256sum stat find df awk; do require_command "$command_name"; done
    validate_settings

    mkdir -p "$(dirname "$LOCK_FILE")"
    exec 9>"$LOCK_FILE"
    flock -n 9 || fail BACKUP_CONCURRENT_EXECUTION "another_backup_is_running"
    mkdir -p "$BACKUP_DIR" "$(dirname "$STATE_FILE")"; chmod 700 "$BACKUP_DIR"
    available_mb="$(df -Pm "$BACKUP_DIR" | awk 'NR==2 {print $4}')"
    [[ "$available_mb" =~ ^[0-9]+$ && "$available_mb" -ge "$MIN_FREE_SPACE_MB" ]] || fail BACKUP_VALIDATION_FAILED "insufficient_free_space available_mb=${available_mb:-unknown} required_mb=$MIN_FREE_SPACE_MB"
    pg_isready --host "$DB_HOST" --port "$DB_PORT" --username "$DB_USER" --dbname "$DB_NAME" >/dev/null || fail BACKUP_DATABASE_FAILED "postgresql_not_ready"

    timestamp="$(date +%Y%m%d_%H%M%S)"
    backup_file="${BACKUP_DIR}/${DB_NAME}_${timestamp}.dump"
    uploads_file="${BACKUP_DIR}/${DB_NAME}_uploads_${timestamp}.tar.gz"
    manifest_file="${BACKUP_DIR}/${DB_NAME}_${timestamp}.manifest"
    db_partial="${backup_file}.partial"; uploads_partial="${uploads_file}.partial"; manifest_partial="${manifest_file}.partial"
    partials=("$db_partial" "$uploads_partial" "$manifest_partial")

    log INFO "backup_started database=$DB_NAME"
    pg_dump --host "$DB_HOST" --port "$DB_PORT" --username "$DB_USER" --format custom --blobs \
        --no-owner --no-privileges --file "$db_partial" "$DB_NAME" || fail BACKUP_DATABASE_FAILED "pg_dump_failed"
    [[ -s "$db_partial" ]] || fail BACKUP_DATABASE_FAILED "database_backup_empty"
    tar -C "$UPLOADS_DIR" -czf "$uploads_partial" . || fail BACKUP_UPLOADS_FAILED "uploads_archive_failed"
    [[ -s "$uploads_partial" ]] || fail BACKUP_UPLOADS_FAILED "uploads_backup_empty"
    pg_restore --list "$db_partial" >/dev/null || fail BACKUP_VALIDATION_FAILED "database_validation_failed"
    tar -tzf "$uploads_partial" >/dev/null || fail BACKUP_VALIDATION_FAILED "uploads_validation_failed"

    db_size="$(stat -c %s "$db_partial")"; uploads_size="$(stat -c %s "$uploads_partial")"
    db_hash="$(sha256sum "$db_partial" | awk '{print $1}')"; uploads_hash="$(sha256sum "$uploads_partial" | awk '{print $1}')"
    {
        printf 'BACKUP_SET=%s\n' "$timestamp"
        printf 'DATABASE_FILE=%s\nDATABASE_BYTES=%s\nDATABASE_SHA256=%s\n' "${backup_file##*/}" "$db_size" "$db_hash"
        printf 'UPLOADS_FILE=%s\nUPLOADS_BYTES=%s\nUPLOADS_SHA256=%s\n' "${uploads_file##*/}" "$uploads_size" "$uploads_hash"
    } >"$manifest_partial"
    mv "$db_partial" "$backup_file"; mv "$uploads_partial" "$uploads_file"; mv "$manifest_partial" "$manifest_file"
    chmod 600 "$backup_file" "$uploads_file" "$manifest_file"; partials=()
    log INFO "local_backup_valid database_file=${backup_file##*/} database_bytes=$db_size uploads_file=${uploads_file##*/} uploads_bytes=$uploads_size"

    if is_true "$REMOTE_ENABLED"; then
        command -v rclone >/dev/null 2>&1 || fail BACKUP_LOCAL_SUCCESS_REMOTE_FAILED "required_command_missing=rclone local_files_preserved=true"
        [[ -n "$RCLONE_REMOTE" ]] || fail BACKUP_LOCAL_SUCCESS_REMOTE_FAILED "rclone_remote_missing local_files_preserved=true"
        [[ -z "$RCLONE_CONFIG" || -r "$RCLONE_CONFIG" ]] || fail BACKUP_LOCAL_SUCCESS_REMOTE_FAILED "rclone_config_unreadable local_files_preserved=true"
        remote_db="${RCLONE_REMOTE%/}/${backup_file##*/}"; remote_uploads="${RCLONE_REMOTE%/}/${uploads_file##*/}"; remote_manifest="${RCLONE_REMOTE%/}/${manifest_file##*/}"
        rclone_run mkdir "$RCLONE_REMOTE" && rclone_run copyto "$backup_file" "$remote_db" && \
            rclone_run copyto "$uploads_file" "$remote_uploads" && rclone_run copyto "$manifest_file" "$remote_manifest" || \
            fail BACKUP_LOCAL_SUCCESS_REMOTE_FAILED "remote_transfer_failed local_files_preserved=true"
        verify_remote_file "$backup_file" "$remote_db" && verify_remote_file "$uploads_file" "$remote_uploads" && \
            verify_remote_file "$manifest_file" "$remote_manifest" || \
            fail BACKUP_LOCAL_SUCCESS_REMOTE_FAILED "remote_verification_failed local_files_preserved=true"
        log INFO "remote_backup_verified remote=$RCLONE_REMOTE"
    else
        log WARN "remote_backup_disabled"
    fi
    retention || fail BACKUP_RETENTION_FAILED "retention_failed backups_preserved=true"
    final_status="BACKUP_SUCCESS"
    log INFO "backup_completed database_file=$backup_file uploads_file=$uploads_file manifest_file=$manifest_file"
}

main "$@"
