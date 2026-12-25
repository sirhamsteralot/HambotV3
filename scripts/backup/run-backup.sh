#!/usr/bin/env bash
# Backup sidecar loop (design §5.2). Backs up the database on schedule, even while the bot is down.
# Each wake: remove old request files, run the bot's on-demand requests, run the scheduled
# backup when due, run the restore test when due.
#
# The restore lock (.restore-lock, a directory) idles the whole loop while it exists.
# The host restore script takes the same lock.
#
# The loop runs as the unprivileged backup user. The bot joins its group; the entrypoint
# sets the volume permissions. Files go out via mktemp + rename, so a planted
# symlink is replaced, not followed.
#
# Config comes from the environment. Credentials never live in this file or the image.

set -euo pipefail

: "${PGHOST:=db}"
: "${PGPORT:=5432}"
: "${PGUSER:=hambot}"
: "${PGDATABASE:=hambotdb}"
: "${PGPASSWORD:?PGPASSWORD must be set (compose passes it from .env)}"
BACKUP_DIR="${BACKUP_DIR:-/backups}"
BACKUP_INTERVAL="${BACKUP_INTERVAL:-86400}"                 # seconds between backups (default 24h)
BACKUP_CHECK_INTERVAL="${BACKUP_CHECK_INTERVAL:-60}"       # seconds between scheduler wakes (default 60s)
BACKUP_RETENTION="${BACKUP_RETENTION:-7}"                  # most recent dumps to keep locally
BACKUP_TEST_INTERVAL="${BACKUP_TEST_INTERVAL:-2592000}"    # seconds between restore tests (default 30 days)
BACKUP_MIN_SIZE="${BACKUP_MIN_SIZE:-1024}"                 # bytes; a valid dump must reach this size
BACKUP_RCLONE_REMOTE="${BACKUP_RCLONE_REMOTE:-}"           # e.g. "backup:my-bucket/hambotv2"; empty = no offsite push
SCRATCH_DB="${BACKUP_SCRATCH_DB:-hambotv2_verify}"
REQUEST_MAX_AGE_MINUTES="${BACKUP_REQUEST_MAX_AGE_MINUTES:-30}"  # old requests get removed without running

STATUS_FILE="$BACKUP_DIR/.backup-status"
LAST_TEST_FILE="$BACKUP_DIR/.last-restore-test"            # persisted marker for the test schedule
LOCK_DIR="$BACKUP_DIR/.restore-lock"                       # shared restore lock (directory; mkdir is atomic)
REQUESTS_DIR="$BACKUP_DIR/.requests"                       # bot -> sidecar request files, sidecar -> bot result files
DUMP_GLOB='hambotv2-*.dump'

# --- Status file (§3.13): one file, two consumers (!health + watchdog) ---

status_last_success_name=""
status_last_success_ts=""
status_last_success_size=0
status_last_error_ts=""
status_last_error_msg=""
status_last_test_ts=""
status_last_test_ok=""
status_last_test_detail=""

log() { echo "[$(date -u +%Y-%m-%dT%H:%M:%SZ)] $*"; }
now_iso() { date -u +%Y-%m-%dT%H:%M:%SZ; }

# Records a backup failure in the status file, next to the caller's log line.
record_status_error() {
    status_last_error_ts="$(now_iso)"
    status_last_error_msg="$1"
    write_status
}

# mktemp + rename, so a planted symlink is replaced, not followed. Group-readable for the bot.
write_status() {
    local tmp
    tmp=$(mktemp "$BACKUP_DIR/.backup-status.XXXXXX")
    chmod 0640 "$tmp"
    jq -n \
        --arg lsn "$status_last_success_name" --arg lst "$status_last_success_ts" --argjson lss "$status_last_success_size" \
        --arg let "$status_last_error_ts" --arg lem "$status_last_error_msg" \
        --arg ltt "$status_last_test_ts" --arg lto "$status_last_test_ok" --arg ltd "$status_last_test_detail" \
        --argjson bis "$BACKUP_INTERVAL" --argjson tis "$BACKUP_TEST_INTERVAL" \
        --arg upd "$(now_iso)" \
        '{
            lastSuccessfulBackup: (if $lsn == "" then null else {name: $lsn, timestamp: $lst, sizeBytes: $lss} end),
            lastValidationError: (if $let == "" then null else {timestamp: $let, message: $lem} end),
            lastRestoreTest: (if $ltt == "" then null else {timestamp: $ltt, succeeded: ($lto == "true"), detail: $ltd} end),
            backupIntervalSeconds: $bis,
            restoreTestIntervalSeconds: $tis,
            updatedAt: $upd
        }' > "$tmp" && mv "$tmp" "$STATUS_FILE"
}

newest_dump() {
    ls -1t "$BACKUP_DIR"/$DUMP_GLOB 2>/dev/null | head -1 || true
}

