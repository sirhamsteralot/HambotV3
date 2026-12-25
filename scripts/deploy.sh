#!/usr/bin/env bash
# HambotV2 server-side deploy script.
#
# Invoked by the Jenkins pipeline (the "Deploy" stage in the Jenkinsfile) over
# SSH, after the deploy directory has been checked out at the commit to deploy.
# It only ever runs after a successful build and test run, and only for version
# tags (v<major.minor.patch>).
#
# Guarantees (design §5.1):
#   - The image is built before any container is replaced, so a failed build
#     leaves the currently running stack untouched.
#   - After starting the new container, the script waits for the database to be
#     healthy and for the bot's known startup lines ("Database migrations
#     applied successfully", "Discord gateway connection established.", and
#     "Bot version:" matching the deployed tag + commit). If they do not appear
#     in time, the previously running image is restored and the script exits
#     non-zero, so Jenkins fails the job instead of shipping a broken bot.
#   - A safety dump of the live database is taken before the swap (newest 3 in
#     .deploy-safety/). A rollback restores it first, so the old image never runs
#     against a changed schema.
#   - On success, images left dangling by the rebuild are pruned so the disk
#     does not fill up.
#
# Usage: deploy.sh <commit-sha> <jenkins-build-number> <jenkins-build-url>
#
# Secrets never pass through this script or the pipeline: docker compose reads
# the gitignored .env next to docker-compose.yml on this server.

set -euo pipefail

commit="$1"
build_number="$2"
build_url="$3"

cd "$(dirname "$0")/.."

# Compose v2's default image name is <project>-<service>; the project name is
# derived from the directory name (/opt/hambotv2 -> hambotv2-bot).
image_ref="$(basename "$(pwd)")-bot"

# Snapshot the currently running bot image (if any) as the rollback point
# before the rebuild retags hambotv2-bot and leaves the old image dangling.
rollback_image=""
rollback_container_id="$(docker compose ps -q bot 2>/dev/null || true)"
if [ -n "$rollback_container_id" ] && docker inspect "$rollback_container_id" >/dev/null 2>&1; then
    rollback_image="$(docker inspect -f '{{.Image}}' "$rollback_container_id")"
fi

deploy_started="$(date -u +%Y-%m-%dT%H:%M:%SZ)"

# Initial values for set -u. fail() only runs after step 2 sets these.
db_user=""
db_name=""
safety_dump=""

# Drop and recreate, so the safety dump restores into a clean schema.
recreate_database() {
    docker compose exec -T db psql -U "$db_user" -d postgres -v ON_ERROR_STOP=1 \
        -v dbname="$db_name" -v dbowner="$db_user" <<SQL
SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = :'dbname' AND pid <> pg_backend_pid();
DROP DATABASE IF EXISTS :"dbname";
CREATE DATABASE :"dbname" OWNER :"dbowner";
SQL
}

fail() {
    echo "==> Deploy verification FAILED: $1" >&2
    echo "==> Last 100 bot log lines:" >&2
    docker compose logs --tail 100 bot >&2 || true
    if [ -n "$safety_dump" ] && [ -f "$safety_dump" ]; then
        echo "==> Restoring the pre-deploy safety dump so the previous image runs against its own schema..." >&2
        if recreate_database && docker compose exec -T db pg_restore -U "$db_user" --dbname "$db_name" < "$safety_dump"; then
            echo "==> Safety dump restored: $safety_dump" >&2
        else
            echo "==> WARNING: the safety dump could not be restored — the database may be inconsistent. The dump is kept at: $safety_dump" >&2
        fi
    fi
    if [ -n "$rollback_image" ]; then
        echo "==> Rolling back to the previously running image" >&2
        docker tag "$rollback_image" "$image_ref"
        docker compose up -d --no-build >&2 || true
    else
        echo "==> No previous image to roll back to (first deploy?)" >&2
    fi
    exit 1
}

echo "==> Deploying commit ${commit} (Jenkins build #${build_number})"

