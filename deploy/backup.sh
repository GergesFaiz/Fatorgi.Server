#!/usr/bin/env bash
# One backup of the database: BACKUP_DIR/fatorgi-<time>.dump (pg_dump custom format), then deletes
# backups older than KEEP_DAYS days. Reads the PG* variables (PGHOST, PGDATABASE, PGUSER, PGPASSWORD).
set -euo pipefail
dir="${BACKUP_DIR:?BACKUP_DIR is not set}"
keep="${KEEP_DAYS:-14}"
mkdir -p "$dir"
name="fatorgi-$(date +%Y%m%d-%H%M%S).dump"
# Written under a temporary name, so a dump cut short never looks like a good one.
pg_dump --format=custom --no-owner --file="$dir/$name.part"
pg_restore --list "$dir/$name.part" > /dev/null
mv "$dir/$name.part" "$dir/$name"
find "$dir" -maxdepth 1 -name 'fatorgi-*.dump' -mtime "+$keep" -delete
find "$dir" -maxdepth 1 -name 'fatorgi-*.dump.part' -mmin +600 -delete
echo "backup: $dir/$name ($(du -h "$dir/$name" | cut -f1))"
