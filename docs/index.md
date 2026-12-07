---
hide:
  - navigation
---

# Acre

**Self-hosted access reviews for Active Directory and Microsoft Entra ID groups, Abacus, Delinea Secret Server and d.velop.**

Acre asks the people who own a review item (a group, a role or a permission) whether its members are still right.
It reads membership from your directories and applications, sends each owner a personal review link on a schedule you choose, records their decision and
keeps an audit trail of everything that happened. It never writes to a directory.

![Acre dashboard](assets/screens/dashboard.png)

<div class="grid cards" markdown>

-   :material-rocket-launch-outline: **Quick start**

    ---

    Run Acre with one Docker command and finish the setup in your browser.

    [:octicons-arrow-right-24: Quick start](getting-started/quickstart.md)

-   :material-server-network: **Connect a directory**

    ---

    Step-by-step guides for a least-privilege account in Active Directory, Microsoft Entra ID, Abacus, Secret
    Server or d.velop.

    [:octicons-arrow-right-24: Directory sources](guide/directories.md)

-   :material-clipboard-check-outline: **Run reviews**

    ---

    Owners, folders, schedules, reminders, fallback routing and how decisions are resolved.

    [:octicons-arrow-right-24: Running reviews](guide/reviews.md)

-   :material-shield-lock-outline: **Operate it safely**

    ---

    Certificates, backups, upgrades, monitoring and the security model.

    [:octicons-arrow-right-24: Operations](operations/certificates.md)

</div>

## What Acre does

- **Reads, never writes.** Acre synchronizes groups, users, devices and service principals from AD DS (LDAPS or
  StartTLS) and Microsoft Entra ID (Microsoft Graph, application permissions). It needs only read access.
- **Reviews by the right person.** Each review item gets an owner, either directly or inherited from a platform folder.
  Acre checks the owner live in the directory before every invitation and routes to a fallback mailbox when the owner
  is missing, disabled or has no address.
- **Snapshots, not guesses.** A review shows the direct and effective (nested) membership as it was captured.
  Membership that cannot be read completely is marked incomplete and the review waits, instead of showing an empty
  member list.
- **Schedules and reminders.** Weekly, monthly or every N days, with a response window and a reminder. Each review item
  can override or pause the global schedule. Manual reviews are always possible.
- **Simple for reviewers.** Each owner gets one email for all due review items, opens a personal link, confirms the
  correct review items together and reports problems per review item. No account, no sign-in, no training.
- **Audit and alerts.** Every change, decision and delivery outcome is recorded in an append-only audit log. Problems
  raise alerts in the console and in an email digest. The activity log can be filtered, sorted and exported as CSV.
- **Your look.** Name, colour, logo, typeface and corner style apply to the console, the review pages and the HTML
  emails.
- **Swiss German and English.** Every page and email is translated; each reviewer gets mail in their directory
  language.
- **One container.** The app, its background worker and PostgreSQL run in one hardened, read-only container.

## Screenshots

=== "Directories"

    ![Directory sources with test buttons](assets/screens/integrations.png)

=== "Activity"

    ![Activity log with filters, sorting and CSV export](assets/screens/activity.png)

=== "Branding"

    ![Branding settings](assets/screens/branding.png)

=== "Email"

    ![Email delivery with test emails](assets/screens/email.png)

=== "Dark mode"

    ![Dashboard in dark mode](assets/screens/dashboard-dark.png)

## License

Acre is open source under the [MIT License](https://github.com/eliasthecactus/acre/blob/main/LICENSE).
