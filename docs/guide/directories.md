# Directory sources

Acre supports two kinds of directory sources:

| | Active Directory Domain Services | Microsoft Entra ID |
| --- | --- | --- |
| Protocol | LDAP over TLS (LDAPS or mandatory StartTLS) | Microsoft Graph v1.0 |
| Account | A plain domain user | An application with four read-only permissions |
| Credential | Password (simple bind over TLS) | Certificate (recommended) or client secret |
| Scope | One domain per source | One tenant per source |
| Guide | [Active Directory](active-directory.md) | [Microsoft Entra ID](entra-id.md) |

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

## Coverage and incomplete membership

Acre never treats "could not read" as "empty". A group whose members cannot be read completely is marked
**membership incomplete**, an alert names the problem, and reviews of that group wait. Typical causes:

- AD DS: the account cannot read the `member` attribute of a group with custom permissions.
- Entra ID: a group with hidden membership and no `Member.Read.Hidden` permission.
- Members from another AD domain whose source is not configured or not synchronized yet.

## Disable or remove a source

Turning a source off stops synchronization and cancels its active reviews. Its groups remain visible as
*Source disabled*. Owners from a disabled source can no longer be routed to.
