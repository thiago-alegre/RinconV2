#!/usr/bin/env bash
set -euo pipefail

ALERT_EMAIL="${ALERT_EMAIL:-}"
STATE_FILE="${STATE_FILE:-/var/lib/rinconv2/backup/status.env}"
FAILED_UNIT="${1:-rinconv2-backup.service}"

if [[ -z "$ALERT_EMAIL" ]]; then
    echo "Backup failed; ALERT_EMAIL is not configured." >&2
    exit 0
fi

if [[ ! -x /usr/sbin/sendmail ]]; then
    echo "Backup failed; /usr/sbin/sendmail is unavailable." >&2
    exit 1
fi

host="$(hostname --fqdn 2>/dev/null || hostname)"
state="status file unavailable"
[[ -r "$STATE_FILE" ]] && state="$(cat "$STATE_FILE")"
recent_log="$(journalctl -u "$FAILED_UNIT" -n 30 --no-pager -o cat 2>&1)"

/usr/sbin/sendmail -t <<MAIL
To: $ALERT_EMAIL
Subject: [RinconV2] Fallo de backup en $host
Content-Type: text/plain; charset=UTF-8

El servicio $FAILED_UNIT terminó con error en $host.

Estado:
$state

Últimos registros:
$recent_log
MAIL
