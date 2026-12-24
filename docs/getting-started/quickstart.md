# Quick start

This page gets a test instance running in a few minutes. For production, follow [Installation](installation.md),
which explains every option and the hardening behind it.

## Requirements

- A Linux Docker host (amd64 or arm64) with persistent storage.
- A DNS name for Acre. Acre creates its HTTPS certificate itself; you can upload your own later.
- Outbound access to your domain controllers or to Microsoft Graph, and to an SMTP relay or Exchange Online.

## 1. Pull the image and create a volume

```sh
ACRE_IMAGE=ghcr.io/eliasthecactus/acre:1.13.2   # pick a release from the GitHub Releases page
ACRE_VOLUME=acre-data

docker pull "$ACRE_IMAGE"
docker volume create "$ACRE_VOLUME"
```

> [!TIP]
> **Build from source instead**
>
> Without a published image, build one from a checkout: `docker build --pull -t acre:local .` and set
> `ACRE_IMAGE=acre:local`.

## 2. Start the container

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

Wait until it is healthy:

```sh
docker inspect --format '{{.State.Health.Status}}' acre
curl --fail --insecure https://acre.example.com/health/ready
```

## 3. Finish the setup in the browser

Open `https://acre.example.com/`. Until setup is done, Acre uses a self-signed setup certificate, so the browser
warns once; continue to the site. The first visitor sees the setup page:

1. Name the application, choose the organization language and time zone.
2. Create the administrator account (password with at least 14 characters).
3. Confirm the public HTTPS address and the fallback mailbox.
4. Optionally add an authenticator app and store the recovery codes.

Acre then switches to a certificate from its own authority for the public address, without a restart. Download its
root under *Settings → HTTPS certificate* and install it on your devices, or upload a certificate from your own CA
there. See [Certificates](../operations/certificates.md#https-certificate).

> [!WARNING]
> **Setup is open until the first administrator exists**
>
> Anyone who can reach the instance before you finish can become its administrator. Keep it on a trusted network
> until setup is done. Afterwards setup is closed for good. See [First-time setup](first-setup.md).

## 4. Connect email and a directory

The dashboard's *Getting started* list walks you through the rest:

1. **Email delivery:** enter your SMTP relay or Exchange Online in *Settings → Email delivery* and send a test message to the fallback
   mailbox. See [Email delivery](../guide/email.md).
2. **Directory:** create a read-only account with the [Active Directory](../guide/active-directory.md) or
   [Entra ID](../guide/entra-id.md) guide, add the source under *Directories* and choose **Save and test**.
3. **Owners:** assign owners to review items or folders. See
   [Review items, folders and owners](../guide/organization.md).
4. **Schedule:** check the global schedule in *Settings → Review schedule*. See [Review schedules](../guide/schedules.md).

That's it: the first reviews go out at the next scheduled occurrence, or start one manually on any review item.
