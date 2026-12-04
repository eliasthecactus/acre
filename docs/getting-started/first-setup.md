# First-time setup

## The setup page

Open `https://acre.example.com/` right after the first start. Until an administrator exists, every page leads to
the setup:

![Setup page](../assets/screens/setup.png)

| Field | Meaning |
| --- | --- |
| **Application name** | Shown in the console, on review pages and in emails. You can change it later under *Settings → Branding*. |
| **Organization language** | Used for alert digests, the fallback mailbox and owners whose directory language Acre does not support. |
| **Time zone** | The default time zone for schedules and for times shown in the console. Your browser's zone is preselected. |
| **Email and password** | The administrator account. The password needs at least 14 characters. |
| **Public HTTPS address** | The address owners use to open review links, for example `https://acre.example.com`. It must match the certificate's host name and port. |
| **Fallback mailbox** | Receives reviews that cannot be routed to an owner, and alert digests. Defaults to the administrator email. |

!!! warning "Setup is open to the first visitor"
    Acre does not use a setup token. Until the first administrator exists, anyone who can reach the instance can
    complete setup and become the administrator. Keep the instance reachable only from a trusted network, or do not
    publish the port to other hosts, until you have finished this step.

    Setup closes for good once the administrator is created. It cannot be reopened from the web; use
    [Administrator recovery](../operations/admin-recovery.md) to regain access.

## Two-factor authentication

Right after setup, Acre asks you to enroll an authenticator app (TOTP). Scan the QR code or enter the key manually,
then confirm with a code.

![Authenticator enrollment](../assets/screens/enroll.png)

Acre then shows **one-time recovery codes**. Store them in a password manager or an access-controlled offline vault.
If the authenticator is unavailable, sign in with the password and one unused recovery code at the second-factor
prompt. Each code works once.

The administrator console requires a sign-in with two factors. Sessions last up to eight hours. After ten failed
sign-ins, the account is locked for 15 minutes.

## Getting started list

The dashboard tracks the remaining steps:

1. **Administrator with two-factor sign-in**: done after enrollment.
2. **Email delivery**: configure SMTP and send a successful test to the fallback mailbox. See
   [Email delivery](../guide/email.md).
3. **Directory connection**: add a source, test it and wait for the first complete synchronization. See
   [Directory sources](../guide/directories.md).
4. **Branding** (optional): name, colours and logo. See [Branding](../guide/branding.md).

Never reset the database just to recover access; use [Administrator recovery](../operations/admin-recovery.md).
