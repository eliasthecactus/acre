ARG ACRE_VERSION=0.0.0-dev
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY Acre.csproj ./
RUN dotnet restore Acre.csproj
COPY . .
ARG ACRE_VERSION
RUN dotnet publish Acre.csproj --configuration Release --no-restore --output /publish -p:Version="$ACRE_VERSION"

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
USER root
ARG ACRE_VERSION
LABEL org.opencontainers.image.version="$ACRE_VERSION"
ENV PG_MAJOR=16 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=""

# Fixed UID/GID keep a PostgreSQL data volume portable across image rebuilds.
# Disable the distro's default cluster; initialize only the mounted volume.
RUN set -eux; \
    groupadd --gid 1655 postgres; \
    useradd --uid 1655 --gid postgres --home-dir /var/lib/postgresql --create-home postgres; \
    useradd --system --user-group --no-create-home --shell /usr/sbin/nologin acre_migrate; \
    groupadd --system acre_db; \
    usermod --append --groups acre_db postgres; \
    usermod --append --groups acre_db acre_migrate; \
    usermod --append --groups acre_db app; \
    apt-get update; \
    DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends postgresql-common; \
    printf '\ncreate_main_cluster = false\n' >> /etc/postgresql-common/createcluster.conf; \
    DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        "postgresql-${PG_MAJOR}" ca-certificates curl util-linux; \
    # Network diagnostics for operators (docker exec): ping, dig/nslookup, nc, traceroute, ip/ss, openssl s_client.
    DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        iputils-ping bind9-dnsutils netcat-openbsd traceroute iproute2 openssl; \
    rm -rf /var/lib/apt/lists/*

WORKDIR /opt/acre
COPY --from=build /publish/ ./
RUN install -d -m 0755 /etc/acre
COPY --chmod=0555 deploy/entrypoint.sh /usr/local/bin/acre-entrypoint
COPY --chmod=0444 deploy/pg_hba.conf deploy/pg_ident.conf /etc/acre/

EXPOSE 8443/tcp
STOPSIGNAL SIGTERM
HEALTHCHECK --interval=30s --timeout=5s --start-period=90s --retries=3 \
    CMD test "$(setpriv --reuid=nobody --regid=nogroup --clear-groups --no-new-privs -- curl --noproxy '*' --insecure --silent --show-error --max-time 4 --output /dev/null --write-out '%{http_code}' https://127.0.0.1:8443/health/ready)" = 200
ENTRYPOINT ["/usr/local/bin/acre-entrypoint"]
