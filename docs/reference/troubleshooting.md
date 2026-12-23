# Troubleshooting

Every error Acre reports is shown in your language at the place where it happens: on the source card after a test,
in alerts, and in **Activity**. This page explains the common ones.

## Active Directory

| Message | Cause and fix |
| --- | --- |
| *Enter the domain controller, search base and bind identity.* | A required field is empty. |
| *The TLS connection to the domain controller failed.* | The transport security does not match the port (LDAPS 636, StartTLS 389), or the connection was cut. Check with `openssl s_client` from the container ([network tools](#network-tools)). |
| *The server certificate, issued by ..., is not trusted.* | Upload the root of that CA under *Settings → Trusted CAs* ([Certificates](../operations/certificates.md#enterprise-ca-for-ldaps-and-smtp)). Applies to domain controllers and the SMTP relay. |
| *The server certificate is not issued for ..., but for ...* | Enter one of the names on the certificate as the host, not an IP address or another alias. |
| *Acre could not connect to the domain controller.* | DNS or firewall. Test with `openssl s_client -connect dc01:636` from the Docker host. |
| *The domain controller rejected the bind identity or password.* | Wrong UPN or password, account disabled, locked or expired. |
| *The search base must be the root of the domain served by this domain controller.* | Use the domain's distinguished name, for example `DC=corp,DC=example,DC=com`, not an OU. |
| *The bind identity cannot read the account attributes Acre needs.* | The account cannot read `primaryGroupID` or `userAccountControl`. Use a normal domain user without restrictive deny entries. |
| *The directory referred the request to another server.* | The domain controller belongs to another domain. Use a DC of the domain in the search base. |
| *The directory did not return this group's members, and the bind identity cannot confirm the group is empty.* | The group restricts reading `member`. Grant read access to that attribute ([guide](../guide/active-directory.md#groups-with-hidden-members)). |
| *The stored bind password cannot be decrypted.* | The Data Protection key ring changed (for example after restoring only the database). Enter the password again, and restore `keys/` with `postgres/` in future. |

## Microsoft Entra ID

| Message | Cause and fix |
| --- | --- |
| *Enter the tenant ID and application (client) ID.* | Both must be GUIDs. |
| *Configure a certificate or a client secret.* | Neither a certificate path nor a secret is set. |
| *Microsoft Entra rejected the application credentials.* | Wrong secret, expired secret, or the certificate is not uploaded to this app registration. |
| *The mounted certificate cannot be read or has expired.* | Check the path under `/run/acre/secrets/`, the file name pattern `graph-*.pfx`, the password and the expiry. Restart after adding a file. |
| *The certificate must contain an RSA private key.* | Create the certificate with `-newkey rsa:3072` as in the guide. |
| *The application lacks a required Microsoft Graph permission.* | A permission is missing or admin consent was not granted. Repeat [step 3](../guide/entra-id.md#step-3-grant-read-only-permissions). |
| *This group hides its membership, and it could not be read.* | `Member.Read.Hidden` is missing. |
| *Sign-in dates cannot be read.* | The optional permission `AuditLog.Read.All`, its admin consent or the Entra ID P1 or P2 licence is missing. See [sign-in dates](../guide/entra-id.md#optional-sign-in-dates), or turn the option off on the source. |
| *Microsoft Graph throttled the requests.* | Temporary. Acre retries later. |

## Email

| Message | Cause and fix |
| --- | --- |
| *SMTP is not configured.* | Save a server and a sender mailbox. |
| *The name ... cannot be resolved from the container.* | The container uses Docker's DNS, which may differ from the host's. Check with `docker exec acre dig <name>` and fix the DNS of the Docker host or network. |
| *... refused the connection on port ...* | Nothing listens on that port, or the relay rejects the Docker host. Check with `docker exec acre nc -zv <host> <port>`. |
| *... is not reachable on port ...* | Firewall or routing from the Docker host. |
| *The server on port ... did not answer with TLS.* | Implicit TLS was selected for a STARTTLS port. Choose STARTTLS for 587 and 25, implicit TLS for 465. |
| *The SMTP server on port ... does not offer STARTTLS.* | The relay accepts only unencrypted SMTP on that port. Enable TLS on the relay, use its TLS port, or, for a relay in a trusted network, choose *Unencrypted* ([Email delivery](../guide/email.md)). |
| *Unencrypted SMTP works only without relay credentials.* | Remove the relay credentials (*Remove the configured relay credentials*) or choose TLS. |
| *The SMTP server did not respond in time. Port 465 usually expects implicit TLS ...* | STARTTLS was selected for port 465. Choose implicit TLS. |
| *The SMTP server only offers outdated TLS versions ...* | Enable TLS 1.2 or later on the relay. |
| *The server certificate, issued by ..., is not trusted.* | Upload the relay's root CA under *Settings → Trusted CAs*. |
| *The server certificate is not issued for ..., but for ...* | Enter one of the names on the certificate as the SMTP host. |
| *The TLS connection to the SMTP server failed: ...* | The technical reason follows the colon. Check the relay with `openssl s_client` from the container. |
| *The SMTP server rejected the relay credentials.* | Wrong username or password, or the relay does not allow this authentication. |
| *The SMTP server rejected the message (status ...).* | The relay refused the sender or recipient. Check relay permissions and the sender address. |

For Exchange Online ([setup](../guide/exchange-online.md)):

| Message | Cause and fix |
| --- | --- |
| *Exchange Online did not allow Acre to send as ...* | The role assignment is missing, its scope does not contain the mailbox, or it is less than two hours old. Check it with `Test-ServicePrincipalAuthorization` ([step 3](../guide/exchange-online.md#step-3-allow-it-to-send-as-this-mailbox)). |
| *Exchange Online has no usable mailbox ...* | Enter the user principal name, not an alias. The mailbox must be in Exchange Online, not on premises. |
| *Microsoft Entra rejected the application credentials.* | The client secret or certificate is wrong or expired, or belongs to another application. |
| *Exchange Online asked Acre to send more slowly.* | Temporary. The mail stays in the queue. |
| *Exchange Online could not take the message right now.* | Temporary. Acre retries later. |

## Reviews

| Situation | Explanation |
| --- | --- |
| *Owners cannot be checked in ...* | Live owner checks against that source fail (network, firewall, credentials, throttling). Reviews use the last successful check for 24 hours; decisions wait until checks work. Check the source's connection test. |
| A review stays **Blocked** | The snapshot is incomplete or too old, or the owner could not be verified. The review's page shows the reason; check the source's sync and the owner's account. |
| The owner says the link does not work | The link expired (deadline plus one day) or a newer mail replaced it. Ask them to use the newest email, or choose *Send the review mail again* on a review's page. |
| A review went to the fallback mailbox | The review item is unowned or the owner is unusable. The review's page shows why. |
| Invitations are not sent at all | The SMTP acceptance test to the fallback mailbox has not succeeded with the current settings, or sending is paused (*Activity → Mail delivery*). |
| Sending paused itself | The mail brake stopped a flood to one recipient. *Activity → Mail delivery* names it. Check the queue, discard it if needed, then resume. |
| The invitation comes later than the send time | Expected: Acre waits 15 minutes after the first review is ready so all review items of the run come in one mail. |

## HTTPS certificate

| Message or symptom | Cause and fix |
| --- | --- |
| The browser warns about the certificate before setup | Expected: the setup certificate is self-signed. Continue to the site and finish setup. |
| The browser warns after setup | The device does not trust Acre's root yet. Download it under *Settings → HTTPS certificate* and install it as a trusted root, or upload a certificate from a CA your devices trust. |
| *The certificate does not cover ...* | The certificate's host names do not include the host of the public address. Issue it for that name, or check the public address in *Settings → General*. |
| *The private key does not belong to any certificate in the upload.* | The key file belongs to another certificate. Upload the matching key, or a PFX that contains both. |
| *The password is missing or wrong.* | Enter the password of the PFX file. |
| *The certificate is not valid for server authentication.* | Use a web server template; the extended key usage must include server authentication. |
| *The certificate was not issued for the pending request.* | The CA issued it for another CSR. Upload the certificate issued for the request downloaded from Acre. |
| The certificate is active, but its chain is incomplete | The intermediate certificate is missing. Upload the certificate again together with the intermediates (PFX or PEM with the full chain). |
| *The certificate comes from mounted files and cannot be changed here.* | `tls.crt` and `tls.key` are in the input directory. Replace them and restart, or remove both to manage the certificate in the console. |
| *The stored HTTPS certificate could not be decrypted ...* | The key ring was not restored with the database. Acre issued a new certificate from a new root; distribute that root, or upload your certificate again. |
| Acre is unreachable after a certificate change | Switch back with [`--reset-certificate`](../operations/certificates.md#locked-out-by-a-certificate). |

## Network tools

The container includes tools to check connections from where Acre runs, which can differ from the Docker host (DNS,
routing, proxies):

| Tool | Example |
| --- | --- |
| `ping` | `docker exec acre ping -c 3 dc01.corp.example.com` |
| `dig`, `nslookup` | `docker exec acre dig +short smtp.corp.example.com` |
| `nc` | `docker exec acre nc -zv smtp.corp.example.com 587` |
| `openssl s_client` | `docker exec acre openssl s_client -connect smtp.corp.example.com:587 -starttls smtp </dev/null` |
| `traceroute` | `docker exec acre traceroute smtp.corp.example.com` |
| `ip`, `ss` | `docker exec acre ip route` |

`openssl s_client` shows the certificate the server presents (`subject=`, `issuer=`). It checks only the container's
public CAs, so *unable to verify* is expected for an internal CA even after you uploaded it under *Trusted CAs*.

## Setup and access

| Situation | Explanation |
| --- | --- |
| *The Tab field is required* or other English validation messages | Fixed in current versions; upgrade. |
| The setup page is gone | Setup closes for good after the first administrator. Use [Administrator recovery](../operations/admin-recovery.md). |
| Too many requests (HTTP 429) | Sign-in, setup and review pages are rate limited per IP. Wait a minute. |
| The container does not start: `.initializing` | See [interrupted initialization](../operations/backup-restore.md#interrupted-initialization). |
| The container does not start: PostgreSQL version | A PostgreSQL major upgrade needs a manual procedure ([Upgrades](../operations/upgrades.md#postgresql-major-versions)). |
