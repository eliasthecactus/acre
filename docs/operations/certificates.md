# Certificates and trust

## HTTPS certificate

Acre serves HTTPS itself from `tls.crt` and `tls.key` in the input directory (see
[Installation](../getting-started/installation.md#provide-the-certificate)).

**Renewal:**

1. Obtain a new certificate for the same host name with a matching key.
2. Copy both into `$ACRE_INPUT` as temporary files, then rename them to `tls.crt` and `tls.key`.
3. Restart Acre: `docker restart -t 120 acre`. The running app keeps the previous files until it restarts.
4. Check the health status and an externally validated request:

    ```sh
    docker inspect --format '{{.State.Health.Status}}' acre
    curl --fail https://acre.example.com/health/ready
    ```

Do not touch the data volume or the key ring to renew a certificate. Monitor the expiry from outside the container.

## Enterprise CA for LDAPS and SMTP

Acre validates the certificates of domain controllers and SMTP relays against the container's system trust store
(`/etc/ssl/certs`). Certificate validation cannot be turned off. If your domain controllers or relay use an internal
CA, build a derivative image that adds it:

```sh
ACRE_TRUST="$HOME/.acre-trust"        # contains only public CA .crt files (PEM, one per file), no private keys
ACRE_TRUST_IMAGE=acre:local-trust
docker build --build-arg "BASE_IMAGE=$ACRE_IMAGE" -t "$ACRE_TRUST_IMAGE" -f - "$ACRE_TRUST" <<'DOCKERFILE'
ARG BASE_IMAGE
FROM ${BASE_IMAGE}
COPY *.crt /usr/local/share/ca-certificates/
RUN update-ca-certificates
DOCKERFILE
ACRE_IMAGE=$ACRE_TRUST_IMAGE
```

Then replace the container with the `docker run` command from the installation, using the new image.

- Rebuild the derivative whenever the base image or the CA changes.
- Deploy a new CA before the issuer switches; remove a retired CA after the overlap period.
- Use the DNS name on the server's certificate in the source and SMTP settings, not an IP address.
- With the global catalog option, the domain controller's certificate must also be valid on port 3269 (LDAPS) or 3268
  (StartTLS).

## Entra ID certificates

Graph certificates are PKCS#12 files (`graph-*.pfx` or `graph-*.p12`) in the input directory. They are staged to
`/run/acre/secrets/` at startup. See [Microsoft Entra ID](../guide/entra-id.md#rotate-the-certificate) for creation
and rotation.

## Stored passwords

Bind passwords, client secrets, certificate passwords and SMTP credentials are encrypted with the ASP.NET Core Data
Protection key ring in the volume's `keys/` directory. Rotate them at the provider and in the matching Acre settings,
then test before retiring the old credential. Replacing the key ring is not credential rotation: without it, stored
credentials cannot be decrypted.
