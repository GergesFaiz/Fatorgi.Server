# Deploying Fatorgi.Server

One Ubuntu server in Egypt runs everything with Docker: the API, Postgres 17 (not reachable from
outside), Caddy for HTTPS, and a daily database backup. Files: `compose.prod.yaml` and `deploy/`.

## 1. The server

- Ubuntu 24.04 LTS, root access (a VPS, not shared hosting).
- 2 vCPU, 2 GB RAM and 40 GB disk are plenty to start.
- A domain name (for example `api.fatorgi.com`) with an **A record** pointing at the server's IP.
  Set it first: Caddy asks Let's Encrypt for the certificate on the first start.

## 2. Install Docker and close the firewall

```bash
sudo apt update && sudo apt -y upgrade
curl -fsSL https://get.docker.com | sudo sh
sudo usermod -aG docker $USER      # sign out and back in

sudo ufw allow OpenSSH
sudo ufw allow 80,443/tcp
sudo ufw allow 443/udp
sudo ufw enable
```

Only ports 22, 80 and 443 are open. Postgres and the API listen on Docker's internal network only.
Docker's own published ports (80, 443) bypass ufw; that is expected here.

## 3. Get the code and the settings

```bash
git clone https://github.com/GergesFaiz/Fatorgi.Server.git
cd Fatorgi.Server
cp deploy/env.prod.example .env
chmod 600 .env
nano .env
```

Fill in every line of `.env` (the example says what each one is). Make the random ones with
`openssl rand -base64 32`. `LICENSE_PRIVATE_KEY` must be the same key the Supabase `license`
function uses, or the licenses already on shop devices stop verifying.

## 4. First start

```bash
docker compose -f compose.prod.yaml up -d --build
docker compose -f compose.prod.yaml ps          # every service "running", api "healthy"
curl https://$DOMAIN/health                    # Healthy
```

The API creates its tables on start. Make your own account the provider (admin screen) after you
sign up in the app:

```bash
docker compose -f compose.prod.yaml exec db psql -U fatorgi -c \
  "insert into identity.platform_admins (user_id, created_at)
   select id, now() from identity.users where normalized_email = upper('you@example.com');"
```

## 5. Copy the data from Supabase

Run it on the server, in a throwaway .NET container on the same network as the database:

```bash
docker run --rm -it --network fatorgi_default -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet run --project tools/Fatorgi.Migrate -- \
  "<Supabase session pooler connection string>" \
  "Host=db;Database=fatorgi;Username=fatorgi;Password=<POSTGRES_PASSWORD>" --dry-run
# Counts look right? Run it again without --dry-run.
```

It is safe to run again; keep running it (hourly) until the old app versions stop checking in on
Supabase. The full move is in `docs/CUTOVER.md`.

## 6. Paymob

In the Paymob dashboard, set the transaction callback to
`https://<DOMAIN>/api/v1/billing/paymob/webhook`.

## 7. Backups and restore

The `backup` service dumps the database once when it starts and then every day at `BACKUP_AT`
(Cairo time) into `BACKUP_PATH` (default `./backups`), keeping `BACKUP_KEEP_DAYS` days.

```bash
ls -lh backups/                                                  # one fatorgi-<time>.dump a day
docker compose -f compose.prod.yaml logs --tail 20 backup         # "backup: ..." or "FAILED"
docker compose -f compose.prod.yaml exec backup bash /deploy/backup.sh   # one now
```

**Keep a copy off the server.** A backup on the same disk dies with it. Once a day, copy
`backups/` elsewhere, for example from your own computer:

```bash
rsync -av you@server:Fatorgi.Server/backups/ ./fatorgi-backups/
```

Restore (stops the API, takes a fresh backup first, then replaces all data):

```bash
./deploy/restore.sh backups/fatorgi-20270101-030000.dump
```

Try a restore once before going live, on a second server or a copy, so you know it works.

## 8. Updates

```bash
cd Fatorgi.Server
git pull
docker compose -f compose.prod.yaml up -d --build
docker compose -f compose.prod.yaml ps
curl https://$DOMAIN/health
```

Database changes apply on start. Take a backup first (`exec backup bash /deploy/backup.sh`) when an
update changes the database.

## 9. Is it alive?

- `https://<DOMAIN>/health` answers `Healthy` when the API and the database are up. Point a free
  uptime monitor (UptimeRobot, Better Stack) at it to get a message when it stops.
- Logs: `docker compose -f compose.prod.yaml logs -f api`.
- Set `SENTRY_DSN` to get errors by email.
- Disk: `df -h` now and then; backups and Docker images grow. `docker image prune -f` after updates.
