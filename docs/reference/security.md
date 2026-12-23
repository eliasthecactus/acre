# Security model

## Principles

- **Read-only toward directories.** Acre never writes to AD DS or Entra ID. It needs only a plain domain user or four
  read-only Graph application permissions, and a fifth only if you want
  [sign-in dates from Entra ID](../guide/entra-id.md#optional-sign-in-dates). Sending through Exchange Online uses a separate application, which can be
  limited to one mailbox.
- **Fail closed.** Membership that cannot be read is incomplete, not empty. An owner that cannot be verified blocks the
  review instead of rerouting it. Unencrypted LDAP is not supported, and certificate validation cannot be disabled.
- **Least privilege at runtime.** The app, the migrations and PostgreSQL run as separate unprivileged identities in a
  read-only container. PostgreSQL listens only on a Unix socket.

## Console access

- Two roles: **administrators** may do everything, **maintainers** run the reviews but cannot open or change settings,
  directory sources or users. The server checks the role on every page and action, and a page without a declared role is
  open to administrators only. A changed role applies from the next request.
- Signing in requires a password (at least 14 characters) and, if the account has one, a TOTP authenticator; recovery
  codes are one-time. Two-factor sign-in is optional per account. Adding it needs the password, removing it needs the
  password and a current or recovery code.
- With [single sign-on](../operations/single-sign-on.md), people sign in at Microsoft Entra ID, Keycloak or authentik: OpenID Connect with an
  authorization code, PKCE, state and nonce. Acre checks the signature, issuer, audience and lifetime of the token
  and identifies people by the ID at the provider, never by address. Tokens signed with the shared secret are refused. Groups
  are asked again about every 15 minutes: live from Microsoft Graph, or by renewing the tokens at Keycloak and authentik. Without a confirmation, access ends after one hour.
- With Active Directory or LDAP, people enter their directory password in Acre. It is checked over TLS on a connection of its
  own and never stored or logged. Passwords of local accounts are never sent to a directory. People and groups are identified by
  their permanent ID, and Acre stops after 5 wrong passwords for a person within 15 minutes.
- Local accounts never use single sign-on, and one local administrator always remains.
- Ten failed sign-ins lock the account for 15 minutes. Sessions expire after eight hours.
- The session cookie is `__Host-` prefixed, `Secure`, `HttpOnly` and `SameSite=Lax`. All forms carry anti-forgery
  tokens.
- Everyone has their own account. Nobody sets a password for someone else: new and reset accounts get a
  one-time link that expires after 24 hours. Changing a password, adding or removing an authenticator,
  resetting or removing an account ends the affected sessions at once. See [Users and roles](../operations/administrators.md).
- Sign-ins, rejected sign-ins and sign-outs are in the audit log with the client address.
- Setup is open only until the first administrator exists. Recovery requires shell access to the Docker host.
- Optionally, the console, its sign-in and the setup answer only from allowed networks; elsewhere they return `404`.
  Behind a reverse proxy, `X-Forwarded-For` counts only from trusted proxies. See
  [Administration access](../operations/admin-access.md).

## Reviewer access

- Reviewers do not have accounts. Each invitation carries a random 256-bit token, stored only as a SHA-256 hash.
- Links are revoked when a review is reissued, rerouted, superseded or closed, and when a new snapshot version is
  sent.
- Links to the fallback mailbox only work for someone signed in to the console as an administrator or maintainer.
- A reviewer sees only the review item and snapshot of their own review.

## Data protection

- Directory passwords, client secrets, certificate passwords, secrets and refresh tokens of sign-in providers, the passwords of directory reading accounts, SMTP credentials, the Exchange Online credential and pending invitation tokens are
  encrypted with the ASP.NET Core Data Protection key ring stored in the volume.
- The private keys of the HTTPS certificate (Acre's root, the server certificate and a pending signing request) are
  stored in the database, encrypted with the same key ring. Acre's root carries a critical name constraint, so it can
  only vouch for the public host name. Passwords of uploaded PFX files are not stored.
- Outgoing connections to domain controllers and Microsoft Graph always use TLS. SMTP uses TLS unless an administrator
  explicitly chooses *Unencrypted* for an internal relay; that mode refuses relay credentials and is audited.
- Certificate authorities uploaded under *Trusted CAs* are public certificates; uploads with a private key are
  rejected. They extend, but never replace, the container's public trust store, and never override the host name check.
- Graph private keys and mounted HTTPS files stay in the read-only input directory on the host and are staged to a
  private tmpfs. They are never stored in the database.
- The audit log is append-only: the database rejects updates to audit rows.
- Each decision stores the client IP address it came from, as evidence of who decided. It is deleted with the review
  after the retention period.
- Closed reviews, snapshots and audit events are deleted after the retention period.

## HTTP hardening

Every response carries:

| Header | Value |
| --- | --- |
| `Content-Security-Policy` | `default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'` |
| `Strict-Transport-Security` | HSTS enabled |
| `Referrer-Policy` | `no-referrer` (review tokens never leak via referrer) |
| `X-Content-Type-Options` | `nosniff` |
| `Cache-Control` | `no-store` (brand assets are cached by version) |

- No inline scripts or styles; all assets, fonts and icons are served by Acre itself. No external CDNs.
- Sign-in, setup and review pages are rate limited per client address (18 and 90 requests per minute), behind
  trusted proxies per browser.
- Uploaded SVG logos are parsed and rejected if they contain scripts, event handlers, embedded HTML or external
  references, and are served with a sandboxing Content Security Policy.
- CSV exports neutralize spreadsheet formulas.

## Reporting a vulnerability

Please report security issues privately through
[GitHub security advisories](https://github.com/eliasthecactus/acre/security/advisories/new) instead of opening a
public issue.
