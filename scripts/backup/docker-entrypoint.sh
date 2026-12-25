#!/usr/bin/env bash
# Sidecar entrypoint. The container starts as root only to set the volume
# permissions, then runs the loop as the unprivileged backup user.
#
# Volume layout (the bot image joins the same group, gid 2000):
#   - root: backup:backup, 2750. The bot can list dumps and read the status file.
#   - .requests/: backup:backup, 2770. The bot writes requests here.
# Volumes from older runs are fixed on every start.

set -euo pipefail

BACKUP_DIR="${BACKUP_DIR:-/backups}"

mkdir -p "$BACKUP_DIR"
chown backup:backup "$BACKUP_DIR"
chmod 2750 "$BACKUP_DIR"

mkdir -p "$BACKUP_DIR/.requests"
chown backup:backup "$BACKUP_DIR/.requests"
chmod 2770 "$BACKUP_DIR/.requests"

exec su-exec backup /usr/local/bin/run-backup.sh
