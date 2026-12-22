# Administration access and reverse proxies

Acre can limit its administration to the networks you name. Requests from anywhere else get a plain `404` response,
as if the pages did not exist, so the sign-in page cannot even be tried from outside.

| Limited | Always reachable |
| --- | --- |
| The console (`/Admin`), its sign-in and enrolment (`/Account`), the initial setup (`/Setup`) | The owner portal and the links in review mails (`/Review`), `/health/ready`, stylesheets, scripts and brand images |

Owners keep opening their links from home or on the road. Only administrators need to be in an allowed network.

## Allow networks

1. Open **Settings → Access**. The card *This request* shows the address Acre sees for your browser, and the
   connection it arrived on.
2. Under **Allowed networks for the administration**, enter addresses or CIDR ranges, one per line. Text after `#`
   is a comment:

    ```text
    10.20.0.0/16        # office
    10.99.0.0/24        # VPN pool
    2001:db8:1200::/48
    ```

3. Save. Acre refuses a list that does not contain your own address, so you cannot lock yourself out with the form.
   The change applies from the next request, without a restart, and appears in the activity log with the ranges.

An empty list allows every network, as before. Rejected requests are logged as a warning with the client address, at
most once per address every 15 minutes.

> [!WARNING]
> **Check the address Acre sees first**
>
> Without a reverse proxy, Docker usually keeps the browser's IPv4 address. Two setups replace it with an address of
> Docker itself, such as `172.17.0.1`: connections over **IPv6** to a published port, and **Docker Desktop**. Then
> every browser looks the same, and the list cannot tell them apart. Check *This request* from two different
> machines before you rely on the list.

## Behind a reverse proxy

Behind a reverse proxy, every connection comes from the proxy. The proxy writes the browser's address into the
`X-Forwarded-For` header, and Acre believes that header only from the proxies you trust.

1. Open **Settings → Access** through the proxy. If the proxy already sends the header, an info box names the address
   the request came from: that is your proxy.
2. Enter that address under **Trusted reverse proxies** together with your networks, and save. *Your address* now
   shows the browser's address, and *Connection from* is marked *Trusted proxy*.

Acre reads `X-Forwarded-For` from the right: it skips trusted proxies and takes the first address that is not one.
Anything a browser puts into the header itself stays further left and is ignored. The same address also drives the
rate limits of the sign-in and review pages, which otherwise count all users behind the proxy as one.

> [!CAUTION]
> **Trust only your proxies**
>
> Every address in *Trusted reverse proxies* can claim any client address. Enter the proxy's own address, not a
> whole Docker or server network that other containers or a published port share. Give the proxy a fixed address
> if it runs in Docker (see the compose example below).

### What the proxy needs

- **HTTPS to Acre.** Acre only listens on HTTPS port 8443. The proxy connects with `https://`.
- **Verify Acre's certificate.** If Acre uses its own certificate authority, give the proxy the root
  (`acre-root-ca.crt` from **Settings → HTTPS certificate**) and the public host name as server name. A certificate
  from your own CA works the same way with its root.
- **Append `X-Forwarded-For`.** All common proxies can; most do by default.
- **Uploads up to 2 MB.** Logos may be 1 MB; some proxies limit request bodies to less.
- **No TLS passthrough.** A proxy that forwards the TLS stream without decrypting it cannot add the header, and Acre
  does not read the PROXY protocol. Acre then sees only the proxy, so list the networks of the proxy's clients there.

Do not publish Acre's port on the host when the proxy reaches it over a Docker network: browsers then only get in
through the proxy.

### Docker Compose with a fixed proxy address

```yaml
services:
  proxy:
    image: nginx:1.27
    ports: ["443:443"]
    networks:
      edge:
        ipv4_address: 172.30.0.10   # enter this under "Trusted reverse proxies"
  acre:
    image: ghcr.io/eliasthecactus/acre:1.2.0
    # no "ports:", only the proxy reaches Acre
    networks: [edge]
    # ... volume, read_only, tmpfs and the rest as in the installation

networks:
  edge:
    ipam:
      config:
        - subnet: 172.30.0.0/24
```

### nginx

```nginx
server {
    listen 443 ssl;
    server_name acre.example.org;
    # ssl_certificate ... for the public name
    client_max_body_size 2m;

    location / {
        proxy_pass https://acre:8443;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_ssl_server_name on;
        proxy_ssl_name acre.example.org;
        proxy_ssl_verify on;
        proxy_ssl_trusted_certificate /etc/nginx/acre-root-ca.crt;
    }
}
```

*Nginx Proxy Manager* sends the header by default. Choose the scheme `https`, the forward host `acre` and the port
`8443`. It does not verify the certificate of Acre.

### Traefik

Labels on the Acre service:

```yaml
labels:
  - traefik.enable=true
  - traefik.http.routers.acre.rule=Host(`acre.example.org`)
  - traefik.http.routers.acre.tls=true
  - traefik.http.services.acre.loadbalancer.server.port=8443
  - traefik.http.services.acre.loadbalancer.server.scheme=https
  - traefik.http.services.acre.loadbalancer.serverstransport=acre@file
```

And in a dynamic configuration file:

```yaml
http:
  serversTransports:
    acre:
      serverName: acre.example.org
      rootCAs:
        - /etc/traefik/acre-root-ca.crt
```

Traefik sets `X-Forwarded-For` by default. Its `forwardedHeaders.trustedIPs` only matters if another proxy sits in
front of Traefik.

### Caddy

```caddyfile
acre.example.org {
    request_body {
        max_size 2MB
    }
    reverse_proxy https://acre:8443 {
        transport http {
            tls_server_name acre.example.org
            tls_trust_pool file /etc/caddy/acre-root-ca.crt
        }
    }
}
```

Caddy sets `X-Forwarded-For` by default. Before Caddy 2.8, use `tls_trusted_ca_certs` instead of `tls_trust_pool`.

### HAProxy

```haproxy
backend acre
    option forwardfor
    server acre acre:8443 ssl verify required ca-file /etc/haproxy/acre-root-ca.crt sni str(acre.example.org)
```

## Locked out

If a changed network or proxy keeps you out, start Acre once with the list switched off:

```yaml
    environment:
      Acre__IgnoreAdminNetworks: "true"
```

```sh
docker compose up -d
```

Correct the list under **Settings → Access**, which shows a warning while the variable is set. Then remove the
variable and run `docker compose up -d` again.
