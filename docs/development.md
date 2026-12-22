# Development

Acre is an ASP.NET Core Razor Pages application on .NET 10 with Entity Framework Core and PostgreSQL. The UI uses
[Tabler](https://tabler.io/), Tom Select and the Inter font, all vendored into `wwwroot/lib`.

## Prerequisites

- .NET SDK 10 (a newer SDK works with `DOTNET_ROLL_FORWARD=Major`)
- PostgreSQL 16 client and server tools (`initdb`, `pg_ctl`, `psql`) on the `PATH`
- OpenSSL
- Node.js, only to rebuild the vendored UI assets

## Run locally

```sh
tools/run-local.sh
```

The script creates a private PostgreSQL cluster and a data protection key ring under `.dev/` (ignored by Git),
builds the app, applies the migrations and serves it on `https://localhost:5443`. Open the setup page to create the
first administrator; with `https://localhost:5443` as the public address, Acre then issues its certificate for
`localhost` from its own root, which you can download under *Settings → HTTPS certificate* and trust locally. Stop it with `Ctrl+C`; PostgreSQL is stopped with it.

## Build and test

```sh
dotnet build
dotnet test tests/Acre.Tests
```

Warnings are errors. The tests cover scheduling, CSV export, branding sanitizing, mail rendering, distinguished name
parsing and the localization rules (key parity, placeholders, Swiss German conventions, and that every key used in
code exists).

## Database migrations

The EF Core tool is pinned in `dotnet-tools.json`:

```sh
dotnet tool restore
dotnet tool run dotnet-ef migrations add <Name> -o Data/Migrations
```

Migrations are applied by `Acre.dll --migrate` as a separate identity before the app starts. Never edit a migration
that has been released.

## UI assets and icons

Libraries and the icon table are vendored, not loaded from a CDN. After changing a version in
`tools/assets/package.json` or adding an icon to `tools/assets/build.mjs`:

```sh
cd tools/assets
npm ci
npm run build
```

Icons are used with the tag helper `<icon name="..."/>`; only icons listed in `build.mjs` are available.

## Conventions

- **No inline scripts or styles.** The Content Security Policy forbids them. Put CSS in `wwwroot/site.css` and
  behavior in `wwwroot/js/site.js`, wired through `data-*` attributes.
- **Every text is localized.** Add keys to both `Localization/Resources/en.json` and `de.json`. German follows Swiss
  conventions: no ß, no en or em dashes, straight quotes.
- **Errors are user errors.** Expected failures throw `UserError` with a localized message; they reach the UI and the
  audit log in the reader's language.
- **Fail closed.** If data cannot be verified, block instead of guessing.

## Project layout

| Folder | Content |
| --- | --- |
| `Administration/` | Administrator use cases behind the console |
| `Audit/` | Append-only audit log |
| `Data/` | EF Core model, entities and migrations |
| `Directory/` | AD DS (LDAP) and Entra ID (Microsoft Graph) connectors and sync |
| `Infrastructure/` | Background worker, secret encryption, recovery command |
| `Localization/` | Text lookup, cultures and resource files |
| `Notifications/` | Sending through SMTP or Exchange Online, mail templates and outbox |
| `Organization/` | Review items, owners, schedules |
| `Pages/` | Razor Pages: console (`Admin/`), review, setup, account |
| `Reviews/` | Review lifecycle, snapshots and decisions |
| `Web/` | Branding, icons, time zones, setup guides, UI helpers |
| `deploy/` | Container entrypoint and PostgreSQL configuration |
| `docs/` | This documentation, also shown inside Acre |
| `tests/` | xUnit tests |
| `tools/` | Local run script and asset build |

## Documentation

The Markdown files in `docs/` are used twice: they are built into Acre and shown under **Documentation**, and
`.github/workflows/docs.yml` publishes them on GitHub Pages with VitePress on every push to `main` that touches `docs/`.
`docs/nav.json` holds the sections and the page order for both. To preview the site locally (Node.js 20 or later):

```sh
cd docs
npm ci
npm run dev
```

Write plain Markdown that both show the same way; the tests check it:

- Every page is listed once in `docs/nav.json` and has one `#` title.
- No HTML and no front matter. Placeholders such as `<host>` belong in code.
- Callouts are written as `> [!NOTE]`, `[!TIP]`, `[!WARNING]` or `[!CAUTION]`.
- Links to other pages are relative and end in `.md`.
