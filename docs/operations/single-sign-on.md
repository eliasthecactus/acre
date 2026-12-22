# Single sign-on

With single sign-on, people sign in to the console with their account at **Microsoft Entra ID**, **Keycloak**
or **authentik**, or with the password of a directory: **Active Directory** or another **LDAP** server. You choose the groups that may enter and the role each group gives. Set it up under
**Settings → Single sign-on**. Several providers can be on at the same time.

| | Microsoft Entra ID | Keycloak and authentik | Active Directory and LDAP |
| --- | --- | --- | --- |
| Set up as | [Directory source](../guide/entra-id.md), whose app registration and credential are reused | Provider on the settings page, only for signing in | Provider on the settings page, only for signing in |
| Password entered | At Microsoft | At the provider | In Acre, which checks it over TLS and does not store it |
| Groups | Chosen from the synchronized groups | Entered by name | Searched in the directory |
| Nested groups | Count too | Only direct membership counts | Count too |
| Renamed group | Keeps its role | Loses its role until you enter the new name | Keeps its role |

## Local accounts stay separate

The accounts under [Users](administrators.md) keep signing in with their Acre password and are never sent to a provider,
even if their address is in the same domain. Someone who has both a local account and one at a provider with the same address
has two separate accounts, which are never linked. The same is true for accounts at two providers.

Acre keeps at least one local administrator with a password. Use it when a provider is unavailable or something is set up
wrong.

## Redirect address

Microsoft Entra ID, Keycloak and authentik have to allow the redirect address shown on the settings page. It is the public address of Acre followed by
`/Account/Callback`. Directories do not need it.

## Connect Microsoft Entra ID

Single sign-on needs an [Entra ID source](../guide/entra-id.md) but no further application permissions.

Add the redirect address to the app registration, either in the Entra admin center or with the Azure CLI. Then synchronize
the source once, so its groups are known.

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

## Connect Keycloak

In the admin console of your realm:

1. Create a client of type **OpenID Connect**. Turn on **Client authentication** and leave **Standard flow** on.
2. Enter the redirect address under **Valid redirect URIs**.
3. Open the **Client scopes** tab of the client, then its dedicated scope (`<client>-dedicated`), and add the mapper
   **Group Membership** by configuration. Enter `groups` as **Token Claim Name**.
4. Copy the secret from the **Credentials** tab.

In Acre, choose **Keycloak** under **Add a provider** and enter:

| Field | Value |
| --- | --- |
| Issuer address | `https://keycloak.example.com/realms/company` |
| Client ID and secret | From the client |
| Groups claim | `groups`, or what you entered as **Token Claim Name** |

> [!IMPORTANT]
> With **Full group path** on, which is the default of the mapper, Keycloak sends `/acre-admins` or `/it/acre-admins`. Enter
> exactly that in Acre, with the slash. With the option off it sends only the name, which can be the same for two groups in
> different places.

## Connect authentik

In the admin interface:

1. Create an application with an **OAuth2/OpenID** provider and the client type **Confidential**.
2. Enter the redirect address as a strict redirect URI.
3. Select a **Signing Key**. Without one, authentik signs with the client secret, which Acre refuses.
4. In the advanced protocol settings, add the scope mapping `offline_access` to the selected scopes. Keep `openid`,
   `profile` and `email`, and leave the issuer mode at one issuer per application.

In Acre, choose **authentik** under **Add a provider** and enter:

| Field | Value |
| --- | --- |
| Issuer address | `https://authentik.example.com/application/o/acre/`, with the slug of your application |
| Client ID and secret | From the provider |
| Groups claim | `groups` |

> [!NOTE]
> Without `offline_access`, Acre cannot ask authentik again. Access then ends one hour after the sign-in, and people have to
> sign in again.

## Connect Active Directory or LDAP

Acre needs an account of its own that may read people and groups. It finds the person with it, then tries the entered
password on a separate connection. The later checks use only this account, so Acre never keeps anyone's password.

Choose **Active Directory** or, for OpenLDAP and similar servers, **LDAP** under **Add a provider** and enter:

| Field | Active Directory | LDAP |
| --- | --- | --- |
| Server address | `ldaps://dc01.example.com` | `ldaps://ldap.example.com` |
| Search base for people | `DC=example,DC=com` | `ou=people,dc=example,dc=com` |
| Search base for groups | Empty, or an OU | `ou=groups,dc=example,dc=com` |
| Account for reading | `acre-reader@example.com` | `cn=acre,ou=services,dc=example,dc=com` |

With `ldaps://` the connection uses TLS from the start, on port 636. With `ldap://` it uses StartTLS on port 389, and Acre
sends nothing before the encryption is in place. Add another port as in `ldaps://ldap.example.com:1636`. Connections without
TLS are not possible.

People sign in with one of these names:

- **Active Directory:** the user name (`sAMAccountName`, also as `EXAMPLE\name`), the user principal name or the mail address
- **LDAP:** `uid` or `mail`

