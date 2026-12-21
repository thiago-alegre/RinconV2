#!/usr/bin/env bash
set -Eeuo pipefail
umask 077

BACKUP_FILE="${BACKUP_FILE:?Set the dump file to test}"
UPLOADS_FILE="${UPLOADS_FILE:?Set the uploads archive to test}"
RESTORE_DB_NAME="${RESTORE_DB_NAME:?Set an isolated restore database ending in _restore_test}"
RESTORE_UPLOADS_DIR="${RESTORE_UPLOADS_DIR:?Set a new isolated directory for restored uploads}"
DB_HOST="${DB_HOST:-127.0.0.1}"
DB_PORT="${DB_PORT:-5432}"
DB_ADMIN_USER="${DB_ADMIN_USER:-postgres}"
RESTORE_CONFIRM="${RESTORE_CONFIRM:-}"

[[ "$RESTORE_CONFIRM" == "isolated" ]] || { echo "Set RESTORE_CONFIRM=isolated" >&2; exit 1; }
[[ "$RESTORE_DB_NAME" =~ ^[a-zA-Z0-9_]+_restore_test$ ]] || { echo "Unsafe restore database name" >&2; exit 1; }
[[ "$RESTORE_UPLOADS_DIR" = /* && "$RESTORE_UPLOADS_DIR" != / && ! -e "$RESTORE_UPLOADS_DIR" ]] || { echo "Restore uploads directory must be a new absolute path" >&2; exit 1; }
[[ -s "$BACKUP_FILE" && -s "$UPLOADS_FILE" ]] || { echo "Backup files missing or empty" >&2; exit 1; }

pg_restore --list "$BACKUP_FILE" >/dev/null
tar -tzf "$UPLOADS_FILE" >/dev/null
if psql --host "$DB_HOST" --port "$DB_PORT" --username "$DB_ADMIN_USER" --dbname postgres \
    --tuples-only --no-align --command "SELECT 1 FROM pg_database WHERE datname = '$RESTORE_DB_NAME'" | grep -q 1; then
    echo "Restore database already exists; refusing to overwrite it" >&2; exit 1
fi
createdb --host "$DB_HOST" --port "$DB_PORT" --username "$DB_ADMIN_USER" "$RESTORE_DB_NAME"
mkdir -p "$RESTORE_UPLOADS_DIR"; chmod 700 "$RESTORE_UPLOADS_DIR"
pg_restore --host "$DB_HOST" --port "$DB_PORT" --username "$DB_ADMIN_USER" \
    --dbname "$RESTORE_DB_NAME" --no-owner --no-privileges "$BACKUP_FILE"
tar -C "$RESTORE_UPLOADS_DIR" -xzf "$UPLOADS_FILE"
printf 'Restore test completed. Database=%s Uploads=%s\n' "$RESTORE_DB_NAME" "$RESTORE_UPLOADS_DIR"
printf 'Validate the restored data, then remove the isolated database and directory manually.\n'
