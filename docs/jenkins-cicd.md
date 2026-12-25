# Jenkins CI/CD Setup

How to wire this repository to Jenkins so every push is built and tested, and version tags (`v<major.minor.patch>`) auto-deploy to production. The pipeline lives in the root [`Jenkinsfile`](../Jenkinsfile), used as **"Pipeline script from SCM"**.

## What the pipeline does

| Stage | Runs on | What happens |
|---|---|---|
| **Build** | every build | `dotnet build HambotV2.sln --configuration Release /warnaserror:nullable` |
| **Test** | every build | `dotnet test HambotV2.sln --no-build` (TRX to `TestResults/`); no database, token, or Docker needed. Installs a pinned jq into `$WORKSPACE/.tools` when the agent lacks one — the backup-sidecar tests run `scripts/backup/run-backup.sh`, which needs bash, jq, and date on PATH |
| **Deploy** | version tags only | SSH to the production host, check out the exact built commit in the deploy clone, run [`scripts/deploy.sh`](../scripts/deploy.sh) |

Safety properties: a failed build/test never deploys; `deploy.sh` builds the new image *before* replacing containers, takes a safety dump of the live database before the swap (newest 3 kept in `.deploy-safety/`), verifies the startup lines (`Database migrations applied successfully`, `Discord gateway connection established.`, `Bot version: <version>` matching tag + commit), and on failure restores that dump before rolling back to the previous image — the old image never runs against a schema the new image's migrations already changed; secrets never pass through Jenkins (the server's gitignored `.env` is read by Compose there).

A second scheduled pipeline, [`Jenkinsfile.security`](../Jenkinsfile.security), runs the weekly dependency security scan — see §10 — and a third, [`Jenkinsfile.security-fix`](../Jenkinsfile.security-fix), turns the scan's CRITICAL findings into an automatically opened fix PR — see §11.

## Setup steps (in order)

### 1. Prepare the production server

```bash
# docker group membership is effectively root-equivalent — accepted for this single-server deploy
sudo useradd -m hambot-deploy && sudo usermod -aG docker hambot-deploy
sudo mkdir -p /opt/hambotv2 && sudo chown hambot-deploy /opt/hambotv2
sudo -u hambot-deploy git clone <origin-url> /opt/hambotv2   # deploy key if the repo is private
cd /opt/hambotv2 && sudo -u hambot-deploy cp .env.example .env  # fill in; the pipeline never touches this file
```

Note: `useradd -m` creates a mode-`750` home — correct for sshd's `StrictModes`, but your admin account can't read the deploy user's files; inspect them with `sudo`.

### 2. Create and authorize the deploy SSH key (on the server)

```bash
sudo -u hambot-deploy mkdir -p ~hambot-deploy/.ssh && sudo chmod 700 ~hambot-deploy/.ssh
sudo -u hambot-deploy ssh-keygen -t ed25519 -f ~hambot-deploy/.ssh/id_ed25519 -N "" -C "jenkins-deploy"
sudo -u hambot-deploy sh -c 'cat ~/.ssh/id_ed25519.pub >> ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys'
# Verify BOTH halves exist (the most common deploy failure is a skipped authorized_keys step):
sudo ls -la /home/hambot-deploy/.ssh/                        # id_ed25519, id_ed25519.pub, authorized_keys
sudo ssh-keygen -lf /home/hambot-deploy/.ssh/authorized_keys  # the fingerprint sshd will accept
sudo -u hambot-deploy cat ~hambot-deploy/.ssh/id_ed25519     # copy the private key for step 5
```

If `authorized_keys` is missing, sshd falls through to password auth and Jenkins fails with `Permission denied (publickey,password)`. Wrong ownership/modes make sshd ignore the key *silently* (`.ssh` 700, `authorized_keys` 600, both owned by the deploy user).

### 3. Install the .NET 10 SDK on the agent

