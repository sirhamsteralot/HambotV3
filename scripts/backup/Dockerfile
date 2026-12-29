# Backup sidecar (design §5.2). postgres:17-alpine gives pg_dump/pg_restore/psql
# matching the database server; rclone pushes dumps offsite; jq writes the status file.
FROM postgres:17-alpine

# su-exec is not bundled in postgres:17-alpine (it ships gosu); the entrypoint drops via su-exec.
RUN apk add --no-cache bash rclone jq su-exec

# The loop runs as this user (the entrypoint drops to it via su-exec).
# The bot image joins the same group (gid 2000).
RUN addgroup -g 2000 backup \
    && adduser -D -H -u 2001 -G backup backup

COPY run-backup.sh docker-entrypoint.sh /usr/local/bin/
RUN chmod +x /usr/local/bin/run-backup.sh /usr/local/bin/docker-entrypoint.sh

# Config comes from the environment; see run-backup.sh for the keys.
# No USER directive: the entrypoint needs root to fix volume ownership, then drops to backup.
ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
