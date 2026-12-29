#!/usr/bin/env bash
# Sidecar entrypoint. The container starts as root only to set the volume
# permissions, then runs the loop as the unprivileged backup user.
#
# Volume layout (the bot image joins the same group, gid 2000):
#   - root: backup:backup, 2750. The bot can list dumps and read the status file.
#   - .requests/: backup:backup, 2770. The bot writes requests here.
# Volumes from older runs are fixed on every start, including legacy files:
# old layouts left dumps world-readable (root:root 0644).

set -euo pipefail

BACKUP_DIR="${BACKUP_DIR:-/backups}"

mkdir -p "$BACKUP_DIR"
chown backup:backup "$BACKUP_DIR"
chmod 2750 "$BACKUP_DIR"

mkdir -p "$BACKUP_DIR/.requests"
chown backup:backup "$BACKUP_DIR/.requests"
chmod 2770 "$BACKUP_DIR/.requests"

# Remediate files from older layouts. Dumps become owner-only like new ones;
# the status file stays group-readable for the bot. Skip symlinks.
for f in "$BACKUP_DIR"/hambotv2-*.dump; do
    [ -e "$f" ] || continue
    [ -L "$f" ] && continue
    chown backup:backup "$f"
    chmod 0600 "$f"
done
for f in "$BACKUP_DIR/.backup-status" "$BACKUP_DIR/.last-restore-test"; do
    [ -e "$f" ] || continue
    [ -L "$f" ] && continue
    chown backup:backup "$f"
    chmod 0640 "$f"
done

exec su-exec backup /usr/local/bin/run-backup.sh
