#!/usr/bin/env bash
set -euo pipefail
umask 077

revision=${1:?Missing revision}
digest=${2:?Missing package checksum}
[[ "$revision" =~ ^[0-9a-f]{40}$ && "$digest" =~ ^[0-9a-f]{64}$ ]]

exec 9>/opt/.smgs-deploy.lock
flock -w 60 9

stage=$(mktemp -d /opt/.smgs-ci-XXXXXX)
live=/opt/smgs
previous=/opt/smgs-ci-previous
database_backup=/opt/smgs-ci-before.dump
swapped=false
cleanup() {
    local result=$?
    trap - EXIT
    if [[ "$swapped" = true ]]; then
        systemctl stop smgs || true
        if [[ -d "$live" ]]; then mv "$live" "$stage/failed"; fi
        if [[ -d "$stage/previous" ]]; then mv "$stage/previous" "$live"; fi
        systemctl start smgs || result=1
    fi
    rm -rf -- "$stage"
    exit "$result"
}
trap cleanup EXIT

aws s3 cp "s3://smgs-release-263824391117-7566eb9-demo/ci/$revision/$digest.tar.gz" \
    "$stage/release.tar.gz" --region ap-southeast-2 --only-show-errors
echo "$digest  $stage/release.tar.gz" | sha256sum -c -
tar -xzf "$stage/release.tar.gz" -C "$stage"
test -x "$stage/app/SMGS.API"
test -s "$stage/migrate.sql"

# Keep the live runtime configuration and ASP.NET data protection keys.
cp -a "$live"/appsettings*.json "$stage/app/"
if [[ -d "$live/.aspnet" ]]; then cp -a "$live/.aspnet" "$stage/app/"; fi
printf '%s\n' "$revision" > "$stage/app/.deployment-revision"
chown -R smgs:smgs "$stage/app"
chmod 750 "$stage/app"

sudo -u postgres pg_dump -Fc smgs_demo > "$stage/database.dump"
pg_restore -l "$stage/database.dump" >/dev/null
mv -f "$stage/database.dump" "$database_backup"
{
    echo "SET LOCAL ROLE smgs;"
    echo "SET LOCAL search_path TO public;"
    echo "SET LOCAL lock_timeout = '5s';"
    cat "$stage/migrate.sql"
} | sudo -u postgres psql -X -v ON_ERROR_STOP=1 --single-transaction -d smgs_demo -f -

systemctl stop smgs
if ! mv "$live" "$stage/previous"; then
    systemctl start smgs
    exit 1
fi
swapped=true
mv "$stage/app" "$live"
systemctl start smgs

api=https://smgs-52-62-165-39.sslip.io
for attempt in {1..20}; do
    museums=$(curl -sS --max-time 5 -o /dev/null -w '%{http_code}' "$api/api/museums" 2>/dev/null || true)
    ticket=$(curl -sS --max-time 5 -o /dev/null -w '%{http_code}' \
        "$api/api/commerce/orders/00000000-0000-0000-0000-000000000001/admission-ticket" 2>/dev/null || true)
    if [[ "$museums" = 200 && "$ticket" = 401 ]] && systemctl is-active --quiet smgs; then
        if [[ -d "$previous" ]]; then mv "$previous" "$stage/old-backup"; fi
        mv "$stage/previous" "$previous"
        swapped=false
        echo "Deployed $revision: museums=$museums, anonymous ticket=$ticket"
        exit 0
    fi
    sleep 2
done

echo "HTTPS verification failed. Restoring the previous API." >&2
exit 1
