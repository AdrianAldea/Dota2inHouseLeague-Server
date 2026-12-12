#!/bin/sh
# Full backup of the league database into deploy/backups/, keeping 14 days.
# Run nightly from cron, e.g.:  0 5 * * * /opt/ihl/deploy/backup.sh >> /var/log/ihl-backup.log 2>&1
# Copy deploy/backups/ off the server too (another machine or object storage):
# a backup on the same disk doesn't survive losing the VPS.
set -eu
cd "$(dirname "$0")"

# Read only the one value needed, rather than sourcing the whole .env file.
SQL_SA_PASSWORD=$(sed -n 's/^SQL_SA_PASSWORD=//p' .env)
stamp=$(date +%Y%m%d-%H%M)

docker compose exec -T sql /opt/mssql-tools18/bin/sqlcmd \
  -S localhost -U sa -P "$SQL_SA_PASSWORD" -C -b \
  -Q "BACKUP DATABASE [Dota2inHouseLeague] TO DISK = N'/var/opt/mssql/backups/ihl-$stamp.bak' WITH INIT, CHECKSUM"

find ./backups -name 'ihl-*.bak' -mtime +14 -delete
echo "Backup ihl-$stamp.bak done"
