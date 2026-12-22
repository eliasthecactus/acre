# Exchange Online

Acre can send through a Microsoft 365 mailbox instead of an SMTP server. It uses Microsoft Graph with an app
registration that may only send, and only as that one mailbox. No mailbox password is stored.

> [!WARNING]
> **You send through smtp.office365.com with a password today?**
>
> Microsoft starts switching off this kind of sign-in towards the end of January 2027, tenant by tenant. An exception
> can be requested in the Microsoft 365 admin center, but only until 31 March 2027. See
> [Microsoft's announcement](https://techcommunity.microsoft.com/blog/exchange/reminder-smtp-auth-basic-authentication-will-be-disabled-by-default-soon/4583078).
> Relays that accept mail without a password are not affected.

You need the Azure CLI, the
[Exchange Online PowerShell module](https://learn.microsoft.com/en-us/powershell/exchange/exchange-online-powershell-v2),
an account that may register applications, and one in the Exchange role group *Organization Management*.

## Step 1: Choose the mailbox

Use a mailbox of its own, for example a shared mailbox `acre@example.com`. Recipients see the display name set for it in
Exchange. Someone should look into it now and then: Exchange reports undeliverable mail there.

## Step 2: Register an application only for mail

Do not reuse the application of an Entra ID source: it can read your whole directory, and its credential should not be
able to send as well.

```bash
az login --tenant contoso.onmicrosoft.com --allow-no-subscriptions
APP_ID=$(az ad app create --display-name "Acre Mail" \
  --sign-in-audience AzureADMyOrg --query appId -o tsv)
az ad sp create --id "$APP_ID" > /dev/null
echo "Tenant ID: $(az account show --query tenantId -o tsv)"
echo "Client ID: $APP_ID"
echo "Object ID: $(az ad sp show --id "$APP_ID" --query id -o tsv)"
```

The object ID is the one under *Enterprise applications*. *App registrations* shows a different one, which does not work
in the next step.

> [!WARNING]
> **Do not add the Mail.Send permission in Entra**
>
> `Mail.Send` in Entra lets the application send as **every** mailbox of the tenant. Permissions from Entra and from
> Exchange add up, so it would cancel out the limit set in the next step.

## Step 3: Allow it to send as this mailbox

In Exchange Online PowerShell, with the IDs from step 2:

```powershell
Connect-ExchangeOnline
$mailbox = Get-Mailbox acre@example.com
New-ServicePrincipal -AppId "<Client ID>" -ObjectId "<Object ID>" -DisplayName "Acre Mail"
New-ManagementScope -Name "Acre Mail" -RecipientRestrictionFilter "ExchangeGuid -eq '$($mailbox.ExchangeGuid)'"
New-ManagementRoleAssignment -App "<Client ID>" -Role "Application Mail.Send" -CustomResourceScope "Acre Mail"
```

Check it with the mailbox and with any other one:

```powershell
Test-ServicePrincipalAuthorization -Identity "<Client ID>" -Resource acre@example.com
Test-ServicePrincipalAuthorization -Identity "<Client ID>" -Resource someone.else@example.com
```

*InScope* must be `True` for the first and `False` for the second. This check does not see permissions granted in Entra.
It answers at once, but sending can take **30 minutes to 2 hours** to work after a change.

## Step 4: Create a credential

Create a certificate and install it on the Acre host as described for Entra ID in
[steps 4 and 5](entra-id.md#step-4-create-a-certificate), with the `APP_ID` from step 2 and a file name of its own, for
example `graph-mail.pfx`. Or create a client secret:

```bash
az ad app credential reset --id "$APP_ID" --display-name Acre --years 1 --append --query password -o tsv
```

Note when it expires. From then on Acre cannot send mail, so it cannot warn you by mail either: the alert is only on
the dashboard.

## Step 5: Set it up in Acre

1. Open *Settings → Email delivery* and choose **Exchange Online**.
2. Enter the tenant ID, the client ID and the mailbox. Use its user principal name, which can differ from its address.
3. Enter the client secret, or the certificate path (`/run/acre/secrets/graph-mail.pfx`) and the password of the file.
4. Choose **Save and use Exchange Online**. Queued mail waits until the test succeeds.
5. Send a **test message** to the fallback mailbox and check that it arrives.

The SMTP settings stay stored. **Save and use SMTP** switches back; that needs a new test too.

## Good to know

- **Accepted is not delivered.** Exchange accepts a mail before it looks at the address. If the address does not exist,
  the report goes to the sending mailbox. Acre does not see it and does not move the review to the fallback mailbox.
- **No copies in Sent Items.** Review mails carry personal links, so Acre asks Exchange not to keep a copy.
- **Limits.** Exchange Online sends up to 30 messages a minute and 10'000 recipients a day per mailbox. When it asks Acre
  to slow down, the mail stays in the queue and is sent later.
- **National clouds** (US Government, China) use other addresses and are not supported.
- Acre needs outbound HTTPS to `login.microsoftonline.com` and `graph.microsoft.com`.

Error messages are explained in [Troubleshooting](../reference/troubleshooting.md#email).
