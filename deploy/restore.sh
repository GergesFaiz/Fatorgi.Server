#!/usr/bin/env bash
# Puts a backup back: ./deploy/restore.sh backups/fatorgi-<time>.dump
# Stops the API, replaces everything in the database with the backup, then starts the API again.
# Run it on the server, next to compose.prod.yaml.
set -euo pipefail
file="${1:?usage: deploy/restore.sh <backup.dump>}"
[ -f "$file" ] || { echo "no such file: $file" >&2; exit 1; }
compose=(docker compose -f compose.prod.yaml)

read -r -p "This replaces ALL data in the live database with $file. Type RESTORE to go on: " answer
[ "$answer" = "RESTORE" ] || { echo "Stopped; nothing changed."; exit 1; }

echo "Taking a backup of the database as it is now first..."
"${compose[@]}" exec -T backup bash /deploy/backup.sh

"${compose[@]}" stop api
"${compose[@]}" exec -T db pg_restore --clean --if-exists --no-owner --single-transaction \
  -U fatorgi -d fatorgi < "$file"
"${compose[@]}" start api
echo "Restored $file."
