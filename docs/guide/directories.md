# Directory sources

Acre supports two kinds of directory sources:

| | Active Directory Domain Services | Microsoft Entra ID |
| --- | --- | --- |
| Protocol | LDAP over TLS (LDAPS or mandatory StartTLS) | Microsoft Graph v1.0 |
| Account | A plain domain user | An application with four read-only permissions |
| Credential | Password (simple bind over TLS) | Certificate (recommended) or client secret |
| Scope | One domain per source | One tenant per source |
| Guide | [Active Directory](active-directory.md) | [Microsoft Entra ID](entra-id.md) |

It also reads the permissions of three applications, so owners review who may use them:

| | Abacus | Delinea Secret Server | d.velop documents (d.3) |
| --- | --- | --- | --- |
| Protocol | User management REST API over HTTPS | REST API over HTTPS (on premises) | Identity provider SCIM over HTTPS (on premises or cloud) |
| Account | A service user with the user provisioning interface | An application account with a read-only role | A technical user without administrator rights |
| Credential | Client ID and client secret | Password | API key |
| Review items | Roles, user groups, administrative user classes | Groups, roles, folder permissions, secret permissions | Groups, administrators, repository permissions (cloud) |
| Guide | [Abacus](abacus.md) | [Secret Server](secret-server.md) | [d.velop](dvelop.md) |

![Directory sources](../assets/screens/integrations.png)

## Add a source

1. Create the least-privileged account with the guide for your directory. The same step-by-step guide, with commands
   to copy, is in Acre under **Directories → Setup guide** and on the form of a new source.
2. Open **Directories → Add a directory source**, choose the type and fill in the connection.
3. Choose **Save and test**. Acre saves the source and runs the connection test right away.
4. When the test succeeds, Acre queues the first synchronization. Wait until the card shows **Connected**.

## Test and synchronize

Each source card has two buttons:

- **Test connection** checks the saved settings: it signs in, reads the domain or tenant, one account and one group
  with its members. The result appears at the top of the page, with the directory's error message on failure. A
  successful test on an enabled source queues a synchronization.
- **Sync now** queues a synchronization immediately instead of waiting for the interval.

A source synchronizes only after a successful connection test. Changing the host, port, search base, bind identity,
tenant, client, certificate or secret requires a new test.

## Synchronization interval

*Sync interval (minutes)* controls how often Acre reads the source (1 to 43'200 minutes, default 60). Synchronization
is staged: a run that fails or is interrupted does not replace the last good inventory. The history of all runs is
under **Activity → Directory sync**.

A single failed run between good ones, for example a Microsoft Graph page that took too long, is shown on the source
card and in the history but raises no alert: the next run usually succeeds. Acre raises an alert when two runs in a
row fail, or when a source that never synchronized fails. A Graph request that times out (after 60 seconds), loses its
connection or meets a gateway error is tried twice more before it fails the run.

## Coverage and incomplete membership

Acre never treats "could not read" as "empty". A review item whose members cannot be read completely is
marked **membership incomplete**, an alert names the problem, and reviews of that review item wait. Typical causes:

- AD DS: the account cannot read the `member` attribute of a group with custom permissions.
- Entra ID: a group with hidden membership and no `Member.Read.Hidden` permission.
- Members from another AD domain whose source is not configured or not synchronized yet.

## Account details

For every user in AD and Entra ID, Acre also reads what helps to judge whether the account is still needed. An owner's
page shows it under **Account**, and so do the page of the [account](organization.md#accounts) and its reviews:

| | Active Directory | Entra ID |
| --- | --- | --- |
| Enabled or disabled | yes | yes |
| Last sign-in | yes, [up to 14 days behind](active-directory.md#what-acre-reads) | [optional](entra-id.md#optional-sign-in-dates) |
| Created | yes | yes, except for some accounts from before June 2018 |
| Expires | yes | Entra ID has no such date |

*None recorded* means that the directory knows of no sign-in. *Not read* means that Acre does not know.

AD does not record sign-ins to Microsoft 365 and other cloud services. For an AD account that is synchronized to Entra ID,
Acre therefore shows the later of the two sign-ins, if the Entra source reads [sign-in dates](entra-id.md#optional-sign-in-dates).

## Account matching for applications

Accounts in Abacus, Secret Server and d.velop belong to people who also have an Active Directory or Entra ID account. Acre
matches them so a reviewer sees who an application account belongs to and whether that person still works there:

1. By mail address, against users in enabled AD and Entra sources.
2. If no mail address matches, by sign-in name: the application's login (also the part after `DOMAIN\` or before `@`)
   against the AD `sAMAccountName` and the Entra `userPrincipalName`.

Active Directory wins when both match. The review page shows each matched account with its directory person, a red
**Disabled in …** badge when that person's directory account is disabled, and a yellow **No directory account** badge
when Acre found nobody. Both are reasons to look closely before approving.

## Disable or remove a source

Turning a source off stops synchronization and cancels its active reviews. Its review items remain visible as
*Source disabled*. Owners from a disabled source can no longer be routed to.