# The version the deployed bot must report (§3.9): raw release tag + commit hash for the
# exact commit being deployed, read here — the Docker build stage has no .git — and passed
# to the image build as MSBuild properties. An untagged deploy leaves the tag empty and the
# bot reports the 0.0.0+<hash> fallback; expected_version mirrors the bot's own
# formatting for the startup-log verification below.
bot_version_tag="$(git describe --tags --match 'v*' --abbrev=0 "$commit" 2>/dev/null || true)"
bot_version_commit="$(git rev-parse --short=7 "$commit")"
export BOT_VERSION_TAG="$bot_version_tag"
export BOT_VERSION_COMMIT="$bot_version_commit"
expected_version="${bot_version_tag#v}+${bot_version_commit}"
if [ -z "$bot_version_tag" ]; then
    expected_version="0.0.0+${bot_version_commit}"
fi
echo "==> Expected bot version: $expected_version"

# 1. Build every image before touching any container: a failed build must
#    not disturb the running stack (deploy failure != outage). This covers the
#    bot and every sidecar compose defines (the backup sidecar, §5.2) — `up`
#    below runs with --no-build and needs all of them to already exist.
#    --pull refreshes the base images instead of reusing the server's cached
#    ones, so a deploy also picks up the runtime/framework/OS patches the
#    weekly scan (§5.3) reports as fixed.
docker compose build --pull

# 2. Safety dump before any container is replaced. The new bot applies migrations
#    on startup, so a rollback must put the pre-deploy data back first. No db yet
#    (first deploy) or a failed dump degrades to image-only rollback.
db_user="$(docker compose exec -T db printenv POSTGRES_USER 2>/dev/null || true)"
db_name="$(docker compose exec -T db printenv POSTGRES_DB 2>/dev/null || true)"
if [ -n "$db_user" ] && [ -n "$db_name" ]; then
    mkdir -p .deploy-safety
    safety_dump=".deploy-safety/pre-deploy-$(date -u +%Y%m%d-%H%M%S)-${commit}.dump"
    if docker compose exec -T db pg_dump -U "$db_user" --format=custom --dbname "$db_name" > "$safety_dump"; then
        echo "==> Pre-deploy safety dump taken: $safety_dump"
        # Keep the newest 3.
        ls -1t .deploy-safety/pre-deploy-*.dump 2>/dev/null | tail -n +4 | xargs -r rm -f
    else
        echo "==> WARNING: pre-deploy safety dump failed — rollback will be image-only" >&2
        rm -f "$safety_dump"
        safety_dump=""
    fi
fi

# 3. Replace only changed containers. --no-build: exactly the image built above
#    is run. Compose recreates only the bot when its image changed; the db
#    keeps its data volume, and compose itself waits for its healthcheck
#    before starting the bot.
docker compose up -d --no-build

# 4. Verify the deployment actually came up instead of failing silently.

# 4a. Database healthy (normally instant: it was already running).
db_id="$(docker compose ps -q db)"
deadline=$((SECONDS + 60))
while [ "$(docker inspect -f '{{.State.Health.Status}}' "$db_id")" != "healthy" ]; do
    if [ "$SECONDS" -ge "$deadline" ]; then
        fail "database did not become healthy within 60s"
    fi
    sleep 3
done

# 4b. Bot startup lines within 3 minutes, including the version line matching the
#     deployed commit — a mis-versioned build rolls back like any other failure.
echo "==> Waiting for bot startup lines..."
deadline=$((SECONDS + 180))
while :; do
    logs="$(docker compose logs --since "$deploy_started" bot 2>/dev/null || true)"
    if printf '%s\n' "$logs" | grep -qF 'Database migrations applied successfully' \
        && printf '%s\n' "$logs" | grep -qF 'Discord gateway connection established.' \
        && printf '%s\n' "$logs" | grep -qF "Bot version: $expected_version"; then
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

# 5. Deployment healthy: prune the images left dangling by this rebuild so the
#    disk does not fill up (dangling only; tagged images are kept).
docker image prune -f

# 6. Record what is now running (untracked file next to the checkout) so the
#    deployment is traceable alongside the Jenkins build.
printf 'commit=%s\nversion=%s\nbuild=%s\nbuild_url=%s\ndeployed_at=%s\n' \
    "$commit" "$expected_version" "$build_number" "$build_url" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > .deploy-info

echo "==> Deploy succeeded: commit ${commit} (version ${expected_version}, Jenkins build #${build_number}) is live."
