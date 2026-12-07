# Backup and restore

Schedule backups and practice restoring them. Directory membership, credentials and authentication data are
sensitive: keep the volume and the archives on encrypted, tightly restricted storage.

## What to back up

| Item | Where | Why |
| --- | --- | --- |
| PostgreSQL data | volume `postgres/` | Settings, inventory, reviews, decisions, audit log, HTTPS certificates |
| Data Protection key ring | volume `keys/` | Decrypts stored credentials and sessions. **The database cannot replace it.** |
| Graph private keys, mounted `tls.key` | `$ACRE_INPUT` (vault separately), if used | Needed to reach Entra and to serve a mounted certificate |
| Administrator recovery codes, integration passwords | Your password vault | Access after a disaster |
| Image version or digest, architecture, PostgreSQL major version | Notes with the backup | Restore with the same image |

Always back up `postgres/` **and** `keys/` together, from the same moment.

## Membership exports

Independently of the volume backup, Acre saves a CSV of every review item with its effective owner and direct members
every night after 02.00 in the organization's time zone (the time zone of the global schedule). Find them under
*Settings → Exports*, where **Export now** makes one on demand and every export can be downloaded. Downloads are
recorded in **Activity**.

| Kept | Exports |
| --- | --- |
| Last week | Every export |
| Last month | One a week |
| Last six months | One every two weeks |
| Last two years | One a month |

The file has one row per review item and direct member (a review item without members gets one row without a member)
with these columns: review item, review item source, review item ID, folder, owner assignment (direct, inherited from a folder or none), owner,
owner mail, owner source, member, member type, member mail, member source and member ID. It is UTF-8 with a byte
order mark and uses the separator of the organization language (`;` for German), so it opens directly in Excel.

The exports are stored compressed in the database, so they are part of every volume backup and of a restore. They
show what the directory looked like, as Acre last synchronized it; they are not a way to restore the directory.

## Cold backup

This physical backup takes Acre offline briefly and copies the volume after PostgreSQL has shut down. Do not run
another container against the volume meanwhile.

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

Check that the final file exists and trial-restore it. A `.part` file is not a backup.

## Restore

1. Stop any production instance to avoid concurrent activity.
2. Choose a **new** volume name that was never used, set `ACRE_IMAGE` to the image that created the archive (same
   platform) and `archive` to its path.
3. Restore with numeric owners and modes:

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

4. Restore or reissue the input certificates and keys.
5. **Test restore:** start the copy without `--publish` and with `--network none`, so it cannot send queued mail or
   reach directories. The health check still works over loopback.
6. **Production restore:** remove the old stopped container with `docker rm acre` (keep its volume) and run the
   original `docker run` command with the restored volume.
7. Confirm health, administrator sign-in with two factors, directory connection tests and SMTP.

Reconcile reviews and outbox jobs whose state reverted since the backup before relying on the delivery history.

## Interrupted initialization

Initialization runs only on an empty volume. If it was interrupted, the volume keeps a `.initializing` marker and the
supervisor refuses to start. Keep the failed volume for inspection. If it was demonstrably a first deployment that
never initialized, start with a different empty volume after fixing the cause. For an existing installation, restore
a known-good backup instead of removing the marker.
