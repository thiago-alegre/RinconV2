#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
script="$repo_root/scripts/backup-postgres.sh"
test_root="$(mktemp -d)"
trap 'rm -rf -- "$test_root"' EXIT
mock_bin="$test_root/bin"
mkdir -p "$mock_bin"

cat >"$mock_bin/pg_isready" <<'MOCK'
#!/usr/bin/env bash
exit 0
MOCK

cat >"$mock_bin/flock" <<'MOCK'
#!/usr/bin/env bash
[[ "${FAIL_FLOCK:-0}" != 1 ]]
MOCK

cat >"$mock_bin/pg_dump" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
[[ "${FAIL_PG_DUMP:-0}" != 1 ]] || exit 9
output=""
while (($#)); do
    if [[ "$1" == "--file" ]]; then output="$2"; shift 2; else shift; fi
done
printf 'synthetic custom dump\n' >"$output"
MOCK

cat >"$mock_bin/pg_restore" <<'MOCK'
#!/usr/bin/env bash
[[ "${FAIL_PG_RESTORE:-0}" != 1 ]]
MOCK

cat >"$mock_bin/rclone" <<'MOCK'
#!/usr/bin/env bash
set -euo pipefail
if [[ "${1:-}" == "--config" ]]; then shift 2; fi
command_name="$1"; shift
[[ "${FAIL_RCLONE:-0}" != 1 ]] || exit 12
case "$command_name" in
    mkdir) mkdir -p "$MOCK_REMOTE" ;;
    copyto) cp -- "$1" "$MOCK_REMOTE/${2##*/}" ;;
    lsf) stat -c %s "$MOCK_REMOTE/${1##*/}" ;;
    delete) exit 0 ;;
    *) echo "Unexpected rclone command: $command_name" >&2; exit 90 ;;
esac
MOCK
chmod +x "$mock_bin"/*

run_dir="$test_root/run"
uploads="$test_root/uploads"
remote="$test_root/remote"
mkdir -p "$run_dir" "$uploads" "$remote"
printf 'photo' >"$uploads/product.jpg"
printf 'fake config' >"$test_root/rclone.conf"

common_env=(
    PATH="$mock_bin:$PATH"
    BACKUP_DIR="$run_dir/backups"
    UPLOADS_DIR="$uploads"
    DB_NAME=rinconv2
    DB_USER=audit
    PGPASSWORD=test-only
    RCLONE_REMOTE='fake:Backups RinconV2'
    RCLONE_CONFIG="$test_root/rclone.conf"
    MOCK_REMOTE="$remote"
    RETENTION_ENABLED=false
    MIN_FREE_SPACE_MB=1
    LOCK_FILE="$run_dir/backup.lock"
    STATE_FILE="$run_dir/status.env"
)

mkdir -p "$run_dir/backups"
printf 'old backup' >"$run_dir/backups/rinconv2_20000101_000000.dump"
touch -t 200001010000 "$run_dir/backups/rinconv2_20000101_000000.dump"
env "${common_env[@]}" bash "$script" >"$run_dir/success.log"
grep -q '^STATUS=BACKUP_SUCCESS$' "$run_dir/status.env"
[[ "$(find "$run_dir/backups" -name '*.dump' | wc -l)" -eq 2 ]]
[[ "$(find "$run_dir/backups" -name '*.tar.gz' | wc -l)" -eq 1 ]]
[[ "$(find "$run_dir/backups" -name '*.manifest' | wc -l)" -eq 1 ]]
[[ "$(find "$remote" -type f | wc -l)" -eq 3 ]]
[[ -z "$(find "$run_dir/backups" -name '*.partial' -print -quit)" ]]
[[ -f "$run_dir/backups/rinconv2_20000101_000000.dump" ]]
echo 'PASS: valid local set is uploaded and verified'
echo 'PASS: dry-run retention does not remove old backups'

rm -rf "$run_dir/backups" "$remote"; mkdir -p "$remote"
if env "${common_env[@]}" FAIL_RCLONE=1 bash "$script" >"$run_dir/remote-failure.log" 2>&1; then
    echo 'FAIL: remote failure returned success' >&2; exit 1
fi
grep -q '^STATUS=BACKUP_LOCAL_SUCCESS_REMOTE_FAILED$' "$run_dir/status.env"
[[ "$(find "$run_dir/backups" -name '*.dump' | wc -l)" -eq 1 ]]
[[ "$(find "$run_dir/backups" -name '*.tar.gz' | wc -l)" -eq 1 ]]
[[ "$(find "$run_dir/backups" -name '*.manifest' | wc -l)" -eq 1 ]]
echo 'PASS: remote failure preserves the complete local set'

rm -rf "$run_dir/backups"
if env "${common_env[@]}" RCLONE_REMOTE= bash "$script" >"$run_dir/remote-config-failure.log" 2>&1; then
    echo 'FAIL: missing remote configuration returned success' >&2; exit 1
fi
grep -q '^STATUS=BACKUP_LOCAL_SUCCESS_REMOTE_FAILED$' "$run_dir/status.env"
[[ "$(find "$run_dir/backups" -name '*.dump' | wc -l)" -eq 1 ]]
[[ "$(find "$run_dir/backups" -name '*.tar.gz' | wc -l)" -eq 1 ]]
echo 'PASS: missing remote configuration still preserves a fresh local backup'

rm -rf "$run_dir/backups"; export FAIL_PG_DUMP=1
if env "${common_env[@]}" FAIL_PG_DUMP=1 bash "$script" >"$run_dir/database-failure.log" 2>&1; then
    echo 'FAIL: pg_dump failure returned success' >&2; exit 1
fi
grep -q '^STATUS=BACKUP_DATABASE_FAILED$' "$run_dir/status.env"
[[ -z "$(find "$run_dir/backups" -name '*.partial' -print -quit)" ]]
echo 'PASS: database failure is reported and partial files are removed'

if env "${common_env[@]}" FAIL_FLOCK=1 bash "$script" >"$run_dir/concurrent.log" 2>&1; then
    echo 'FAIL: concurrent execution returned success' >&2; exit 1
fi
grep -q '^STATUS=BACKUP_CONCURRENT_EXECUTION$' "$run_dir/status.env"
echo 'PASS: concurrent execution is rejected'

if BACKUP_FILE=/nonexistent UPLOADS_FILE=/nonexistent RESTORE_DB_NAME=rinconv2 \
    RESTORE_UPLOADS_DIR="$test_root/unsafe" RESTORE_CONFIRM=isolated \
    bash "$repo_root/scripts/restore-rinconv2.sh" >/dev/null 2>&1; then
    echo 'FAIL: unsafe restore target was accepted' >&2; exit 1
fi
echo 'PASS: restore helper refuses a production-like database name'

echo 'Backup script checks completed.'
