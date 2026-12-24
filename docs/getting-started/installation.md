# Installation

Acre, its background worker and PostgreSQL 16 run in **one Linux container**. No external database, reverse proxy or
.NET SDK is needed at runtime.

- PostgreSQL has no TCP listener. Publish only the HTTPS port.
- The app runs as `app` (UID 1654) and talks to PostgreSQL as `acre_app` over a group-restricted Unix socket.
- A different unprivileged identity applies the database migrations before the app starts. Neither application role
  is a PostgreSQL superuser.
- Published images support Linux on **amd64** and **arm64**.

## Plan the host

- Use a Docker host with reliable storage, DNS and time synchronization.
- Allow outbound traffic from Acre to your domain controllers (636/3269 or 389/3268), to
  `login.microsoftonline.com` and `graph.microsoft.com`, to your SMTP relay (unless you send through Exchange Online), and over HTTPS to Abacus, Secret
  Server and d.velop if you connect them.
- Create a DNS name that owners will use to open their review links. Acre issues its HTTPS certificate for it, or
  you upload one later in the console (see [Certificates](../operations/certificates.md)).
- Limit inbound traffic to the intended users and networks. Acre can also limit its administration to your networks,
  directly or behind a reverse proxy (see [Administration access](../operations/admin-access.md)).

## Choose an image

Pick an exact version or digest from the [GitHub Releases](https://github.com/eliasthecactus/acre/releases) page.

```sh
ACRE_IMAGE=ghcr.io/eliasthecactus/acre:1.13.2
ACRE_VOLUME=acre-data

docker pull "$ACRE_IMAGE"
docker volume create "$ACRE_VOLUME"
```

| Tag | Points to |
| --- | --- |
| `1.13.2` (also `v1.13.2`) | Exactly this release. Recommended. |
| `1.13` | The newest patch release of 1.13. |
| `latest` | The newest release. Only for tests. |

> [!WARNING]
> **Do not run `latest` or `1.13` in production**
>
> Every new version can migrate the database, and a migrated database cannot go back to the old version. With a
> moving tag, a `docker pull` or an update tool upgrades Acre without the backup an upgrade needs. Pin an exact
> version and upgrade as described in [Upgrades](../operations/upgrades.md).

For a private package, sign in to `ghcr.io` with credentials that can read packages before pulling.

To deploy from a source checkout instead, set `ACRE_IMAGE=acre:local` and replace `docker pull` with:

```sh
docker build --pull -t "$ACRE_IMAGE" .
```

An unversioned local image identifies itself as `0.0.0-dev`.

## Optional input directory

No files are needed to start Acre: it creates its HTTPS certificate itself and lets you replace it in the console.
A read-only input directory is only needed for

- PKCS#12 certificates for Microsoft Entra ID (`graph-*.pfx` or `graph-*.p12`, see
  [Microsoft Entra ID](../guide/entra-id.md#step-5-install-the-certificate-on-the-acre-host)), or
- an HTTPS certificate managed outside Acre (`tls.crt` and `tls.key`, see
  [Mounted files](../operations/certificates.md#mounted-files)).

```sh
ACRE_INPUT="$HOME/.acre-secrets"   # absolute path on the Docker host, outside the source tree
install -d -m 0700 "$ACRE_INPUT"
```

- Use regular files, not symlinks. The directory and any private keys must not be readable by group or others.
- The directory is mounted read-only. At startup the supervisor copies only the files it recognizes (`tls.crt`,
  `tls.key`, `graph-*.pfx`, `graph-*.p12`) into a private tmpfs, so the web user can read them without access to host
  files.

## Run the container

Run this command again whenever a guide asks you to replace the container:

```sh
docker run -d \
  --name acre \
  --restart unless-stopped \
  --stop-timeout 120 \
  --read-only \
  --security-opt no-new-privileges=true \
  --tmpfs /run/acre:rw,nosuid,nodev,noexec,mode=0700 \
  --tmpfs /tmp:rw,nosuid,nodev,noexec,mode=1777 \
  --mount type=volume,source="$ACRE_VOLUME",target=/var/lib/acre \
  --publish 443:8443 \
  "$ACRE_IMAGE"
```

With an [input directory](#optional-input-directory), add this line before `--publish`:

```sh
  --mount type=bind,source="$ACRE_INPUT",target=/run/acre-input,readonly \
```

| Option | Why |
| --- | --- |
| `--read-only`, `--tmpfs` | The container file system is immutable; only `/run/acre` and `/tmp` are writable in memory. |
| `--security-opt no-new-privileges=true` | Processes cannot gain privileges after start. |
| `--mount type=volume,...,target=/var/lib/acre` | PostgreSQL data and the Data Protection key ring. Must be a **named, persistent volume**. |
| `--mount type=bind,...,target=/run/acre-input,readonly` | Optional: Entra certificates or an HTTPS certificate from the host. |
| `--stop-timeout 120` | Gives the app and worker time to stop before PostgreSQL shuts down. |
| `--publish 443:8443` | The only port Acre listens on. |

Notes:

- Use a **named, persistent volume**, not the container layer, an anonymous volume or a tmpfs. The supervisor checks
  the mount and rejects memory file systems.
- Run **one** container per volume. Its `postgres/` and `keys/` directories have separate owners and mode `0700`.
- Do **not** use `--user`: only the supervisor needs root, to set permissions, switch users and signal the services.
- Do not set endpoint, database or Data Protection settings yourself; the container configures them.
- If the host cannot publish port 443, use `--publish 8443:8443` and include `:8443` in the browser URL and in the
  public HTTPS address in the settings.

## Docker Compose

The same container as a `compose.yaml`:

```yaml
services:
  acre:
    image: ghcr.io/eliasthecactus/acre:1.13.2
    container_name: acre
    restart: unless-stopped
    stop_grace_period: 120s
    read_only: true
    security_opt:
      - no-new-privileges=true
    tmpfs:
      - /run/acre:rw,nosuid,nodev,noexec,mode=0700
      - /tmp:rw,nosuid,nodev,noexec,mode=1777
    volumes:
      - acre-data:/var/lib/acre
      # - /absolute/path/to/acre-secrets:/run/acre-input:ro
    ports:
      - "443:8443"

volumes:
  acre-data:
    name: acre-data
```

Start it with `docker compose up -d`. With the names above, the backup script and the commands in this documentation
work unchanged (`ACRE_VOLUME=acre-data`). If you already have a volume, enter its name under `name:`; a different name
starts an empty Acre. Never run `docker compose down -v`: it deletes the volume with all data.

## Check that it runs

```sh
docker logs --tail 100 acre
docker inspect --format '{{.State.Health.Status}}' acre
docker port acre
curl --fail --silent --show-error https://acre.example.com/health/ready
```

Until setup is done, Acre serves a self-signed setup certificate, so use `curl --insecure` for this first check.
Afterwards, install Acre's root (or the root of the CA that issued your uploaded certificate) on operator and reviewer
devices, or test with `curl --cacert /path/to/root.crt`. See [Monitoring](../operations/monitoring.md) for what the health check
covers.

## Next steps

- [First-time setup](first-setup.md): create the administrator and secure the account.
- [Certificates and trust](../operations/certificates.md): distribute Acre's root or upload your own certificate, and
  upload your enterprise CA for LDAPS and SMTP.
- [Backup and restore](../operations/backup-restore.md): schedule backups before you go live.
