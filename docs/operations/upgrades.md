# Upgrades and releases

## Upgrade

1. Read the [release notes](https://github.com/eliasthecactus/acre/releases) for application and PostgreSQL changes.
   Pull the new exact tag or digest.
2. Stop the container and take a fresh [backup](backup-restore.md) with the **old** image. During a planned upgrade,
   leave the container stopped instead of running the backup's final `docker start`.
3. Test the upgrade on a restored copy without network access. Keep the old image and the archive.
4. Remove the stopped container and run the new image with the **same volume**:

    ```sh
    docker rm acre
    ACRE_IMAGE=ghcr.io/eliasthecactus/acre:1.11.0
    # run the docker run command from the installation
    ```

    The new version reuses the PostgreSQL data and the key ring and applies its database migrations before it opens
    HTTPS.
5. Check readiness, the external certificate, sign-in and the integrations. The footer of the administration pages
   shows the running version and links to its release notes.

### With Docker Compose

`docker compose up -d` replaces the container and keeps the volume, but makes no backup. Take one in between:

1. Enter the new exact tag under `image:` in `compose.yaml` and download it:

    ```sh
    docker compose pull
    ```

2. Stop Acre:

    ```sh
    docker compose stop
    ```

3. Take a [cold backup](backup-restore.md#cold-backup) with the **old** image in `ACRE_IMAGE`. Leave out its last
   line, `docker start acre`.
4. Start the new version:

    ```sh
    docker compose up -d
    ```

With an exact tag, `docker compose pull` alone changes nothing: the version is in the file. You can skip versions; the
new one applies all database migrations in between.

> [!TIP]
> **Start without sending mail**
>
> Add `Acre__PauseMail=true` to the container's environment for the first start after an upgrade or restore. Acre
> then sends nothing until you remove the variable and restart. Check the queue under *Activity → Mail delivery*
> first, and discard it there if it holds mail you do not want to send.

## Roll back

Do not point an old version at a database that a newer version migrated. To roll back, restore the pre-upgrade
archive to a **fresh** volume and run the old image. Decisions and deliveries made after the upgrade are lost;
reconcile before resuming service.

## PostgreSQL major versions

PostgreSQL major upgrades are **never automatic**. The supervisor refuses a data directory with a different
`PG_VERSION` before it starts PostgreSQL. Keep the original volume unchanged and use a separate, tested procedure:

- `pg_upgrade` on a copy, or
- a logical dump and restore into a separately initialized target with `acre_migrate` as database owner and the same
  runtime grants.

Keep the paired Data Protection keys, the peer role names and the socket-only setup. Validate the target before
starting Acre. A physical tar archive is not a cross-major backup format. See the
[PostgreSQL upgrade documentation](https://www.postgresql.org/docs/current/upgrading.html).

## Publishing a release

Releases are built by `.github/workflows/release.yml` when a version tag is pushed:

```sh
git tag -a v1.11.0 -m 'Acre v1.11.0'
git push origin refs/tags/v1.11.0
```

The workflow publishes the image for Linux amd64 and arm64 and creates a GitHub Release with generated notes and the
image digest. For `v1.11.0` it pushes these tags to `ghcr.io/<owner>/<repo>`:

- `1.11.0` and `v1.11.0`: the exact release. The application and the OCI version label use the version without `v`.
- `1.11`: only if it is the newest patch release of 1.10.
- `latest`: only if it is the newest release overall, so a patch for an older line never moves it back.

A tag such as `v1.11.0-rc.1` creates a prerelease and gets only its exact tags. `+` build metadata is not supported in
Docker tags. Do not move or reuse release tags; deploy by digest for exact reproducibility.

The workflow uses `GITHUB_TOKEN` with content and package write permissions. Restrict who can push tags, and check the
package visibility after the first publish: a public repository does not make its container package public.
