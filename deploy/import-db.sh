#!/usr/bin/env bash
# Replaces the server database with a dump made by deploy/export-db.ps1.
# Run from the repository root: sudo bash deploy/import-db.sh db-export
set -euo pipefail

cd "$(dirname "$0")/.."
dir="${1:-db-export}"
dump="$dir/TradingProject.dump"
secrets="$dir/secrets.env"
compose="docker compose -f docker-compose.prod.yml"

[ -f "$dump" ] || { echo "Not found: $dump"; exit 1; }
[ -f .env ] || { echo ".env is missing. Run: sudo bash deploy/start.sh"; exit 1; }

if [ -f "$secrets" ]; then
    while IFS= read -r line || [ -n "$line" ]; do
        line="${line%$'\r'}"
        [ -n "$line" ] || continue
        key="${line%%=*}"
        value="${line#*=}"
        sed -i "/^${key}=/d" .env
        printf '%s=%s\n' "$key" "$value" >> .env
        echo "Set $key from the export."
    done < "$secrets"
    rm -f "$secrets"
fi

set -a; . ./.env; set +a
db="${POSTGRES_DB:-TradingProject}"
user="${POSTGRES_USER:-admin}"

echo "Stopping the API so nothing writes during the restore..."
$compose stop web api 2>/dev/null || true
$compose up -d postgres
until $compose exec -T postgres pg_isready -U "$user" -d postgres >/dev/null 2>&1; do sleep 2; done

echo "Recreating database $db..."
$compose exec -T postgres psql -U "$user" -d postgres -v ON_ERROR_STOP=1 \
    -c "DROP DATABASE IF EXISTS \"$db\" WITH (FORCE);" \
    -c "CREATE DATABASE \"$db\" OWNER \"$user\";"

echo "Restoring $dump..."
$compose exec -T postgres pg_restore -U "$user" -d "$db" --no-owner --no-acl --single-transaction --exit-on-error < "$dump"

echo "Restore finished. Starting the app; newer migrations are applied on start."
bash deploy/start.sh