| | Active Directory | LDAP |
| --- | --- | --- |
| Groups that count | All groups, including the primary group | `groupOfNames`, `groupOfUniqueNames`, `groupOfMembers` and `posixGroup` |
| No access | Disabled or expired accounts | Accounts locked permanently by OpenLDAP's password policy or with `nsAccountLock` |
| Permanent ID | `objectGUID` | `entryUUID` or `nsUniqueId` |

> [!IMPORTANT]
> Wrong passwords entered in Acre count toward the lockout of the directory. Acre stops asking after 5 wrong ones for a person
> within 15 minutes. If the directory locks accounts sooner than that, limit the console to
> [allowed networks](admin-access.md).

> [!NOTE]
> An Active Directory [source](../guide/active-directory.md) for reviews is separate. You can use the same reading account
> for both. A password that has expired or must be changed has to be changed in the directory first.

## Check the connection

**Save and check** shows whether the provider answers. For a directory it also tries Acre's account and whether it can read
people and groups. For Keycloak and authentik, the client ID and the secret are only used at the first sign-in. If the provider has a certificate from your own certificate authority, upload that authority under
[Trusted CAs](certificates.md) first.

The address of Keycloak or authentik can no longer be changed once someone has signed in, because the accounts belong to it. Add the new
address as another provider and turn the old one off.

## Choose groups and roles

1. Search the group in Entra or the directory. For Keycloak and authentik, enter its name; upper and lower case matter.
2. Choose the role and then **Add**. To change a role, add the group again with the other one.
3. Turn on **Allow sign-in with this provider** and save.

- Whoever is in several groups gets the higher role.
- Without one of these groups there is no access.
- Entra groups with hidden membership need the application permission `Member.Read.Hidden`.

Test it in a private browser window while you stay signed in with your local account.

## How people sign in

The sign-in page asks for the email address first. A local account then gets the password step. Every other address goes to
the provider, or gets the password step of the directory. With a directory, people can also enter their user name. The buttons below skip the address.

If several providers are on, enter the **Mail domains** of each one. Addresses in these domains go straight to that
provider. Everyone else chooses one.

If someone with a local account enters its address at a directory, Acre asks for the local password instead and sends nothing to
the directory. To use the directory account, that person enters the user name.

Signing out ends the session in Acre, not the one at the provider.

> [!NOTE]
> The sign-in page reveals whether an address belongs to a local account, because only those get a password step. If that
> matters to you, limit the console to [allowed networks](admin-access.md).

## Second factor

The provider decides about multi-factor sign-in on its side, for example with Conditional Access in Entra. To ask for a code from Acre
in addition, turn on **Also ask for Acre's own code**. People add an authenticator app at their next sign-in and then
need its code every time. Open sessions without it lose access at once.

If someone loses the device, choose **Reset 2FA** next to the person. The next sign-in sets up a new authenticator.

## When access ends

Acre asks the provider at every sign-in, and again about every 15 minutes while someone is signed in.

| What happened | When it applies |
| --- | --- |
| Account disabled or deleted, or removed from all groups at the provider | Within about 15 minutes, plus the time the provider needs itself |
| Moved to a group with another role at the provider | Within about 15 minutes, plus the time the provider needs itself |
| Group removed or role changed in Acre, single sign-on turned off, or source disabled | At once |
| Password changed in the directory | At the next sign-in; an open session goes on |
| Session ended at Keycloak, or its tokens revoked | Within about 15 minutes |
| Provider cannot be reached | Open sessions go on for up to one hour after the last confirmation |

A session ends after eight hours in any case. In Keycloak, **SSO Session Idle** has to be longer than 15 minutes, which it is
by default; otherwise the session ends at the next check. The page lists everyone who has signed in, with the role and the last
confirmation. People who have not signed in for longer than the retention period are removed from it.

## If it does not work

The person sees only a general message. The audit log under **Activity** shows the cause.

| Outcome | What to do |
| --- | --- |
| Microsoft shows `AADSTS50011` | The redirect address in the app registration differs from the one in Acre. |
| Rejected, in none of the groups | Add the person to a selected group. For Keycloak and authentik, compare the name in Acre with the one in the token, including the slash and upper and lower case. |
| Microsoft Entra rejected the application credentials | Check the certificate or secret with **Save and test** in the source. |
| The provider rejected the client | Check the client ID and secret, and for authentik whether `offline_access` is among the scopes. |
| The identity token did not pass the checks | For authentik, select a signing key. Otherwise compare the clocks of both servers. |
| The provider names another issuer | Enter the address exactly as the provider's metadata names it as `issuer`. |
| Rejected, account locked | Too many wrong passwords. Wait 15 minutes. |
| The directory rejected Acre's own account | Its password has changed or expired, or it is locked. Enter it again under **Connection**. |
| Several people in the directory have this user name or address | Correct the duplicate in the directory, or narrow the search base for people. |
| The server certificate is not trusted | Upload your certificate authority under [Trusted CAs](certificates.md). |
| This sign-in is no longer valid | Open Acre at its public address, not under another name, and start again. |
