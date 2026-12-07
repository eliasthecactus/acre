# Delinea Secret Server

Acre reads an on-premises Delinea Secret Server through its REST API with an application account. It only sends read
requests and **never reads secret values**. Secret Server **groups**, **roles**, **folder permissions** and secrets
with their **own permissions** become review items in Acre.

## What Acre reads

| Request | Purpose |
| --- | --- |
| `POST /oauth2/token` (password grant) | An access token for the application account |
| `GET /api/v1/users?includeInactive=true` | Users with name, mail address, user name and state |
| `GET /api/v1/groups`, `/groups/{id}`, `/groups/{id}/users` | Groups, their members and the AD group they are synchronized from |
| `GET /api/v1/roles`, `/roles/{id}/groups` | Roles and the groups or users that hold them |
| `GET /api/v1/folders`, `/folder-permissions` | Folders and who may access them |
| `GET /api/v2/secrets` (on versions before 11.3: `/api/v1/secrets`), `/secret-permissions` | Secrets that do not inherit permissions, and who may access them |

The secret list returns names and folders only. Acre never calls an endpoint that returns a field value, password or
file of a secret.

## What becomes a review item in Acre

| In Secret Server | In Acre | Members |
| --- | --- | --- |
| Group | Review item marked **Group** | Its users |
| Role | Review item marked **Role** | The groups and users that hold the role |
| Folder permission | Review item marked **Folder permission**, one per folder and permission pair, for example `\IT\Servers (Folder: Owner, Secrets: Edit)` | The users and groups granted this pair |
| Secret permission | Review item marked **Secret permission**, for example `\IT\Servers\root@db01 (Edit)` | The users and groups granted this permission |

Acre creates folder permission review items for top-level folders and for every folder that **does not inherit** its
permissions. The scope on the review page names how many subfolders inherit the same permissions, so an owner knows
how far the access reaches. Secrets that inherit their folder's permissions are covered by the folder and are not
listed separately.

A permission granted to a single user (Secret Server stores it as a personal group) shows that user as a direct
member. A folder or secret whose permissions the account cannot read appears as incomplete, never as empty.

### Groups synchronized from Active Directory

A Secret Server group synchronized from Active Directory is linked to its AD group in Acre, like an Entra group
synchronized by Entra Connect. The AD group is reviewed; the Secret Server copy is listed under *Synchronized copies*
and is not reviewed a second time. The AD group must be in an enabled AD source.

## Step 1: Create an application account

Under **Administration → Users**, create a local user, for example `acre-reader`, and mark it as **Application
Account**. Application accounts cannot sign in to the web interface and may use the API even when direct API sign-in
is blocked for other users. Do not require two-factor authentication for it.

## Step 2: Give it a read-only role

Under **Administration → Roles**, create a role such as *Acre Reader* with only these permissions:

| Permission | Why |
| --- | --- |
| View Users | Users and their state |
| View Groups | Groups and their members |
| View Roles | Roles |
| View Group Roles | Which groups hold a role |
| View Folders | Folders and their permissions |

Assign the role to `acre-reader`.

## Step 3: Let it see the folders

Secret Server only shows folders, secrets and their permissions to accounts that may see them. On each top-level
folder, add `acre-reader` with folder permission **View** and secret permission **List**, and let the subfolders
inherit. Secrets and folders that do not inherit need the same entry, otherwise Acre cannot see them. *List* never
reveals a secret's value.

!!! note
    The entry for `acre-reader` itself appears in the folder permission review items. Its owners can recognise it as the
    review account.

## Step 4: Check the access

From a machine in the same network as Acre, sign in and list a few folders. The folder paths show that address,
account and folder rights are right.

```bash
SS=https://vault.example.org/SecretServer
read -r -s -p "Password of acre-reader: " PASSWORD; echo
TOKEN=$(curl -s -d grant_type=password --data-urlencode username=acre-reader \
  --data-urlencode "password=$PASSWORD" "$SS/oauth2/token" | jq -r .access_token)
curl -s -H "Authorization: Bearer $TOKEN" "$SS/api/v1/version" | jq .
curl -s -H "Authorization: Bearer $TOKEN" "$SS/api/v1/folders?take=5" | jq '.records[].folderPath'
```

## Step 5: Add the source in Acre

Open **Directories → Add a directory source**, choose **Secret Server** and enter:

- *Address*: the HTTPS address including its path, usually ending in `/SecretServer`.
- *Application account*: `acre-reader`, or `DOMAIN\name` for a domain account.
- *New credential secret*: the account's password.

Choose **Save and test**. The test signs in and reads one user, group, role and folder. If Secret Server uses a
certificate from your own authority, upload its root under *Settings → Trusted CAs* (see
[Certificates and trust](../operations/certificates.md#enterprise-ca-for-ldaps-and-smtp)).

## Account matching

Secret Server users are matched to the people in your Active Directory and Entra ID sources. See
[Account matching](directories.md#account-matching-for-applications).
