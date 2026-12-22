<div align="center">

# Acre

**Self-hosted access reviews for Active Directory and Microsoft Entra ID groups, Abacus, Delinea Secret Server and d.velop.**

[![License: MIT](https://img.shields.io/badge/license-MIT-0f766e.svg)](LICENSE)
[![Documentation](https://img.shields.io/badge/docs-eliasthecactus.github.io%2Facre-0f766e.svg)](https://eliasthecactus.github.io/acre/)
[![.NET 10](https://img.shields.io/badge/.NET-10-512bd4.svg)](https://dotnet.microsoft.com/)

[Documentation](https://eliasthecactus.github.io/acre/) ·
[Quick start](https://eliasthecactus.github.io/acre/getting-started/quickstart) ·
[Security model](https://eliasthecactus.github.io/acre/reference/security)

![Acre dashboard](docs/assets/screens/dashboard.png)

</div>

Acre asks the people who own a review item (a group, a role or a permission) whether its members are still right.
It reads membership from your directories and applications, sends each owner a personal review link on a schedule you choose, records the decision and keeps an
audit trail of everything that happened. **It never writes to a directory.**

## Features

- **Read-only directory sync.** AD DS over LDAPS or StartTLS, and Microsoft Entra ID through Microsoft Graph
  application permissions. Built-in step-by-step guides create a least-privilege account for each.
- **Application permissions too.** Abacus roles, user groups and administrators, Delinea Secret Server groups,
  roles, folder and secret permissions, and d.velop groups, administrators and repository permissions, with each
  account matched to its AD or Entra person.
- **The right reviewer.** Owners are set per review item or inherited from platform folders, verified live before
  every invitation, with a fallback mailbox for unowned review items.
- **Honest snapshots.** Reviews show direct and nested membership as captured. Incomplete data blocks a review
  instead of showing an empty member list.
- **Schedules and reminders.** Weekly, monthly or every N days, with per-item overrides, pauses and manual reviews.
- **No accounts for reviewers.** Owners open a link, see the members and choose *Approve* or *Report an issue*.
- **Audit, alerts and export.** Append-only audit log, alert digests, and an activity log you can filter, sort and
  export as CSV.
- **Administration only from your networks.** Optional IP allowlist for the console, also behind a reverse proxy;
  owners still open their links from anywhere.
- **Test buttons everywhere.** Test directory connections and send test or sample emails before going live.
- **Your branding.** Name, colour, logo, typeface and corners for the console, review pages and emails.
- **English and Swiss German**, light and dark mode.
- **One hardened container.** App, worker and PostgreSQL in one read-only container with a strict Content Security
  Policy and optional TOTP two-factor sign-in for the console.
- **Single sign-on** with Microsoft Entra ID, Keycloak, authentik, Active Directory and LDAP: you choose which groups give the administrator or the maintainer role.

<table>
  <tr>
    <td><img src="docs/assets/screens/integrations.png" alt="Directory sources with test buttons and setup guide"></td>
    <td><img src="docs/assets/screens/activity.png" alt="Activity log with filters and CSV export"></td>
  </tr>
  <tr>
    <td><img src="docs/assets/screens/groups.png" alt="Review items with effective owners"></td>
    <td><img src="docs/assets/screens/dashboard-dark.png" alt="Dashboard in dark mode"></td>
  </tr>
</table>

## Quick start

You need a Linux Docker host and a DNS name. Acre creates its HTTPS certificate itself.

```sh
ACRE_IMAGE=ghcr.io/eliasthecactus/acre:1.11.0   # or build it: docker build --pull -t acre:local .
docker volume create acre-data
```

Then start the container with the `docker run` command from the
[quick start](https://eliasthecactus.github.io/acre/getting-started/quickstart), open `https://<your-host>/`
and follow the setup: administrator account, a directory source, email delivery and your branding. Under
*Settings → HTTPS certificate* you download Acre's root for your devices, upload your own certificate or create a
signing request for your CA.

## Documentation

The full documentation lives at **<https://eliasthecactus.github.io/acre/>**, and inside Acre under *Documentation*, where
it matches the installed version. The pages are in [docs/](docs/index.md):

- [Installation](https://eliasthecactus.github.io/acre/getting-started/installation) and
  [first setup](https://eliasthecactus.github.io/acre/getting-started/first-setup)
- [Active Directory](https://eliasthecactus.github.io/acre/guide/active-directory) and
  [Microsoft Entra ID](https://eliasthecactus.github.io/acre/guide/entra-id) setup with least privilege
- [Abacus](https://eliasthecactus.github.io/acre/guide/abacus) and
  [Delinea Secret Server](https://eliasthecactus.github.io/acre/guide/secret-server) and
  [d.velop documents](https://eliasthecactus.github.io/acre/guide/dvelop) as review sources
- [Running reviews](https://eliasthecactus.github.io/acre/guide/reviews) and the
  [reviewer guide](https://eliasthecactus.github.io/acre/reviewers)
- [Backup and restore](https://eliasthecactus.github.io/acre/operations/backup-restore),
  [upgrades](https://eliasthecactus.github.io/acre/operations/upgrades) and
  [troubleshooting](https://eliasthecactus.github.io/acre/reference/troubleshooting)

## Roadmap

Nothing is planned at the moment. Future plans appear in the
[roadmap](https://eliasthecactus.github.io/acre/roadmap).

## Development

```sh
tools/run-local.sh            # local PostgreSQL + HTTPS on https://localhost:5443
dotnet test tests/Acre.Tests  # unit tests
```

See [Development](https://eliasthecactus.github.io/acre/development) for prerequisites, migrations, the asset
build and the project layout.

## Security

Please report vulnerabilities privately through
[GitHub security advisories](https://github.com/eliasthecactus/acre/security/advisories/new).

## License

Acre is released under the [MIT License](LICENSE).
