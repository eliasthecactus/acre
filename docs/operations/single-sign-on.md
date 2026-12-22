# Single sign-on

With single sign-on, people sign in to the console with their Microsoft account. You choose the Entra groups that may
enter and the role each group gives. Set it up under **Settings → Single sign-on**.

Single sign-on reuses an [Entra ID source](../guide/entra-id.md): the same app registration, the same certificate or
secret, and the groups that were synchronized. It needs no further application permissions.

## Local accounts stay separate

The accounts under [Users](administrators.md) keep signing in with their Acre password and are never sent to Microsoft,
even if their address is in the same domain. Someone who has both a local account and a Microsoft account with the same
address has two separate accounts, which are never linked.

Acre keeps at least one local administrator with a password. Use it when Entra is unavailable or something is set up
wrong.

## Step 1: Allow the sign-in in Entra

Copy the redirect address from **Settings → Single sign-on**. It is the public address of Acre followed by
`/Account/Callback`. Then add it to the app registration, either in the Entra admin center or with the Azure CLI.

In the admin center, open the app registration, choose **Authentication** and add the address for the platform **Web**.
Under **API permissions**, add the delegated Microsoft Graph permissions `openid`, `profile` and `email`, and grant admin
consent.

With the Azure CLI, using the variables from the [Entra guide](../guide/entra-id.md#step-2-register-the-application):

```bash
az ad app update --id "$APP_ID" --web-redirect-uris "https://acre.example.com/Account/Callback"
az ad app permission add --id "$APP_ID" --api 00000003-0000-0000-c000-000000000000 --api-permissions \
  37f7f235-527c-4136-accd-4a02d197296e=Scope \
  14dad69e-099b-42c9-810b-d002981feec1=Scope \
  64a6cdd6-aab1-4aaf-94b8-3cc8405e90d0=Scope
az ad app permission admin-consent --id "$APP_ID"
```

> [!NOTE]
> The first command replaces redirect addresses that are already registered. If the app has others, list them all.

## Step 2: Choose groups and roles

1. Synchronize the Entra source once, so its groups are known.
2. Search a group, choose the role and then **Add**. To change a role, add the group again with the other one.
3. Turn on **Allow sign-in with this source** and save.

- Members of nested groups count too.
- Whoever is in several groups gets the higher role.
- Without one of these groups there is no access.
- Groups with hidden membership need the application permission `Member.Read.Hidden`.

Test it in a private browser window while you stay signed in with your local account.

## How people sign in

The sign-in page asks for the email address first. A local account then gets the password step. Every other address goes to
Microsoft. **Sign in with Microsoft** skips the address.

If several Entra sources are on, enter the **Mail domains** of each source. Addresses in these domains go straight to that
source. Everyone else chooses one.

> [!NOTE]
> The sign-in page reveals whether an address belongs to a local account, because only those get a password step. If that
> matters to you, limit the console to [allowed networks](admin-access.md).

## Second factor

Microsoft decides about multi-factor sign-in on its side, for example with Conditional Access. To ask for a code from Acre
in addition, turn on **Also ask for Acre's own code**. People add an authenticator app at their next sign-in and then
need its code every time. Open sessions without it lose access at once.

If someone loses the device, choose **Reset 2FA** next to the person. The next sign-in sets up a new authenticator.

## When access ends

Acre asks Microsoft at every sign-in, and again about every 15 minutes while someone is signed in.

| What happened | When it applies |
| --- | --- |
| Account disabled or deleted, or removed from all groups in Entra | Within about 15 minutes, plus the time Entra needs itself |
| Moved to a group with another role in Entra | Within about 15 minutes, plus the time Entra needs itself |
| Group removed or role changed in Acre, single sign-on turned off, or source disabled | At once |
| Entra cannot be reached | Open sessions go on for up to one hour after the last confirmation |

A session ends after eight hours in any case. The page lists everyone who has signed in, with the role and the last
confirmation. People who have not signed in for longer than the retention period are removed from it.

## If it does not work

The person sees only a general message. The audit log under **Activity** shows the cause.

| Outcome | What to do |
| --- | --- |
| Microsoft shows `AADSTS50011` | The redirect address in the app registration differs from the one in Acre. |
| Rejected, in none of the groups | Add the person to a selected group in Entra. |
| Microsoft Entra rejected the application credentials | Check the certificate or secret with **Save and test** in the source. |
| This sign-in is no longer valid | Open Acre at its public address, not under another name, and start again. |
