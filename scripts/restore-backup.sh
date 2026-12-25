#!/usr/bin/env bash
# Scripted restore (design §5.2). The authoritative recovery path for a broken
# bot or database; !restorebackup covers a healthy bot.
#
# Usage: scripts/restore-backup.sh <dump-file>
# Copy a dump out of the volume first if needed:
#   docker compose cp backup:/backups/hambotv2-20260101-030000.dump ./dump.dump
#
# Steps: validate the dump, take the restore lock, take a safety dump of the live
# database, stop the bot, recreate the database, restore, start the stack, verify
# the startup lines (same check as scripts/deploy.sh).
#
# A failure after the drop puts the safety dump back and starts the stack again.
# The safety dump is deleted on success. If even that fails, it is kept and its
# path is printed.

set -euo pipefail

if [ $# -ne 1 ]; then
    echo "Usage: $0 <dump-file>" >&2
    exit 1
fi

dump_file="$1"

cd "$(dirname "$0")/.."

if [ ! -f "$dump_file" ]; then
    echo "==> ERROR: dump file '$dump_file' not found." >&2
    exit 1
fi

# The shared restore lock on the backups volume (design §5.2). mkdir is atomic,
# so one restore holds it at a time. A lock left by a crashed restore is stale;
# the failure message says how to clear it.
LOCK_PATH="/backups/.restore-lock"

fail() {
    echo "==> Restore FAILED: $1" >&2
    echo "==> Last 100 bot log lines:" >&2
    docker compose logs --tail 100 bot >&2 || true
    exit 1
}

restore_succeeded=false
safety_restored=false
lock_held=false
safety_dir=""
safety_dump=""

release_lock() {
    if [ "$lock_held" = true ]; then
        docker compose exec -T backup rmdir "$LOCK_PATH" 2>/dev/null || true
        lock_held=false
    fi
}

# Drop and recreate. Used for the restore and for putting the safety dump back.
recreate_database() {
    docker compose exec -T db psql -U "$db_user" -d postgres -v ON_ERROR_STOP=1 \
        -v dbname="$db_name" -v dbowner="$db_user" <<SQL
SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = :'dbname' AND pid <> pg_backend_pid();
DROP DATABASE IF EXISTS :"dbname";
CREATE DATABASE :"dbname" OWNER :"dbowner";
SQL
}

cleanup() {
    rc=$?
    trap - EXIT
    set +e
    if [ "$restore_succeeded" != true ] && [ "$safety_restored" != true ] && [ -n "$safety_dump" ] && [ -f "$safety_dump" ]; then
        echo "==> Restore failed — putting the pre-restore safety dump back..." >&2
        if recreate_database && docker compose exec -T db pg_restore -U "$db_user" --dbname "$db_name" < "$safety_dump"; then
            safety_restored=true
            echo "==> Safety dump restored: the database is back to its pre-restore state; starting the stack." >&2
            docker compose up -d --no-build || true
        else
            echo "==> CRITICAL: the safety dump could not be restored either. It is kept at: $safety_dump" >&2
        fi
    fi
    if [ "$restore_succeeded" = true ] || [ "$safety_restored" = true ]; then
        [ -n "$safety_dir" ] && rm -rf "$safety_dir"
    elif [ -n "$safety_dump" ] && [ -f "$safety_dump" ]; then
        echo "==> Safety dump kept at: $safety_dump" >&2
    fi
    release_lock
    exit "$rc"
}
trap cleanup EXIT

echo "==> Validating the dump's restore catalog..."
if ! docker compose exec -T db pg_restore --list < "$dump_file" > /dev/null; then
    fail "the dump file is not a readable pg_dump custom-format archive"
fi

db_user="$(docker compose exec -T db printenv POSTGRES_USER)"
db_name="$(docker compose exec -T db printenv POSTGRES_DB)"

echo "==> Taking the shared restore lock (the backup sidecar idles while it is held)..."
docker compose up -d backup > /dev/null
if ! docker compose exec -T backup mkdir "$LOCK_PATH" 2>/dev/null; then
    fail "could not acquire the restore lock — another restore may be in progress. If none is, clear the stale lock with: docker compose exec backup rmdir $LOCK_PATH"
fi
lock_held=true

echo "==> Taking a safety dump of the live database '$db_name'..."
safety_dir="$(mktemp -d)"
safety_dump="$safety_dir/pre-restore-$(date -u +%Y%m%d-%H%M%S).dump"
if ! docker compose exec -T db pg_dump -U "$db_user" --format=custom --dbname "$db_name" > "$safety_dump"; then
    fail "could not take a safety dump of the live database — aborting before touching anything"
fi

echo "==> Stopping the bot..."
docker compose stop bot

echo "==> Dropping and recreating the database '$db_name' (all current data is replaced)..."
recreate_database

echo "==> Restoring the dump..."
docker compose exec -T db pg_restore -U "$db_user" --dbname "$db_name" < "$dump_file"

echo "==> Starting the stack..."
restore_started="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
docker compose up -d --no-build

echo "==> Waiting for the bot's startup lines..."
deadline=$((SECONDS + 180))
while :; do
    logs="$(docker compose logs --since "$restore_started" bot 2>/dev/null || true)"
    if printf '%s\n' "$logs" | grep -qF 'Database migrations applied successfully' \
        && printf '%s\n' "$logs" | grep -qF 'Discord gateway connection established.' \
        && printf '%s\n' "$logs" | grep -qF 'Bot version:'; then
        break
    fi
    bot_id="$(docker compose ps -q bot)"
    if [ -z "$bot_id" ] || [ "$(docker inspect -f '{{.State.Status}}' "$bot_id")" != "running" ]; then
        fail "bot container is not running"
    fi
    if [ "$SECONDS" -ge "$deadline" ]; then
        fail "bot did not reach its startup lines within 180s"
    fi
    sleep 5
done

restore_succeeded=true
echo "==> Restore succeeded: the bot is running on the restored database ($(basename "$dump_file"))."
