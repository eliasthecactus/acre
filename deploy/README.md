# Run Acre with Docker

Acre, its hosted worker, and PostgreSQL 16 run in one Linux container. No external database, reverse proxy, or .NET SDK is needed at runtime. PostgreSQL has no TCP listener; publish only the HTTPS port. The app runs as `app` (UID 1654) and talks to PostgreSQL as `acre_app` over a group-restricted Unix socket. A different unprivileged identity applies EF migrations before the app starts. Neither application role is a PostgreSQL superuser.

## Prepare and start

Use a Docker host with reliable storage, DNS, and time synchronization. Arrange outbound access from Acre to your chosen domain controllers, Microsoft identity and Graph endpoints, and SMTP relay. Set up DNS for the public or internal hostname reviewers will use; the TLS certificate must cover that hostname. Limit inbound traffic to the intended users and networks.

Pick an exact version or digest from the GitHub Releases page. Replace `owner/repo` and the example tag below with the published image reference. For a private package, sign in to `ghcr.io` with credentials that have package read access before pulling. Published releases support Linux on amd64 and arm64.

```sh
ACRE_IMAGE=ghcr.io/owner/repo:v0.1.0
ACRE_VOLUME=acre-data
ACRE_INPUT="$HOME/.acre-secrets" # absolute path on the Docker host, outside the source tree

docker pull "$ACRE_IMAGE"
docker volume create "$ACRE_VOLUME"

install -d -m 0700 "$ACRE_INPUT"
install -m 0644 /path/to/fullchain.pem "$ACRE_INPUT/tls.crt"
install -m 0600 /path/to/private-key.pem "$ACRE_INPUT/tls.key"
```

To deploy from a source checkout instead, set `ACRE_IMAGE=acre:local` and replace `docker pull "$ACRE_IMAGE"` with `docker build --pull -t "$ACRE_IMAGE" .`. An unversioned local image identifies itself as `0.0.0-dev`.

Use a PEM certificate file with the leaf first, followed by any intermediates, and an unencrypted matching PEM private key protected by the filesystem. Use regular files rather than symlinks. The input directory, key, and any Graph private key files must not be accessible to group or other users. The directory is mounted read-only. At startup the supervisor stages only the recognized files into a private tmpfs so the web user can read them without granting it access to host files. Do not pass secrets in environment variables or build arguments.

Run this command again whenever this guide calls for replacing the container; change the variables for a different image or volume:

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

Use a **named, persistent volume**, not the writable container layer, an anonymous volume, or a tmpfs. The supervisor verifies the `/var/lib/acre` mount and rejects memory filesystems; Linux does not expose the Docker volume name to the container. Use one running Acre container per volume. Its `postgres/` and `keys/` directories have separate owners and mode `0700`. Do not run with `--user`: only the supervisor needs root to set permissions, switch users, and signal the two services. Do not supply separate endpoint, database or Data Protection settings; the container sets those itself. On a host that cannot publish port 443, use `--publish 8443:8443`, and include `:8443` in the browser and canonical URLs.

Wait for readiness, then check external TLS without bypassing certificate validation:

```sh
docker logs --tail 100 acre
docker inspect --format '{{.State.Health.Status}}' acre
docker port acre
curl --fail --silent --show-error https://acre.example.com/health/ready
```

For a private issuer, install its CA on operator and reviewer devices or use `curl --cacert /path/to/issuer-root.crt` on the verification command. The internal Docker check deliberately uses loopback HTTPS without hostname/CA validation, and requires HTTP `200` from `/health/ready`. The endpoint reports ready only if the app is listening, it can access PostgreSQL, and the worker heartbeat is current. Docker records `unhealthy` but does not restart solely on that status; alert on it and review the logs. If initialization or migrations fail, or either runtime process exits unexpectedly, the supervisor exits nonzero and Docker's restart policy applies. For planned stops use `docker stop -t 120 acre`; the app and worker are stopped before PostgreSQL.

### Initial administration and MFA recovery

