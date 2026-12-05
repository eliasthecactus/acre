#!/bin/bash
# Local development run: a private PostgreSQL cluster under .dev/. Acre creates its own HTTPS certificate.
set -Eeuo pipefail
export LC_ALL=en_US.UTF-8
root=$(cd "$(dirname "$0")/.." && pwd)
dev=$root/.dev
port=55432
mkdir -p "$dev/sock" "$dev/keys"
chmod 700 "$dev"

if [[ ! -f $dev/postgres/PG_VERSION ]]; then
    initdb -D "$dev/postgres" -U postgres --auth=trust -E UTF8 --locale=C >/dev/null
fi
if ! pg_ctl -D "$dev/postgres" status >/dev/null 2>&1; then
    pg_ctl -D "$dev/postgres" -o "-k $dev/sock -c listen_addresses='' -p $port" -l "$dev/postgres.log" -w start >/dev/null
fi
trap 'pg_ctl -D "$dev/postgres" -m fast stop >/dev/null 2>&1 || true' EXIT
psql -h "$dev/sock" -p $port -U postgres -tAc "SELECT 1 FROM pg_database WHERE datname = 'acre'" | grep -q 1 ||
    psql -h "$dev/sock" -p $port -U postgres -qc "CREATE DATABASE acre"

cd "$root"
dotnet build Acre.csproj -nologo -v q
export DOTNET_ROLL_FORWARD=Major ASPNETCORE_ENVIRONMENT=Development
export ConnectionStrings__Acre="Host=$dev/sock;Port=$port;Database=acre;Username=postgres"
export Acre__DataProtectionPath=$dev/keys
dotnet bin/Debug/net10.0/Acre.dll --migrate
export Kestrel__Endpoints__Https__Url=https://localhost:5443
dotnet bin/Debug/net10.0/Acre.dll
