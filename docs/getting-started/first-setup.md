# First-time setup

## The setup page

Open `https://acre.example.com/` right after the first start. Until setup is done, Acre serves a self-signed setup
certificate, so the browser warns once. Until an administrator exists, every page leads to the setup:

![Setup page](../assets/screens/setup.png)

| Field | Meaning |
| --- | --- |
| **Application name** | Shown in the console, on review pages and in emails. You can change it later under *Settings → Branding*. |
| **Organization language** | Used for alert digests, the fallback mailbox and owners whose directory language Acre does not support. |
| **Time zone** | The default time zone for schedules and for times shown in the console. Your browser's zone is preselected. |
| **Email and password** | The administrator account. The password needs at least 14 characters. |
| **Public HTTPS address** | The address owners use to open review links, for example `https://acre.example.com`, including the port if it is not 443. Acre issues its HTTPS certificate for this host name right after setup. |
| **Fallback mailbox** | Receives reviews that cannot be routed to an owner, and alert digests. Defaults to the administrator email. |

> [!WARNING]
> **Setup is open to the first visitor**
>
> Acre does not use a setup token. Until the first administrator exists, anyone who can reach the instance can
> complete setup and become the administrator. Keep the instance reachable only from a trusted network, or do not
> publish the port to other hosts, until you have finished this step.
>
> Setup closes for good once the administrator is created. It cannot be reopened from the web; use
> [Administrator recovery](../operations/admin-recovery.md) to regain access.

## Two-factor authentication

Right after setup, Acre offers to add an authenticator app (TOTP). Scan the QR code or enter the key manually, then
confirm with a code. This is optional: choose **Skip for now** to continue without it. You can add or remove it later
under **Your account**. We recommend it, because otherwise only the password protects full access to Acre.

![Authenticator enrollment](../assets/screens/enroll.png)

Acre then shows **one-time recovery codes**. Store them in a password manager or an access-controlled offline vault.
If the authenticator is unavailable, sign in with the password and one unused recovery code at the second-factor
prompt. Each code works once.

Sessions last up to eight hours. After ten failed
sign-ins, the account is locked for 15 minutes.

Add a second administrator under **Settings → Users** soon, so a lost password or authenticator does not lock everyone
out. See [Users and roles](../operations/administrators.md).

## HTTPS certificate

Right after setup, Acre replaces the setup certificate with one from its own certificate authority for the public
address, without a restart. To get rid of the browser warning, either

- download the root under *Settings → HTTPS certificate* and install it on the devices that open Acre, or
- upload a certificate from your own or a public CA, or create a signing request for your CA on the same page.

See [Certificates and trust](../operations/certificates.md#https-certificate).

## Getting started list

The dashboard tracks the remaining steps:

1. **Two-factor sign-in** (optional): add an authenticator to your account.
2. **Email delivery**: set up SMTP or Exchange Online and send a successful test to the fallback mailbox. See
   [Email delivery](../guide/email.md).
3. **Directory connection**: add a source, test it and wait for the first complete synchronization. See
   [Directory sources](../guide/directories.md).
4. **Branding** (optional): name, colours and logo. See [Branding](../guide/branding.md).

Never reset the database just to recover access; use [Administrator recovery](../operations/admin-recovery.md).