1. Open `https://acre.example.com/` right after the first start and follow the setup flow: name the application, pick the organization language and time zone, create the administrator, and confirm the public HTTPS address and the fallback and alert mailbox (it defaults to the administrator email). The public address must match the hostname and port reviewers use; it is the base of the links in review emails.

   **Setup is open to the first visitor.** Until the first administrator exists, anyone who can reach the instance can complete setup and become the administrator. Keep the instance reachable only from a trusted network (or do not publish the port to other hosts) until you have finished this step. Setup closes for good once the administrator is created; it cannot be reopened from the web.
2. Enroll a TOTP authenticator and store the one-time recovery codes in a password manager or a separate, access-controlled offline recovery vault. Verify a normal MFA sign-in before proceeding. With the administrator password and one unused recovery code, choose the recovery-code option at the second-factor prompt if the authenticator is unavailable. Treat the used code as consumed.
3. Configure and test the SMTP transport using the fallback mailbox, then configure and test the directory sources. The dashboard's getting-started list tracks these steps and shows failures and missing directory permissions. SMTP acceptance does not guarantee inbox delivery. Never reset the database just to recover access.
4. Optionally, open **Settings → Branding** to set the application name, brand colour, neutral tone, typeface, corner style, support contact, logo (with an optional dark-mode variant) and the square icon used as favicon. The branding applies to the console, the review pages and the HTML emails. Emails embed PNG, JPEG or WebP logos; with an SVG logo they show the name instead. Uploaded SVG files must not contain scripts or external references.

To rotate the administrator credentials or recover when the password, authenticator, or all recovery codes are lost, a trusted Docker host operator can run this command against the running deployment:

```sh
docker exec --user app -it \
  -e 'ConnectionStrings__Acre=Host=/run/acre/postgres;Port=5432;Database=acre;Username=acre_app;SSL Mode=Disable' \
  -e 'Acre__DataProtectionPath=/var/lib/acre/keys' \
  acre dotnet /opt/acre/Acre.dll --recover-admin
```

Use an interactive terminal and enter the administrator email and a new password twice when prompted. The password is not echoed; do not pass it as an argument or environment variable. The command revokes the existing administrator sessions and recovery codes and resets the authenticator. Sign in with the new password, enroll an authenticator again, and store the new recovery codes in the vault. This does not reopen setup. Restrict Docker access to trusted operators; it grants control of the deployment.

### Languages

Acre ships in English and German (Swiss conventions). Each person can switch the language of the pages in the display menu (which also offers light, dark or system appearance); the choice is kept in a cookie, and without one the browser's preferred language is used, then the organization language. Review invitations and reminders use the owner's preferred language from the directory (`preferredLanguage`) when Acre supports it, otherwise the organization language. Alert digests, mail to the fallback mailbox and SMTP tests use the organization language. The recovery command uses the language of the operator's terminal (`LANG`). Times are shown in the default time zone.

## Certificate and integration maintenance

- **HTTPS renewal:** Obtain a new certificate with the same valid hostname and a matching key. Install both as temporary files in the private input directory, then rename them to `tls.crt` and `tls.key` before restarting Acre with `docker restart -t 120 acre`. The running app retains the previous staged files until restart. Check both Docker health and the externally trusted `curl` request afterward. Do not modify the data volume or the key ring to renew an HTTPS certificate. Monitor certificate expiry from outside the container.
- **AD DS and SMTP trust:** Use the DNS name on the server's certificate. For AD use LDAPS or mandatory StartTLS, and install the enterprise CA in the container if it is not already trusted. For SMTP use implicit TLS or mandatory STARTTLS with a trusted relay. Do not disable certificate validation. Acre validates both connections with the .NET TLS stack against the container's system trust store (`/etc/ssl/certs`), so an enterprise CA must be added there, as described below. For each AD source, the global catalog option (on by default for new sources) uses port 3269 with LDAPS or 3268 with StartTLS on the same host to identify members from other domains of the forest; the certificate must be valid for that host on those ports too. Add one source per AD domain: members from another domain are followed through that domain's source, and reviews of groups that contain them wait until it is configured and synchronized.
- **Entra credentials:** Upload the public certificate to the Entra application registration. Install the matching RSA PKCS#12 private container as, for example, `$ACRE_INPUT/graph-corporate.pfx` with mode `0600`. Use a distinct `graph-*.pfx` or `graph-*.p12` filename for each credential. Restart Acre, set the Entra certificate path to `/run/acre/secrets/graph-corporate.pfx`, and supply its password in the Entra secret setting if required. Without a certificate path, that setting holds the tenant client secret instead. For rotation, register the new public certificate before removing the old one, stage the replacement with a new filename, restart, update the settings, and test before withdrawing the old credential. Remove the previous private file and restart to clear its staged copy.
- **Bind and relay passwords:** Rotate credentials at the provider and in the matching Acre settings, then test the integration before retiring the old credentials if the provider permits overlap. After changing SMTP or the fallback mailbox, run a fresh SMTP test. The Data Protection ring is needed to decrypt the application's stored credentials; replacing it is not credential rotation.

