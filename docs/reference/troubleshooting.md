# Troubleshooting

Every error Acre reports is shown in your language at the place where it happens: on the source card after a test,
in alerts, and in **Activity**. This page explains the common ones.

## Active Directory

| Message | Cause and fix |
| --- | --- |
| *Enter the domain controller, search base and bind identity.* | A required field is empty. |
| *The TLS connection to the domain controller failed.* | The certificate is not trusted, does not match the host name, or the transport security does not match the port (LDAPS 636, StartTLS 389). Add the CA ([Certificates](../operations/certificates.md)) and use the DNS name on the certificate. |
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
| *Microsoft Graph throttled the requests.* | Temporary. Acre retries later. |

## Email

| Message | Cause and fix |
| --- | --- |
| *SMTP is not configured.* | Save a server and a sender mailbox. |
| *Acre could not connect to the SMTP server.* | DNS, firewall, or wrong port. |
| *The SMTP server's TLS certificate was not accepted.* | Add the relay's CA ([Certificates](../operations/certificates.md)) and use the name on its certificate. |
| *The TLS connection to the SMTP server failed.* | The security mode does not match the port: implicit TLS usually 465, STARTTLS usually 587. |
| *The SMTP server rejected the relay credentials.* | Wrong username or password, or the relay does not allow this authentication. |
| *The SMTP server rejected the message (status ...).* | The relay refused the sender or recipient. Check relay permissions and the sender address. |

## Reviews

| Situation | Explanation |
| --- | --- |
| A review stays **Blocked** | The snapshot is incomplete or too old, or the owner could not be verified. The review's page shows the reason; check the source's sync and the owner's account. |
| The owner says the link does not work | The link was revoked (reissue, reroute, new snapshot, closed). Ask them to use the newest email, or reissue the review. |
| A review went to the fallback mailbox | The group is unowned or the owner is unusable. The review's page shows why. |
| Invitations are not sent at all | The SMTP acceptance test to the fallback mailbox has not succeeded with the current settings. |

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

## Setup and access

| Situation | Explanation |
| --- | --- |
| *The Tab field is required* or other English validation messages | Fixed in current versions; upgrade. |
| The setup page is gone | Setup closes for good after the first administrator. Use [Administrator recovery](../operations/admin-recovery.md). |
| Too many requests (HTTP 429) | Sign-in, setup and review pages are rate limited per IP. Wait a minute. |
| The container does not start: `.initializing` | See [interrupted initialization](../operations/backup-restore.md#interrupted-initialization). |
| The container does not start: PostgreSQL version | A PostgreSQL major upgrade needs a manual procedure ([Upgrades](../operations/upgrades.md#postgresql-major-versions)). |