# A dump counts only when its restore catalog lists and it reaches the size floor.
validate_dump() {
    local file="$1" size
    size=$(stat -c%s "$file")
    if [ "$size" -lt "$BACKUP_MIN_SIZE" ]; then
        echo "dump is only $size bytes (below the $BACKUP_MIN_SIZE floor)"
        return 1
    fi
    if ! pg_restore --list "$file" >/dev/null 2>&1; then
        echo "pg_restore --list could not read the dump's catalog"
        return 1
    fi
    return 0
}

# Prune only after a good dump, keeping the most recent BACKUP_RETENTION dumps.
prune_old_dumps() {
    ls -1t "$BACKUP_DIR"/$DUMP_GLOB 2>/dev/null | tail -n +$((BACKUP_RETENTION + 1)) | while read -r file; do
        log "Pruning old backup: $file"
        rm -f "$file"
    done || true
}

# Optional offsite push; a failure is logged and otherwise harmless.
push_offsite() {
    local file="$1"
    if [ -z "$BACKUP_RCLONE_REMOTE" ]; then
        log "No offsite remote configured (BACKUP_RCLONE_REMOTE empty) — skipping the push."
        return 0
    fi

    if rclone copy "$file" "$BACKUP_RCLONE_REMOTE"; then
        log "Offsite push succeeded: $(basename "$file") -> $BACKUP_RCLONE_REMOTE"
    else
        log "WARNING: offsite push failed for $(basename "$file") — the local dump, its retention, and the bot are unaffected."
    fi
}

backup_once() {
    # Two dumps can land in the same second. Suffix the name so they stay unique.
    local base="hambotv2-$(date -u +%Y%m%d-%H%M%S)"
    local name="$base.dump" i=2
    while [ -e "$BACKUP_DIR/$name" ]; do
        name="$base-$i.dump"
        i=$((i + 1))
    done
    local path="$BACKUP_DIR/$name"
    log "Starting backup: $name"

    # Dump to a mktemp name, then rename. pg_dump --file would follow a symlink at the final name.
    local tmp dump_error
    tmp=$(mktemp "$BACKUP_DIR/.dump.XXXXXX")
    if ! dump_error=$(pg_dump --format=custom --file="$tmp" 2>&1); then
        log "ERROR: pg_dump failed: $dump_error"
        rm -f "$tmp"
        record_status_error "pg_dump failed: $dump_error"
        return 1
    fi

    local validation_error
    if ! validation_error=$(validate_dump "$tmp"); then
        log "ERROR: backup validation failed for $name: $validation_error"
        rm -f "$tmp"
        record_status_error "validation failed for $name: $validation_error"
        return 1
    fi
    mv "$tmp" "$path"

    local size
    size=$(stat -c%s "$path")
    log "Backup validated: $name ($size bytes)"

    status_last_success_name="$name"
    status_last_success_ts="$(now_iso)"
    status_last_success_size="$size"
    write_status

    prune_old_dumps
    push_offsite "$path"
    return 0
}

