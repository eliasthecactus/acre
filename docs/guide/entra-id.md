# Microsoft Entra ID

Acre reads Microsoft Entra ID through Microsoft Graph with an **application** that has four read-only permissions and
no access to mail, files or sign-in logs. One more permission is [optional](#optional-sign-in-dates). The commands below use the [Azure CLI](https://learn.microsoft.com/cli/azure/);
[Azure Cloud Shell](https://shell.azure.com) has it installed. Run all commands in the same shell so the variables
carry over.

## What Acre reads

| Request | Purpose |
| --- | --- |
| `GET /groups?$select=id,displayName,visibility,onPremisesSyncEnabled,onPremisesSecurityIdentifier` | All groups, including whether their membership is hidden and the AD SID of groups synchronized from AD |
| `GET /groups/{id}/members` | Direct members of each group |
| `GET /users?$select=id,displayName,givenName,surname,accountEnabled,mail,preferredLanguage,userPrincipalName,createdDateTime,onPremisesSyncEnabled,onPremisesSecurityIdentifier` | Account state, name, address, language, sign-in name, creation date and, for users synchronized from AD, the AD SID |
| `GET /users?$select=id,signInActivity` | Only with [sign-in dates](#optional-sign-in-dates): when each account last signed in |
| `GET /servicePrincipals` and `/servicePrincipals/{id}/memberOf` | Service principals that are members (Graph v1.0 can omit them from group member lists) |

Graph does not list Exchange dynamic distribution groups. Membership that cannot be read is marked incomplete, never
empty.

## Step 1: Sign in to the tenant

Sign in with an account that may register applications and grant admin consent for Microsoft Graph application
permissions, for example *Privileged Role Administrator* or *Global Administrator*.

```bash
az login --tenant contoso.onmicrosoft.com --allow-no-subscriptions
TENANT_ID=$(az account show --query tenantId -o tsv)
```

## Step 2: Register the application

A single-tenant application. Acre signs in as the application itself (client credentials flow), so no redirect URI is
needed here. To let people sign in to the console with their Microsoft account too, add one later as described in
[Single sign-on](../operations/single-sign-on.md).

```bash
APP_ID=$(az ad app create --display-name "Acre Access Reviews" \
  --sign-in-audience AzureADMyOrg --query appId -o tsv)
az ad sp create --id "$APP_ID" > /dev/null
```

## Step 3: Grant read-only permissions

Add exactly these **application** permissions, then grant admin consent:

| Permission | Why |
| --- | --- |
| `GroupMember.Read.All` | Groups and their members |
| `User.Read.All` | Account state, name, email address and language of members |
| `Member.Read.Hidden` | Groups with hidden membership |
| `Application.Read.All` | Service principals that are members |

```bash
GRAPH=00000003-0000-0000-c000-000000000000
for permission in GroupMember.Read.All User.Read.All Member.Read.Hidden Application.Read.All; do
  role=$(az ad sp show --id "$GRAPH" --query "appRoles[?value=='$permission'].id | [0]" -o tsv)
  az ad app permission add --id "$APP_ID" --api "$GRAPH" --api-permissions "$role=Role"
done
az ad app permission admin-consent --id "$APP_ID"
```

The loop looks up each permission's ID by name, so you do not need to copy GUIDs.

## Step 4: Create a certificate

A certificate is safer than a client secret: the private key stays on the Acre host and only the public part is
uploaded to Entra. `openssl` asks for a password for the `.pfx` file.

```bash
openssl req -x509 -newkey rsa:3072 -sha256 -days 730 -nodes \
  -subj "/CN=Acre Graph" -keyout graph.key -out graph.crt
openssl pkcs12 -export -inkey graph.key -in graph.crt -out graph-corporate.pfx
az ad app credential reset --id "$APP_ID" --cert @graph.crt --append
rm graph.key
```

> [!NOTE]
> **Without a certificate: client secret**
>
> If you cannot use a certificate, create a client secret instead, skip step 5 and paste the secret into
> *New credential secret* in Acre, leaving the certificate path empty:
>
> ```bash
> az ad app credential reset --id "$APP_ID" --display-name Acre --years 1 --append --query password -o tsv
> ```

## Step 5: Install the certificate on the Acre host

Copy the `.pfx` file into the private input directory of the deployment and restart Acre, so it is staged under
`/run/acre/secrets`. Use a distinct `graph-*.pfx` or `graph-*.p12` file name for each credential. If the container
runs without an input directory yet, create one and replace the container with the input mount as described in
[Installation](../getting-started/installation.md#optional-input-directory).

```bash
install -m 0600 graph-corporate.pfx "$ACRE_INPUT/graph-corporate.pfx"
docker restart -t 120 acre
```

Then delete your local copies of `graph-corporate.pfx` and `graph.crt`.

## Step 6: Add the source in Acre

```bash
echo "Tenant ID:        $TENANT_ID"
echo "Client ID:        $APP_ID"
echo "Certificate path: /run/acre/secrets/graph-corporate.pfx"
```

Open **Directories → Add a directory source**, choose **Entra ID** and enter *Tenant ID*, *Application (client) ID*
and *Mounted certificate path* from above. Put the password of the `.pfx` file into *New credential secret*, then
choose **Save and test**.

## Optional: sign-in dates

Acre can also read when each account last signed in, which helps to judge whether it is still used. This is off by
default because it needs more than the rest:

- a **Microsoft Entra ID P1 or P2** licence in the tenant,
- the application permission **`AuditLog.Read.All`**, which would also allow reading audit and sign-in logs. Acre reads
  only the `signInActivity` of the users and stores only one date per account.

Run this in the shell from step 3, or set `APP_ID` and `GRAPH` again first:

```bash
role=$(az ad sp show --id "$GRAPH" --query "appRoles[?value=='AuditLog.Read.All'].id | [0]" -o tsv)
az ad app permission add --id "$APP_ID" --api "$GRAPH" --api-permissions "$role=Role"
az ad app permission admin-consent --id "$APP_ID"
```

Then turn on **Read when accounts last signed in** on the source and choose **Save and test**. The test fails if the
permission or the licence is missing. If either is lost later, synchronization goes on without the dates: Acre raises an
alert and keeps the last known ones.

Acre shows the last **successful** sign-in, interactive or not. Failed attempts do not count. Microsoft records this date
since 1 December 2023; an account that has not signed in since then shows *None recorded*.

## Rotate the certificate

1. Create a new certificate as in step 4 and upload its public part with `--append` (the old one keeps working).
2. Install the new `.pfx` with a **new** file name, for example `graph-corporate-2027.pfx`, and restart Acre.
3. Update the certificate path and password in the source and choose **Save and test**.
4. Remove the old credential from the app registration, delete the old file from `$ACRE_INPUT` and restart Acre.

The certificate created above is valid for two years. Plan the rotation before it expires; an expired certificate
fails the connection test with *The mounted certificate cannot be read or has expired*.
