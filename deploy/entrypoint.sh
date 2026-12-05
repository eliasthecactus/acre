#!/bin/bash
set -Eeuo pipefail
umask 077

state=/var/lib/acre
pgdata=$state/postgres
keys=$state/keys
initializing=$state/.initializing
runtime=/run/acre
socket=$runtime/postgres
secrets=$runtime/secrets
input=/run/acre-input
pgbin=/usr/lib/postgresql/"$PG_MAJOR"/bin
postgres_pid=
workload_pid=
postgres_ready=false

log() { printf 'acre-entrypoint: %s\n' "$*" >&2; }
fail() { log "$*"; exit 1; }

shutdown() {
    local status=$?
    trap - EXIT
    trap '' TERM INT
    if [[ -n $workload_pid ]]; then
        if kill -TERM "$workload_pid" 2>/dev/null; then
            log 'Stopping Acre.'
            local workload_deadline=$((SECONDS + 45))
            while kill -0 "$workload_pid" 2>/dev/null; do
                if (( SECONDS >= workload_deadline )); then
                    log 'Acre exceeded its shutdown deadline; forcing exit before stopping PostgreSQL.'
                    kill -KILL "$workload_pid" 2>/dev/null || true
                    status=1
                    break
                fi
                sleep 1
            done
        fi
        wait "$workload_pid" || true
    fi
    if [[ -n $postgres_pid ]]; then
        # Fast shutdown cancels remaining sessions and performs a clean checkpoint.
        # Before readiness the server may not have installed its SIGINT handler yet.
        local signal=TERM
        if $postgres_ready; then signal=INT; fi
        if kill -s "$signal" "$postgres_pid" 2>/dev/null; then
            log 'Stopping PostgreSQL.'
        fi
        if ! wait "$postgres_pid" && $postgres_ready; then
            log 'PostgreSQL did not shut down cleanly.'
            status=1
        fi
    fi
    exit "$status"
}
trap shutdown EXIT
trap 'exit 0' TERM INT

# This must exec: signals and waits must target the server itself, not a wrapper.
as_user() {
    local user=$1
    shift
    exec setpriv --reuid="$user" --regid="$user" --init-groups --no-new-privs -- "$@"
}

# Defer termination just long enough to record the newly spawned PID for cleanup.
start_service() {
    local -n pid=$1
    shift
    local stop_requested=false
    trap 'stop_requested=true' TERM INT
    "$@" &
    pid=$!
    trap 'exit 0' TERM INT
    if $stop_requested; then exit 0; fi
}

private_mode() {
    local mode
    mode=$(stat -c '%a' -- "$1")
    (( (8#$mode & 077) == 0 )) || fail "$1 must not be accessible to group or other users."
}

stage_file() {
    local name=$1 mode=$2
    [[ -f $input/$name && ! -L $input/$name && -s $input/$name ]] || fail "Expected a nonempty regular file at $input/$name."
    if [[ $mode == 0440 ]]; then
        private_mode "$input/$name"
    fi
    install -o root -g app -m "$mode" -- "$input/$name" "$secrets/$name"
}

[[ $EUID == 0 ]] || fail 'The container supervisor must start as root; service processes run unprivileged.'
mountpoint -q "$state" || fail "Mount a persistent Docker volume at $state."
case "$(findmnt -nro FSTYPE --mountpoint "$state")" in
    ''|tmpfs|ramfs) fail "$state must be a persistent volume, not a memory filesystem." ;;
esac
[[ $(findmnt -nro FSTYPE --mountpoint "$runtime") == tmpfs ]] || fail "Mount a tmpfs at $runtime."
# The certificate directory is optional: without it Acre manages its HTTPS certificate in the console.
has_input=false
if mountpoint -q "$input"; then
    case ",$(findmnt -nro VFS-OPTIONS --mountpoint "$input")," in
        *,ro,*) ;;
        *) fail "Bind-mount the private certificate directory read-only at $input." ;;
    esac
    private_mode "$input"
    has_input=true
fi

chown root:root "$runtime"
chmod 0711 "$runtime"
install -d -o postgres -g acre_db -m 0750 "$socket"
install -d -o root -g app -m 0750 "$secrets"
tls_files=false
if $has_input; then
    if [[ -e $input/tls.crt || -e $input/tls.key ]]; then
        # Both files or neither: half a certificate is a mistake, not a request for the managed one.
        stage_file tls.crt 0444
        stage_file tls.key 0440
        tls_files=true
    fi
    shopt -s nullglob
    for path in "$input"/graph-*.pfx "$input"/graph-*.p12; do
        stage_file "${path##*/}" 0440
    done
    shopt -u nullglob
fi

[[ ! -e $initializing && ! -L $initializing ]] || fail 'Database initialization was interrupted; preserve the volume and see the operator guide.'
contents=$(find "$state" -mindepth 1 -maxdepth 1 -print -quit)
new_cluster=false
if [[ -z $contents ]]; then
    new_cluster=true
    touch "$initializing"
    install -d -o postgres -g postgres -m 0700 "$pgdata"
    install -d -o app -g app -m 0700 "$keys"
