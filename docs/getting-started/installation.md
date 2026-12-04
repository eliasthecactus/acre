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
  `login.microsoftonline.com` and `graph.microsoft.com`, and to your SMTP relay.
- Create a DNS name that owners will use to open their review links. The TLS certificate must cover it.
- Limit inbound traffic to the intended users and networks.

## Choose an image

Pick an exact version or digest from the [GitHub Releases](https://github.com/eliasthecactus/acre/releases) page.
There is no floating `latest` tag.

```sh
ACRE_IMAGE=ghcr.io/eliasthecactus/acre:v0.1.0
ACRE_VOLUME=acre-data
ACRE_INPUT="$HOME/.acre-secrets"   # absolute path on the Docker host, outside the source tree

docker pull "$ACRE_IMAGE"
docker volume create "$ACRE_VOLUME"
```

For a private package, sign in to `ghcr.io` with credentials that can read packages before pulling.

To deploy from a source checkout instead, set `ACRE_IMAGE=acre:local` and replace `docker pull` with:

```sh
docker build --pull -t "$ACRE_IMAGE" .
```

An unversioned local image identifies itself as `0.0.0-dev`.

## Provide the certificate

```sh
install -d -m 0700 "$ACRE_INPUT"
install -m 0644 /path/to/fullchain.pem "$ACRE_INPUT/tls.crt"
install -m 0600 /path/to/private-key.pem "$ACRE_INPUT/tls.key"
```

- `tls.crt`: PEM, leaf certificate first, followed by any intermediates.
- `tls.key`: the matching **unencrypted** PEM private key, protected by the file system.
- Use regular files, not symlinks. The directory, the key and any Graph private keys must not be readable by group or
  others.

The directory is mounted read-only. At startup the supervisor copies only the files it recognizes (`tls.crt`,
`tls.key`, `graph-*.pfx`, `graph-*.p12`) into a private tmpfs, so the web user can read them without access to host
files.

!!! danger "No secrets in environment variables"
    Do not pass secrets as environment variables or build arguments. Passwords for directories and SMTP are entered
    in the web console and stored encrypted.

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
  --mount type=bind,source="$ACRE_INPUT",target=/run/acre-input,readonly \
  --publish 443:8443 \
  "$ACRE_IMAGE"
```

| Option | Why |
| --- | --- |
| `--read-only`, `--tmpfs` | The container file system is immutable; only `/run/acre` and `/tmp` are writable in memory. |
| `--security-opt no-new-privileges=true` | Processes cannot gain privileges after start. |
| `--mount type=volume,...,target=/var/lib/acre` | PostgreSQL data and the Data Protection key ring. Must be a **named, persistent volume**. |
| `--mount type=bind,...,target=/run/acre-input,readonly` | Certificates and private keys from the host. |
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

## Check that it runs

```sh
docker logs --tail 100 acre
docker inspect --format '{{.State.Health.Status}}' acre
docker port acre
curl --fail --silent --show-error https://acre.example.com/health/ready
```

For a private certificate authority, install its root on operator and reviewer devices, or test with
`curl --cacert /path/to/issuer-root.crt`. See [Monitoring](../operations/monitoring.md) for what the health check
covers.

## Next steps

- [First-time setup](first-setup.md): create the administrator and secure the account.
- [Certificates and trust](../operations/certificates.md): add an enterprise CA for LDAPS or SMTP.
- [Backup and restore](../operations/backup-restore.md): schedule backups before you go live.
