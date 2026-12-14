# Certificates and trust

## HTTPS certificate

Acre serves HTTPS itself and manages its certificate in the web console under **Settings → HTTPS certificate**.
Every change takes effect immediately, without a restart.

![HTTPS certificate settings](../assets/screens/certificate.png)

| Source | When |
| --- | --- |
| **Setup certificate** | First start. A self-signed certificate for `localhost`, the machine name and its IP addresses, only to reach the setup page. Your browser warns about it once. |
| **Acre certificate authority** | Default after setup. Issued from Acre's own root and renewed automatically. |
| **Uploaded** | A certificate from your own or a public certificate authority. |
| **Signed request** | A certificate your certificate authority issued for a signing request created in Acre. |
| **Mounted files** | `tls.crt` and `tls.key` in the input directory. They take precedence and lock the page. |

### Acre's own certificate authority

As soon as setup stores the public address, Acre creates a root certificate (ECDSA P-384, valid for 10 years) and
issues the server certificate from it (ECDSA P-256, valid for 397 days). The server certificate is renewed 30 days
before it expires, and when the host of the public address changes. Nothing has to be done for a renewal.

Browsers trust the certificate once the root is installed on the devices that open Acre:

1. Choose **Download root certificate** (`acre-root-ca.crt`).
2. Distribute it as a trusted root certification authority, for example with a group policy
   (*Computer Configuration → Policies → Windows Settings → Security Settings → Public Key Policies → Trusted Root
   Certification Authorities*), an Intune trusted certificate profile, or your MDM.
3. Open Acre again: the browser no longer warns.

The root carries a critical name constraint: it can only vouch for the host of the public address and for no IP
address. Even if its key were stolen, it could not be used to impersonate another website.

If you change the public address to another host name, Acre creates a new root for it right away, because the old
one cannot vouch for the new name. Distribute the new root before you announce the new address.

### Upload a certificate

Use this for a certificate from a public certificate authority or from your enterprise PKI when you already have the
private key.

| Format | Contents |
| --- | --- |
| PFX/P12 | Certificate, private key and intermediates, with the password. |
| PEM (`.pem`, `.crt`, `.cer`) | Certificate and intermediates; the key in the same file or as a separate PEM file. |
| DER, P7B | Certificate (and for P7B the intermediates); the key as a separate PEM file. |

Acre checks the upload before it activates it:

- The private key belongs to the certificate, and there is exactly one certificate with a key.
- The certificate is valid now and for at least one more day, and it is not a CA certificate.
- It covers the host of the public address (a wildcard covers exactly one label).
- It allows server authentication (extended key usage `serverAuth`).
- RSA with at least 2048 bits or ECDSA with at least 256 bits.

Intermediates in the upload are sent to browsers along with the certificate. If the issuer of the certificate is
missing, Acre activates it anyway but asks you to upload it again with the intermediates. The root itself is not
needed.

The password of a PFX file is only used to read it and is not stored.

### Create a signing request (CSR)

Use this with Active Directory Certificate Services or another CA when the private key should never leave Acre.

1. Under **Certificate signing request**, enter the host names (the host of the public address is required; the
   first becomes the common name), choose the key type and optionally the organization and country, then choose
   **Create request**.
2. Choose **Download request** (`acre.csr`) and have it signed with a web server template. With AD CS, for example:

    ```powershell
    certreq -submit -attrib "CertificateTemplate:WebServer" acre.csr acre.cer
    ```

3. Upload the issued certificate (PEM, DER or P7B, ideally with the intermediates) and choose **Activate**.

Only one request can be pending. **Discard request** deletes it together with its key; a certificate issued for it can
then no longer be used.

### Expiry and alerts

For uploaded and signed certificates, and for mounted files, Acre raises an alert on the dashboard and in the alert
digest 30 days before expiry, when the certificate has expired, and when it no longer covers the public address. Renew
by uploading the new certificate or completing a new request; the alert clears on its own.

Every change is recorded in **Activity**, including automatic renewals.

### Locked out by a certificate

If a certificate makes Acre unreachable, switch back to Acre's own certificate from the Docker host:

```sh
docker exec --user app \
  -e 'ConnectionStrings__Acre=Host=/run/acre/postgres;Port=5432;Database=acre;Username=acre_app;SSL Mode=Disable' \
  -e 'Acre__DataProtectionPath=/var/lib/acre/keys' \
  acre dotnet /opt/acre/Acre.dll --reset-certificate
```

The running server switches within five minutes; `docker restart -t 120 acre` applies it at once.

### Mounted files

You can still provide `tls.crt` (PEM, leaf first, then the intermediates) and `tls.key` (unencrypted PEM key) in the
input directory, for example when an external tool renews the certificate. Both files are required. They take
precedence over everything above; the page then shows the certificate but cannot change it. To renew, replace the
files and restart Acre. To manage the certificate in the console again, remove both files and restart.

### Storage

Private keys of the root, the server certificate and a pending request are stored in the database, encrypted with the
Data Protection key ring in the volume's `keys/` directory. Back up `postgres/` and `keys/` together. If the key ring
is lost, Acre cannot decrypt the stored certificate or its root: it creates a new root and a new certificate, and
raises an alert that stays open for a week. Devices must then trust the new root.

## Enterprise CA for LDAPS and SMTP

Acre validates the certificates of domain controllers, the SMTP relay and Microsoft Graph against the public
certificate authorities of the container. Certificate validation cannot be turned off. If your servers use an internal
CA, upload its root under **Settings → Trusted CAs**:

1. Export the root certificate of your CA (for AD CS, for example, `certutil -ca.cert root.cer`, or from the
   certificate's *Certification Path* tab in Windows).
2. Choose the file under **Add an authority** and **Upload**. PEM (several certificates in one file are fine), DER and
   P7B are accepted.
3. Test the source or send a test email again. Changes apply to the next connection, without a restart.

Notes:

- Upload intermediates as well if a server does not send them along with its certificate.
- A self-signed server certificate can be uploaded on its own; then exactly that certificate is trusted.
- Only public certificates are accepted, never private keys. Every upload and removal is recorded in **Activity**.
- An uploaded authority never overrides the host name check: use the DNS name on the server's certificate in the source
  and SMTP settings, not an IP address. The error message names the names on the certificate.
- Upload a new CA before the issuer switches; remove a retired CA after the overlap period.
- With the global catalog option, the domain controller's certificate must also be valid on port 3269 (LDAPS) or 3268
  (StartTLS).
- Uploaded authorities also apply to Microsoft Graph, for example behind a TLS-inspecting proxy.

To see what a server presents, use the [network tools](../reference/troubleshooting.md#network-tools) in the
container:

```sh
docker exec acre openssl s_client -connect smtp.corp.example.com:465 -servername smtp.corp.example.com </dev/null
```

## Entra ID certificates

Graph certificates are PKCS#12 files (`graph-*.pfx` or `graph-*.p12`) in the input directory (see
[Installation](../getting-started/installation.md#optional-input-directory)). They are staged to
`/run/acre/secrets/` at startup. See [Microsoft Entra ID](../guide/entra-id.md#rotate-the-certificate) for creation
and rotation.

## Stored passwords

Bind passwords, client secrets, certificate passwords and SMTP credentials are encrypted with the ASP.NET Core Data
Protection key ring in the volume's `keys/` directory. Rotate them at the provider and in the matching Acre settings,
then test before retiring the old credential. Replacing the key ring is not credential rotation: without it, stored
credentials cannot be decrypted.