# Prove restorability against a scratch database; the live database is never
# touched. The expected tables come from the dump's own restore catalog, so the check
# always matches the schema of whatever was actually dumped: no hardcoded list to keep
# in sync across migrations, and no race with the bot applying them at startup (a
# first-deploy sidecar may dump a pre-migration database before the bot's
# `Database.Migrate()` has run).
run_restore_test() {
    local dump
    dump=$(newest_dump)
    local ts
    ts="$(now_iso)"

    local ok=false detail=""
    local restore_log
    restore_log=$(mktemp)

    if [ -z "$dump" ]; then
        detail="no dump available to test"
    else
        log "Running automated restore test against $(basename "$dump")"

        dropdb --if-exists "$SCRATCH_DB" 2>/dev/null || true
        if { createdb "$SCRATCH_DB" && pg_restore --dbname="$SCRATCH_DB" --no-owner "$dump"; } 2>"$restore_log"; then
            # The dump's TOC lists each table as "<dumpid>; <oid> <oid> TABLE <schema> <name> <owner>"
            # (TABLE DATA lines carry one more field and are excluded by the field count). Mixed-case
            # names appear quoted in the TOC; the quotes are stripped, matching how
            # information_schema reports them.
            local dump_tables
            dump_tables=$(pg_restore --list "$dump" 2>/dev/null | awk -F'; ' '{
                n = split($2, f, " ");
                if (n == 6 && f[3] == "TABLE") {
                    table = f[5];
                    gsub(/"/, "", table);
                    print table;
                }
            }') || true

            if [ -z "$dump_tables" ]; then
                detail="the dump's restore catalog lists no tables"
            else
                local missing=""
                local table
                for table in $dump_tables; do
                    if ! psql -qtA -d "$SCRATCH_DB" -c "SELECT 1 FROM information_schema.tables WHERE table_schema='public' AND table_name='$table'" 2>/dev/null | grep -q 1; then
                        missing="$missing $table"
                    fi
                done
                if [ -z "$missing" ]; then
                    ok=true
                    detail="restore succeeded, every table from the dump's catalog present"
                else
                    detail="restore succeeded but tables missing:$missing"
                fi
            fi
        else
            # The recorded detail must carry the actual error — without it a failed test
            # cannot be diagnosed after the status is overwritten by a later pass.
            detail="restore into the scratch database failed: $(tail -n 5 "$restore_log" | tr '\n' ' ')"
        fi
        dropdb --if-exists "$SCRATCH_DB" 2>/dev/null || true
    fi
    rm -f "$restore_log"

    status_last_test_ts="$ts"
    status_last_test_ok="$ok"
    status_last_test_detail="$detail"
    write_status

    if [ "$ok" = true ]; then
        log "Restore test passed: $detail"
    else
        log "ERROR: restore test failed: $detail"
    fi

    # mktemp + rename, so an old root-owned marker is replaced too.
    local marker_tmp
    marker_tmp=$(mktemp "$BACKUP_DIR/.last-restore-test.XXXXXX")
    date -u +%s > "$marker_tmp" && mv "$marker_tmp" "$LAST_TEST_FILE" || true
    [ "$ok" = true ]
}

# The restore test is due on the first pass (a fresh deployment proves restorability
# immediately) and then every BACKUP_TEST_INTERVAL seconds.
restore_test_due() {
    if [ ! -f "$LAST_TEST_FILE" ]; then
        return 0
    fi
    local last now
    last=$(cat "$LAST_TEST_FILE")
    now=$(date -u +%s)
    [ $((now - last)) -ge "$BACKUP_TEST_INTERVAL" ]
}

# --- On-demand requests from the bot (!backup / !restorebackup, §5.2) ---

# The bot polls for this file. Group-readable for the bot. mktemp + rename.
write_result() {
    local id="$1" ok="$2" message="$3" name="${4:-}" size="${5:-0}" ts="${6:-}"
    local tmp
    tmp=$(mktemp "$REQUESTS_DIR/.result.XXXXXX")
    chmod 0640 "$tmp"
    jq -n \
        --argjson ok "$ok" --arg msg "$message" \
        --arg name "$name" --argjson size "$size" --arg ts "$ts" \
        '{
            ok: $ok,
            message: $msg,
            backupName: (if $name == "" then null else $name end),
            sizeBytes: $size,
            timestamp: (if $ts == "" then null else $ts end)
        }' > "$tmp" && mv "$tmp" "$REQUESTS_DIR/$id.result"
}

# Restores into the live database for !restorebackup. The bot is in maintenance
# mode and has cleared its pools. Terminate remaining backends first.
# --clean cannot combine with --single-transaction, so a failure can leave
# partial state. The host script (scripts/restore-backup.sh) is the recovery path.
restore_live_database() {
    local path="$1"
    psql -d postgres -v ON_ERROR_STOP=1 -v dbname="$PGDATABASE" <<SQL
SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = :'dbname' AND pid <> pg_backend_pid();
SQL
    pg_restore --clean --if-exists --exit-on-error --dbname="$PGDATABASE" "$path"
}

run_request_backup() {
    local id="$1"
    log "Processing on-demand backup request $id"
    if backup_once; then
        write_result "$id" true "backup created" "$status_last_success_name" "$status_last_success_size" "$status_last_success_ts"
    else
        write_result "$id" false "backup failed — see the sidecar log for details"
    fi
}