The Jenkinsfile expects `DOTNET_ROOT = '/opt/dotnet10'` (and that on `PATH`) — install there, symlink, or edit the `environment` block. Verify: `/opt/dotnet10/dotnet --version` → `10.0.x`.

The agent also needs `bash` and `date` on PATH for the backup-sidecar tests (`BotTests.TestBackupSidecar`); `jq` is installed workspace-local by the Test stage itself when missing (pinned `JQ_VERSION`, same pattern as §10/§11) — a download failure fails the stage rather than silently skipping those tests. Without the prerequisites the sidecar tests report as skipped (inconclusive), never as failures.

### 4. Install Jenkins plugins

**Pipeline** and **Git** (usually preinstalled), **SSH Agent** (the Deploy stage's `sshagent` step), optionally a test-results plugin for the TRX files.

### 5. Add the Jenkins credentials

- **Deploy SSH key**: "SSH Username with private key", paste the private key from §2, username `hambot-deploy`, ID matching `DEPLOY_SSH_CREDENTIAL`.
- **Git** (private repos only): the PAT/deploy token for checkout.

Verify the halves match: compare the authorized fingerprint (§2) with the key the agent offers (`ssh -v hambot-deploy@<host> 2>&1 | grep 'offering public key'`). The Deploy stage uses `StrictHostKeyChecking=accept-new` — first connect accepts, later host-key changes fail visibly.

### 6. Point the pipeline at your server

Edit the `Jenkinsfile` `environment` block:

```groovy
DEPLOY_HOST = '172.17.0.1'                        // reachable from the Jenkins agent; 172.17.0.1 is the Docker
                                                 // bridge gateway when Jenkins is containerized on the host
DEPLOY_USER = 'hambot-deploy'
DEPLOY_DIR = '/opt/hambotv2'
DEPLOY_SSH_CREDENTIAL = 'hambot-deploy-ssh-key'
```

### 7. Create the Jenkins job

1. New Item → **Multibranch Pipeline** (or a plain Pipeline job for `master` + tags only).
2. Point it at this repository; **Script Path**: `Jenkinsfile`.
3. **Enable builds of tag refs** — deploys are gated on tags: Multibranch → Branch Source → *Add property* → **Tag discovery** → All; plain Pipeline → refspec `+refs/tags/*:refs/remotes/origin/tags/*` + specifier `origin/tags/*` alongside `*/master`.

### 8. Run it and verify

Push a branch or `master` → build + test, no deploy. Push a tag (`git tag v1.0.0 && git push origin v1.0.0`) → build, test, deploy. Verify on the server: `cat /opt/hambotv2/.deploy-info`, `docker compose logs -f bot`.

### 9. Stopping the stack

An explicit stop sticks across reboots (`restart: unless-stopped`). Run in `/opt/hambotv2` as a Docker-access user:

```bash
docker compose stop bot    # bot only; or `stop` for everything; `start`/`up -d` brings it back
docker compose down       # also removes containers; db-data volume KEPT
docker compose down -v    # ALSO DELETES the database data — destructive
```

The next Jenkins deploy starts whatever you stopped (`docker compose up -d`) — disable the Jenkins job if the bot must stay down. Stopping only the db is pointless: the bot waits on the db healthcheck.

## 10. The weekly dependency security scan job

A scheduled Pipeline job (cron `0 4 * * 0` in the pipeline itself; controller timezone — FR-121 specifies 04:00 UTC). It inventories the deployed tree (per-project NuGet SBOMs + the Docker image) and checks it for CVEs. It **never deploys** and holds no deploy or bot credentials.

Stages: **Build** (same policy as the main pipeline, no tests) → **SBOM** (pinned `dotnet CycloneDX` + jq installed into the workspace) → **Image** (`docker build --pull` + `docker save`, never pushed or started — `--pull` so the scan sees today's base images, not whatever layer the agent cached first) → **Scan** (Trivy over SBOMs and the saved tarball; findings never fail a stage, tool/DB failures do) → **Report** (severity summary plus a fixable / awaiting-upstream split; HIGH/CRITICAL in the deployed tree → build **UNSTABLE**, never FAILED; `BotTests` findings informational).

Creating the job: New Item → **Pipeline** (plain, not multibranch) → "Pipeline script from SCM" → Script Path `Jenkinsfile.security` → no credentials attached → Discard old builds with artifacts kept ≥ ~26 builds. **Run it once manually** — that is what registers the cron trigger and serves as the feature's acceptance verification (NFR-28).

Tool versions are pinned in `Jenkinsfile.security`; bump them deliberately. The Image stage needs Docker *on the Jenkins agent* — with a containerized Jenkins, mount the host socket and a Docker CLI as volumes in the Jenkins compose file.

## 11. The weekly CVE autofix job (last scan result → fix PR)

A third Pipeline job, [`Jenkinsfile.security-fix`](../Jenkinsfile.security-fix), is triggered by the **upstream trigger** — it runs every time the §10 security scan job *completes* (no fixed delay), and takes the **last result of that scan** to open a fix PR **without user intervention**. The trigger's threshold is UNSTABLE, so it fires on SUCCESS and UNSTABLE (every completed scan — the scan is UNSTABLE exactly when findings exist) but not on FAILURE/ABORTED, so a broken scan never produces a PR:

| Stage | What happens |
|---|---|
| **Checkout fix branch** | `security/autofix-criticals` cut fresh from `origin/master` |
| **Scan results** | `copyArtifacts` from the last build **with artifacts** of the scan job (`SECURITY_JOB`, default `Hambot V3 security pipeline`) — `lastWithArtifacts`, not `lastSuccessfulBuild`, because the scan is UNSTABLE exactly when findings exist |
| **Install tools** | pinned jq + gh binaries into `$WORKSPACE/.tools` (same workspace-local pattern as §10's trivy/jq) |
| **Plan fixes** | [`scripts/security/autofix-criticals.sh`](../scripts/security/autofix-criticals.sh): jq over `cve-report.*.json`, CRITICAL findings only; every direct `PackageReference` whose package has a published fixed version is bumped to the highest fixed version **within the installed major**; writes `autofix/plan.json`, `report.md`, `pr-body.md` |
| **Verify** | `dotnet build` + `dotnet test` on the patched tree — a red build never becomes a PR |
| **Pull request** | commit, `git push --force-with-lease` the fix branch, `gh pr create` (draft unless `AUTOFIX_DRAFT_PR=false`); an already-open PR for the branch is updated by the push, not duplicated |

Auto-fixed vs. left for a human: only CRITICAL NuGet findings with a `FixedVersion` that lands in the installed major and maps to a direct `PackageReference` in `HambotV2/HambotV2.csproj` / `BotTests/BotTests.csproj`. Cross-major fixes, transitive-only packages, findings without a published fix, and image/apt findings are listed in the PR body as manual notes (image/base findings clear by themselves via the scan's `docker build --pull` and the Dockerfile's `apt-get upgrade`). No actionable CRITICALs → green build, no PR. The job **never merges** the PR and holds no deploy or bot credentials — only a GitHub PAT.

The agent is **any agent with the .NET 10 SDK on its PATH** — the same install the main pipeline and the scan job already require (§3, `/opt/dotnet10`) — plus git (the SCM checkout) and outbound access to NuGet and github.com releases (pinned jq/gh install into the workspace). **No Docker and no extra image is needed**: unlike the scan, this job never builds a container image.

Creating the job: New Item → **Pipeline** (plain, not multibranch) → "Pipeline script from SCM" → Script Path `Jenkinsfile.security-fix` → one **Secret text** credential (ID `github-autofix-pat`, overridable via `GITHUB_CREDENTIAL`) holding a GitHub PAT with `repo` scope on `sirhamsteralot/HambotV3` (`GITHUB_REPO`). Requires the **Copy Artifact** plugin. **Run it once manually** — that registers the upstream trigger (it then fires after every §10 scan build). Discard old builds with artifacts kept ≥ ~26 builds.

## Troubleshooting

| Symptom | Fix |
|---|---|
| `dotnet: not found` in Build | `DOTNET_ROOT`/`PATH` in the Jenkinsfile don't match the agent install (§3). |
| Nullable warning CS86xx fails the build | By design (`/warnaserror:nullable`); fix the warning. |
| Deploy skipped on a tag | Tag discovery/refspec not configured (§7, step 3), or the tag doesn't match `v<major.minor.patch>`. |
| `sshagent` step not found | SSH Agent plugin missing, or credential ID ≠ `DEPLOY_SSH_CREDENTIAL`. |
| `Permission denied (publickey,password)` | `authorized_keys` missing/incomplete (§2), key mismatch (compare fingerprints), or bad ownership/modes silently ignored by sshd — check `sudo journalctl -u ssh -n 50`. |
| `Deploy verification FAILED` | The bot didn't reach its startup lines (e.g. bad token in the server `.env`); the old image was rolled back — check the bot logs. |
| Scan: `docker: not found` / daemon unreachable | Mount the host socket + CLI into the Jenkins container as volumes; verify with `docker version` inside (name the container explicitly). |
| Scan: `jq: not found` | The pinned jq download in the SBOM stage failed — check outbound access to `github.com` releases. |
| Scan: Trivy DB download fails | The agent needs outbound access to `ghcr.io`; delete a stale `~/.cache/trivy` and re-run. |
| Scan never runs on schedule | The cron registers only after the first manual run; also check the controller timezone. |
| Scan UNSTABLE with nothing "broken" | The result policy working — a HIGH/CRITICAL finding in the deployed tree; fix the package, don't re-run. |
| Scan reports runtime/framework CVEs that were already patched | Compare the versions in the report with `mcr.microsoft.com/dotnet/aspnet:10.0`; the Image stage builds with `--pull`, so a stale hit means the pull itself failed — check outbound access to `mcr.microsoft.com` and prune the agent's old base images. |
| Autofix: `copyArtifacts` step not found | Copy Artifact plugin missing on the controller. |
| Autofix: artifact copy fails / `security/` empty | `SECURITY_JOB` doesn't match the §10 job's name (folder-qualified if the job sits in a folder), or the scan never completed a build with artifacts — run the scan job once manually (§10). |
| Autofix never runs after the scan | The upstream trigger registers only after the first manual run of the autofix job; also check that `SECURITY_JOB` matches the scan job's full name exactly. |
| Autofix: `dotnet: not found` | The agent lacks the §3 .NET 10 install — `DOTNET_ROOT`/`PATH` in `Jenkinsfile.security-fix` must match (`/opt/dotnet10`). |
| Autofix: `jq`/`gh` download fails | The agent needs outbound access to `github.com` releases (same as §10's jq/trivy downloads). |
| Autofix: `gh pr create` 403 / push rejected | The `github-autofix-pat` credential is missing, expired, or lacks `repo` scope; `GITHUB_REPO` must be `owner/repo`. The fix branch is automation-owned — `--force-with-lease` rewrites it each run but refuses to clobber unexpected history; delete `security/autofix-criticals` if the lease ever fails. |
| Autofix ran but no PR appeared | No auto-fixable CRITICALs (`plan.json` `changed=false`) — check the archived `autofix/report.md`; or the Verify stage went red (no PR on a broken bump, by design). |
| Findings with no fix available | Upstream published no patch — Trivy shows an empty `FixedVersion` with `Status: affected`. Nothing to install; they clear on the weekly build once the fix ships (the base images are pulled fresh). Don't hand-patch or pin a package by hand. |
| Host key verification failed after a server reinstall | `accept-new` only accepts *new* keys — remove the stale `known_hosts` entry. |