else
    [[ -d $pgdata && ! -L $pgdata && -f $pgdata/PG_VERSION && ! -L $pgdata/PG_VERSION ]] || fail 'The volume is not empty and does not contain a PostgreSQL cluster.'
    [[ -d $keys && ! -L $keys ]] || fail 'The database exists but the Data Protection directory is missing; restore the paired backup.'
    version=$(<"$pgdata/PG_VERSION")
    [[ $version == "$PG_MAJOR" ]] || fail "Volume uses PostgreSQL $version; this image uses $PG_MAJOR. Perform an offline major upgrade."
fi
chown root:root "$state"
chmod 0711 "$state"
chown postgres:postgres "$pgdata"
chown app:app "$keys"
chmod 0700 "$pgdata" "$keys"

if $new_cluster; then
    log 'Initializing PostgreSQL on the empty volume.'
    (as_user postgres "$pgbin/initdb" --pgdata="$pgdata" --username=postgres \
        --auth-local=peer --auth-host=scram-sha-256 --locale=C.UTF-8 --encoding=UTF8)
fi

start_service postgres_pid as_user postgres "$pgbin/postgres" -D "$pgdata" \
    -c listen_addresses= -c port=5432 -c ssl=off \
    -c "unix_socket_directories=$socket" -c unix_socket_group=acre_db -c unix_socket_permissions=0770 \
    -c hba_file=/etc/acre/pg_hba.conf -c ident_file=/etc/acre/pg_ident.conf \
    -c logging_collector=off -c log_destination=stderr -c log_statement=none \
    -c log_error_verbosity=terse -c log_min_error_statement=panic

deadline=$((SECONDS + 60))
until (as_user postgres "$pgbin/pg_isready" -q -t 1 -h "$socket" -p 5432 -U postgres -d postgres); do
    kill -0 "$postgres_pid" 2>/dev/null || fail 'PostgreSQL exited during startup.'
    (( SECONDS < deadline )) || fail 'PostgreSQL did not become ready within 60 seconds.'
    sleep 1
done
postgres_ready=true

if $new_cluster; then
    (as_user postgres "$pgbin/psql" -X -w -v ON_ERROR_STOP=1 -h "$socket" -p 5432 -U postgres -d postgres) <<'SQL'
CREATE ROLE acre_migrate LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION;
CREATE ROLE acre_app LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION;
CREATE DATABASE acre OWNER acre_migrate;
REVOKE ALL ON DATABASE acre FROM PUBLIC;
GRANT CONNECT ON DATABASE acre TO acre_app;
SQL
    (as_user acre_migrate "$pgbin/psql" -X -w -v ON_ERROR_STOP=1 -h "$socket" -p 5432 -U acre_migrate -d acre) <<'SQL'
REVOKE ALL ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO acre_app;
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO acre_app;
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO acre_app;
SQL
    rm -- "$initializing"
fi

export ASPNETCORE_ENVIRONMENT=Production DOTNET_ENVIRONMENT=Production
unset ASPNETCORE_URLS DOTNET_URLS URLS ASPNETCORE_HTTP_PORTS DOTNET_HTTP_PORTS HTTP_PORTS
unset ASPNETCORE_HTTPS_PORTS DOTNET_HTTPS_PORTS HTTPS_PORTS
export Acre__DataProtectionPath="$keys"
export Kestrel__Endpoints__Https__Url='https://0.0.0.0:8443'
unset Acre__TlsCertificatePath Acre__TlsKeyPath
if $tls_files; then
    export Acre__TlsCertificatePath="$secrets/tls.crt" Acre__TlsKeyPath="$secrets/tls.key"
    log 'Using the mounted certificate files tls.crt and tls.key.'
else
    log 'No certificate files mounted; the HTTPS certificate is managed in the console.'
fi
connection="Host=$socket;Port=5432;Database=acre;SSL Mode=Disable"

log 'Applying database migrations.'
ConnectionStrings__Acre="$connection;Username=acre_migrate" start_service workload_pid as_user acre_migrate dotnet /opt/acre/Acre.dll --migrate
while kill -0 "$workload_pid" 2>/dev/null; do
    kill -0 "$postgres_pid" 2>/dev/null || fail 'PostgreSQL exited during migrations.'
    sleep 1
done
migration_status=0
wait "$workload_pid" || migration_status=$?
workload_pid=
(( migration_status == 0 )) || fail "Database migrations exited with status $migration_status."
kill -0 "$postgres_pid" 2>/dev/null || fail 'PostgreSQL exited after migrations.'

(as_user acre_migrate "$pgbin/psql" -X -w -v ON_ERROR_STOP=1 -h "$socket" -p 5432 -U acre_migrate -d acre) <<'SQL'
REVOKE ALL ON TABLE public."__EFMigrationsHistory" FROM acre_app;
REVOKE UPDATE, TRUNCATE ON TABLE public."Audit" FROM acre_app;
SQL

log 'Starting Acre and its hosted worker on HTTPS port 8443.'
ConnectionStrings__Acre="$connection;Username=acre_app" start_service workload_pid as_user app dotnet /opt/acre/Acre.dll

# Bash may already have reaped a fast-exiting child when wait -n starts.
# Check both service PIDs so even a clean early exit fails the container.
while :; do
    kill -0 "$postgres_pid" 2>/dev/null || fail 'PostgreSQL exited unexpectedly.'
    kill -0 "$workload_pid" 2>/dev/null || fail 'Acre exited unexpectedly.'
    sleep 1
done
