# Deploying the league to a Linux VPS

One server runs everything with Docker Compose: SQL Server, the Game Manager API,
the Discord bot, and Caddy in front for automatic HTTPS. Players' desktop clients
and the Steam login talk to `https://<your hostname>`.

```
players / Steam ──https──▶ Caddy :443 ──▶ api :8080 ──▶ sql :1433
                                            ▲   │
                                discord ────┘   └──▶ Steam bots (outbound)
```

Only Caddy publishes ports. The API, the database and the Discord bot are reachable
only on the internal Compose network.

## What you need

- **A VPS** with Ubuntu 24.04, 2 vCPU and **4 GB RAM** (SQL Server needs 2 GB on its
  own). Any provider works; around 5 to 10 EUR a month.
- **A hostname** such as `ihl.yourdomain.com`, with a DNS `A` record pointing at the
  VPS. Caddy needs it to get a Let's Encrypt certificate, and the desktop client and
  Steam login are tied to it, so pick one you'll keep.
- **Steam bot accounts**: one per game you want to run at the same time. Turn Steam
  Guard off on them, or do the first login interactively (below).
- **A Discord bot token** and the id of the league channel.

## First deployment

```bash
# 1. Docker
curl -fsSL https://get.docker.com | sh

# 2. Firewall: SSH and web only
sudo ufw allow OpenSSH && sudo ufw allow 80,443/tcp && sudo ufw allow 443/udp && sudo ufw enable

# 3. Code and secrets
sudo git clone https://github.com/AdrianAldea/Dota2inHouseLeague-Server /opt/ihl
cd /opt/ihl/deploy
sudo cp .env.example .env && sudo chmod 600 .env
sudo nano .env            # fill in every value; generate keys with: openssl rand -hex 32

# 4. Backup folder (SQL Server runs as uid 10001 inside its container)
sudo mkdir -p backups && sudo chown 10001 backups

# 5. Start
sudo docker compose up -d --build
```

Check it:

```bash
curl https://ihl.yourdomain.com/health        # → Healthy
sudo docker compose logs -f api               # Steam bots logging on, "Database ready."
```

The API applies database migrations itself on startup. At startup it logs a warning
for any missing production setting (admin key, JWT key, Steam login URL, rate limit);
with this setup there should be none.

### Steam Guard on a bot account

The first login of an account with Steam Guard asks for a code on the console.
Do that once with a terminal attached; the refresh token is then kept in the
`steam-tokens` volume and later starts don't ask again:

```bash
sudo docker compose stop api
sudo docker compose run --rm -it api     # type the Steam Guard code when asked, then Ctrl+C
sudo docker compose up -d api
```

### More bots

Add `Steam__PoolAccounts__1__Username` / `__Password` (and `__2__`, …) under the
`api` service in `docker-compose.yml`, with matching variables in `.env`, then
`sudo docker compose up -d`.

## Updating

```bash
cd /opt/ihl && sudo git pull
cd deploy && sudo docker compose up -d --build
```

Restarting the API ends any lobby that is waiting or being played (players re-queue;
a running Dota game can still be settled with `!report` or `!settle`). Update between
league nights.

## Backups

`backup.sh` writes a full database backup to `deploy/backups/` and keeps 14 days.
Run it nightly and copy the folder somewhere else, since a backup on the same disk
won't survive losing the server:

```bash
sudo chmod +x /opt/ihl/deploy/backup.sh
sudo crontab -e
# 0 5 * * * /opt/ihl/deploy/backup.sh >> /var/log/ihl-backup.log 2>&1
```

Restore (stops the API while the database is replaced):

```bash
sudo docker compose stop api discord
sudo docker compose exec sql /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P '<SQL_SA_PASSWORD>' -C \
  -Q "RESTORE DATABASE [Dota2inHouseLeague] FROM DISK = N'/var/opt/mssql/backups/<file>.bak' WITH REPLACE"
sudo docker compose up -d
```

## Not in this stack (yet)

- **The admin panel** (Angular). Keep running it on your own machine for now; don't
  expose it publicly without an access proxy such as Cloudflare Access.
- **The desktop client** must point at `https://<your hostname>`: set `ApiBaseUrl`
  in the `appsettings.json` you ship with it.