run_request_restore() {
    local id="$1" name="$2"
    # Accept only the dump glob: no path characters, no symlinks.
    case "$name" in
        hambotv2-*.dump) ;;
        *) write_result "$id" false "invalid backup name"; return ;;
    esac
    case "$name" in
        */*|*..*) write_result "$id" false "invalid backup name"; return ;;
    esac
    local path="$BACKUP_DIR/$name"
    if [ ! -f "$path" ] || [ -L "$path" ]; then
        write_result "$id" false "no backup named '$name' exists"
        return
    fi
    # Validate the catalog before touching the live database.
    if ! pg_restore --list "$path" > /dev/null 2>&1; then
        write_result "$id" false "the dump's restore catalog is not readable"
        return
    fi
    # Take the shared restore lock. The host script takes the same lock.
    if ! mkdir "$LOCK_DIR" 2>/dev/null; then
        write_result "$id" false "another restore is already in progress"
        return
    fi

    local ok=false
    log "Processing on-demand restore request $id: $name"
    if restore_live_database "$path"; then
        ok=true
        log "On-demand restore of $name completed."
    else
        log "ERROR: on-demand restore of $name failed — the database may be in an inconsistent state."
    fi
    rmdir "$LOCK_DIR" 2>/dev/null || log "WARNING: could not release the restore lock — remove $LOCK_DIR manually."

    if [ "$ok" = true ]; then
        write_result "$id" true "backup '$name' restored"
    else
        write_result "$id" false "restore failed — the database may be in an inconsistent state; see the sidecar log"
    fi
}

process_request() {
    local req="$1" id op name
    id=$(basename "$req" .req)

    if ! jq -e . "$req" > /dev/null 2>&1; then
        write_result "$id" false "invalid request file (not JSON)"
        rm -f "$req"
        return
    fi
    op=$(jq -r '.operation // ""' "$req")
    case "$op" in
        backup)
            run_request_backup "$id"
            ;;
        restore)
            name=$(jq -r '.name // ""' "$req")
            run_request_restore "$id" "$name"
            ;;
        *)
            write_result "$id" false "unknown operation '$op'"
            ;;
    esac
    rm -f "$req"
}

# Old requests never execute. .req files expire after REQUEST_MAX_AGE_MINUTES, results after a day.
prune_stale_request_files() {
    find "$REQUESTS_DIR" -name '*.req' -mmin +"$REQUEST_MAX_AGE_MINUTES" -delete 2>/dev/null || true
    find "$REQUESTS_DIR" -name '*.result' -mmin +1440 -delete 2>/dev/null || true
}

process_requests() {
    local req base
    for req in "$REQUESTS_DIR"/*.req; do
        [ -e "$req" ] || continue
        # Only plain files with a strict name are requests. Ignore the rest.
        [ -f "$req" ] && [ ! -L "$req" ] || continue
        base=$(basename "$req")
        case "$base" in
            *[!A-Za-z0-9.-]*) log "Ignoring request file with unexpected name: $base"; continue ;;
        esac
        process_request "$req"
    done
}

log "Backup sidecar starting: interval=${BACKUP_INTERVAL}s check-interval=${BACKUP_CHECK_INTERVAL}s retention=${BACKUP_RETENTION} test-interval=${BACKUP_TEST_INTERVAL}s dir=$BACKUP_DIR"
log "Offsite remote: ${BACKUP_RCLONE_REMOTE:-<none configured>}"
mkdir -p "$BACKUP_DIR"
# The entrypoint sets the volume permissions. This mkdir only covers direct runs (tests).
mkdir -p "$REQUESTS_DIR"

# Seed the in-memory status from an existing status file: the variables above reset
# with every container restart, but the last observed backup/restore-test state must
# not — the watchdog reads the file and would otherwise see a false "no test has run"
# gap (alerting the operator) until the next real observation lands.
if [ -f "$STATUS_FILE" ]; then
    status_last_success_name=$(jq -r '.lastSuccessfulBackup.name // ""' "$STATUS_FILE")
    status_last_success_ts=$(jq -r '.lastSuccessfulBackup.timestamp // ""' "$STATUS_FILE")
    status_last_success_size=$(jq -r '.lastSuccessfulBackup.sizeBytes // 0' "$STATUS_FILE")
    status_last_error_ts=$(jq -r '.lastValidationError.timestamp // ""' "$STATUS_FILE")
    status_last_error_msg=$(jq -r '.lastValidationError.message // ""' "$STATUS_FILE")
    status_last_test_ts=$(jq -r '.lastRestoreTest.timestamp // ""' "$STATUS_FILE")
    status_last_test_ok=$(jq -r 'if .lastRestoreTest == null then "" else (.lastRestoreTest.succeeded | tostring) end' "$STATUS_FILE")
    status_last_test_detail=$(jq -r '.lastRestoreTest.detail // ""' "$STATUS_FILE")
    log "Seeded backup status from $STATUS_FILE (last backup: ${status_last_success_ts:-none}, last restore test: ${status_last_test_ts:-none})."
fi

# Compose gates this service on the db healthcheck; this wait is cheap robustness
# for plain-docker runs and database restarts.
until pg_isready -q; do
    log "Waiting for the database..."
    sleep 10
done

# Scheduler loop. While the restore lock exists, the loop idles: no requests, no scheduled work.
next_backup_due=0
while true; do
    now=$(date -u +%s)

    if [ -d "$LOCK_DIR" ]; then
        log "Restore lock present ($LOCK_DIR) — idling this wake."
    else
        prune_stale_request_files
        process_requests

        if [ "$now" -ge "$next_backup_due" ]; then
            if backup_once; then
                log "Backup pass completed."
            else
                log "Backup pass FAILED — the next attempt is at the next interval."
            fi
            next_backup_due=$(( $(date -u +%s) + BACKUP_INTERVAL ))
        fi

        if restore_test_due; then
            run_restore_test || true
        fi
    fi

    sleep "$BACKUP_CHECK_INTERVAL"
done