To add private roots without replacing the public CA bundle, put only the approved public CA certificates (`.crt`, PEM, one certificate per file) in a separate build context, then build a derivative image and use it as `ACRE_IMAGE`:

```sh
ACRE_TRUST="$HOME/.acre-trust" # contains only public CA .crt files, no private keys
ACRE_TRUST_IMAGE=acre:local-trust
docker build --build-arg "BASE_IMAGE=$ACRE_IMAGE" -t "$ACRE_TRUST_IMAGE" -f - "$ACRE_TRUST" <<'DOCKERFILE'
ARG BASE_IMAGE
FROM ${BASE_IMAGE}
COPY *.crt /usr/local/share/ca-certificates/
RUN update-ca-certificates
DOCKERFILE
ACRE_IMAGE=$ACRE_TRUST_IMAGE
```

Rebuild the derivative image whenever the source image or trust roots change. Deploy updated trust before the issuing CA switches; remove a retired CA after the overlap period.

## Backup and restore

Schedule backups and practice restoring them. Use encrypted storage for the data volume and keep archives encrypted and tightly restricted; directory membership, persistent credentials, and authentication data are sensitive. Back up `postgres/` **and** `keys/` together: the database cannot replace the key ring. Separately vault the HTTPS and Graph private keys, passwords and recovery details needed to reissue integrations, administrator login and unused MFA recovery codes, any private roots, and deployment settings. Save the image version or digest, the platform architecture, and the PostgreSQL major version with the backup. Keep the corresponding image and platform available for recovery.

The following is a **cold physical backup**, so the app is briefly offline and the volume is copied only after PostgreSQL has shut down. Set `ACRE_BACKUPS` to a protected directory on encrypted storage. Do not run another container against the volume during this procedure.

```sh
ACRE_BACKUPS=/path/to/protected/encrypted/storage
archive="$ACRE_BACKUPS/acre-$(date -u +%Y%m%dT%H%M%SZ).tar.gz"
umask 077
if docker stop -t 120 acre &&
  [ "$(docker inspect --format '{{.State.ExitCode}}' acre)" = 0 ] &&
  docker run --rm --network none --entrypoint /bin/tar \
    --mount type=volume,source="$ACRE_VOLUME",target=/var/lib/acre,readonly \
    "$ACRE_IMAGE" -C /var/lib/acre -czf - . > "$archive.part" &&
  mv "$archive.part" "$archive"; then
  printf 'Backup written to %s\n' "$archive"
else
  printf '%s\n' 'Backup failed; check the stop status and Docker logs.' >&2
fi
docker start acre
```

Check that the final file exists and verify/trial-restore it; a `.part` file is not a backup. For a restore, stop any production instance to avoid concurrent activity. Choose a **new** volume name not previously used, set `ACRE_IMAGE` to the image that created the archive on the same platform, and set `archive` to its path. Restore numeric owners and modes:

