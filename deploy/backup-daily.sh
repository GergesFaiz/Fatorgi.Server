#!/usr/bin/env bash
# The backup service: one backup at start, then one every day at BACKUP_AT (HH:MM, the container's TZ).
set -uo pipefail
here="$(dirname "$0")"
at="${BACKUP_AT:-03:00}"
bash "$here/backup.sh" || echo "backup: FAILED" >&2
while true; do
  now=$(date +%s)
  next=$(date -d "today $at" +%s)
  if [ "$next" -le "$now" ]; then next=$(date -d "tomorrow $at" +%s); fi
  sleep $((next - now))
  bash "$here/backup.sh" || echo "backup: FAILED" >&2
done
