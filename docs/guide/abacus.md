# Abacus

Acre reads Abacus through the user management REST API (*provisioning users*, `api/provisioning-users/v1`) with a
service user. It only sends read requests. Each Abacus **role**, **user group** and administrative **user class**
becomes a review item in Acre, so owners confirm who may use which part of Abacus.

## What Acre reads

| Request | Purpose |
| --- | --- |
| `GET /.well-known/openid-configuration` | The token endpoint of the Abacus server |
| `POST {token endpoint}` (client credentials) | An access token for the service user |
| `GET /api/provisioning-users/v1/users` | Users with name, mail address, short name, account state, user class and roles |
| `GET /api/provisioning-users/v1/roles` | Roles with their menu set and mandant scope |
| `GET /api/provisioning-users/v1/groups` | User groups with their users and nested groups |

All lists are read page by page. Abacus allows 200 requests per minute; Acre waits when Abacus asks it to
(HTTP 429 with `Retry-After`).

## What becomes a review item in Acre

| In Abacus | In Acre | Members |
| --- | --- | --- |
| Role | Review item marked **Role**, with the menu set and mandants as scope | Users that have the role |
| User group | Review item marked **Group** | Its users and nested user groups |
| User class main administrator, administrator, supervisor | Review item marked **User class**, for example *Abacus main administrators* | Users with that class |

The scope of a role (for example *Menu set 3, mandants 7000-7099*) is shown to the owner on the review page, so they
know what membership means. Disabled Abacus users stay in the snapshot and are marked disabled.

## Step 1: Create a service user

In Abacus, open the user management (program **Q981**) or the API connections (**Q910**) and create a service user,
for example `acre-reader`. Note the **client ID** and the **client secret**: Abacus shows the secret only once. A
service user created in Q910 must be approved by Abacus within 21 days.

## Step 2: Allow the user management interface

Give the service user access to the user provisioning interface (user management REST API). Abacus offers no
read-only variant of this interface, so grant nothing beyond it. Acre never sends a request that changes data.

## Step 3: Check the access

From a machine in the same network as Acre, sign in and read one role. A JSON answer shows that address, credentials
and rights are right.

```bash
ABACUS=https://abacus.example.org
read -r -p "Client ID: " CLIENT_ID; read -r -s -p "Client secret: " CLIENT_SECRET; echo
TOKEN_URL=$(curl -s "$ABACUS/.well-known/openid-configuration" | jq -r .token_endpoint)
TOKEN=$(curl -s -u "$CLIENT_ID:$CLIENT_SECRET" -d grant_type=client_credentials "$TOKEN_URL" | jq -r .access_token)
curl -s -H "Authorization: Bearer $TOKEN" "$ABACUS/api/provisioning-users/v1/roles?page_size=1" | jq .
```

## Step 4: Add the source in Acre

Open **Directories → Add a directory source**, choose **Abacus** and enter:

- *Address*: the HTTPS address of the Abacus server without a path, for example `https://abacus.example.org`.
- *Client ID of the service user*.
- *New credential secret*: the client secret.

Choose **Save and test**. The test signs in and reads one user, one role and one group.

Acre only sends the client secret to the configured host: if the discovery document names a token endpoint on another
host or port, the test fails. If Abacus uses a certificate from your own authority, upload its root under
*Settings → Trusted CAs* (see [Certificates and trust](../operations/certificates.md#enterprise-ca-for-ldaps-and-smtp)).

## Account matching

Abacus users are matched to the people in your Active Directory and Entra ID sources. See
[Account matching](directories.md#account-matching-for-applications).