```sh
ACRE_VOLUME=acre-data-restored-1
if docker volume inspect "$ACRE_VOLUME" >/dev/null 2>&1; then
  printf '%s\n' 'Choose a fresh volume name; do not overwrite an existing deployment.' >&2
else
  docker volume create "$ACRE_VOLUME" &&
    docker run --rm -i --network none --entrypoint /bin/tar \
      --mount type=volume,source="$ACRE_VOLUME",target=/var/lib/acre \
      "$ACRE_IMAGE" --numeric-owner -C /var/lib/acre -xpzf - < "$archive"
fi
```

Restore or reissue the required input certificates and private keys. For a test restore, omit `--publish` and use `--network none` when starting the restored copy so it cannot deliver queued mail or access external directories. Docker health still checks loopback and the local PostgreSQL socket. For production, remove the old stopped container with `docker rm acre` (do not remove its volume), then use the original run command with the restored volume and inputs. Confirm health, admin/MFA sign-in, directory connection tests, and SMTP. Reconcile any reviews or outbox jobs whose state reverted since the backup before relying on delivery history; old backed-up credentials or invitation state may have changed since the archive.

Initialization occurs only on an empty volume. If it was interrupted, the volume keeps a `.initializing` marker and the supervisor refuses to start it. Preserve the failed volume for inspection. If it was demonstrably a first deployment that never initialized successfully, start with a different empty named volume after resolving the failure. For any existing installation, recover a known-good paired backup instead of removing the marker or letting the app generate new keys.

## Upgrade and roll back

1. Read the GitHub Release notes for application and PostgreSQL changes. Pull the new exact tag or digest and rebuild your trust derivative if you use one. For a security rebuild from source, use `docker build --pull --no-cache -t "$ACRE_IMAGE" .` with a new local tag.
2. Stop the live container and take a fresh paired backup; during a planned upgrade leave the old container stopped instead of running the backup procedure's final `docker start`. Use the **old** image to take the backup. Test the upgrade on a restored copy without external networking. Keep the old image and archive.
3. For a compatible PostgreSQL major version, remove the stopped container, then run the replacement with the **same volume** and the new image tag. It reuses PostgreSQL data and the key ring and applies its EF migrations before opening HTTPS. Check readiness and verify the external certificate, login, and integrations.
4. If application rollback is required after a migration, restore the pre-upgrade archive to a fresh volume and run the old image. Do not point an old binary at a database changed by a newer migration. Rolling back data can discard post-upgrade decisions or reintroduce old outbox state; reconcile before resuming service.

**PostgreSQL major upgrades are never automatic.** The supervisor refuses mismatched `PG_VERSION` values before it starts PostgreSQL. Keep the original volume unchanged and use a separate, tested PostgreSQL upgrade procedure for the source and target majors. A DBA can use `pg_upgrade` on a copy, or log out all writers and perform a logical dump/restore to a separately initialized target with `acre_migrate` as database owner and the same runtime grants. Keep the paired Data Protection keys, peer role names, and socket-only setup. Validate the target before starting Acre and its application migrations; a physical tar archive is not a cross-major backup format. See the [PostgreSQL upgrade documentation](https://www.postgresql.org/docs/current/upgrading.html).

## Publishing a release

From a release-ready commit in the GitHub repository, push an annotated version tag, for example:

```sh
git tag -a v0.1.0 -m 'Acre v0.1.0'
git push origin refs/tags/v0.1.0
```

`.github/workflows/release.yml` publishes `ghcr.io/<owner>/<repo>:v0.1.0` for Linux amd64 and arm64 and creates a GitHub Release with generated notes and the image digest. The application and OCI version label use the tag without the leading `v`. A tag such as `v0.2.0-rc.1` creates a prerelease; `+` build metadata is not supported in Docker tags. There is no floating `latest` image. Do not move or reuse release tags; use the recorded digest for an exact deployment.

The workflow uses `GITHUB_TOKEN` with repository content and package write permissions. Ensure organization policy allows publication, restrict who can push release tags, and check GHCR package visibility after the first publish; a public repository does not automatically make its container package public.
