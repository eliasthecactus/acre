# d.velop documents (d.3)

Acre reads d.velop documents through the SCIM interface of the **identity provider** with the API key of a technical
user. It only sends read requests and never reads documents. Groups and the administrators of d.velop become
review items. In the d.velop cloud, Acre also reads the **repository permissions** when the key may see them.

The same source works on premises and in the cloud: Acre recognises the cloud by the answers it gets.

## What Acre reads

| Request | Purpose |
| --- | --- |
| `GET /identityprovider/validate` | Checks the API key (connection test only) |
| `GET /identityprovider/scim/users` | Users with name, user name, mail address, language and their groups |
| `GET /identityprovider/scim/groups` | Groups with their members |
| `GET /identityprovider/scim/groups/{id}` | A group whose list entry has no members, and the built-in administrator group |
| `GET /dmsconfig/r`, `/dmsconfig/r/{repository}/permissions` | Cloud only: repository permissions and the groups they are assigned to |

Lists are read in pages of 500 (`startIndex`, `count`). The API key is sent as `Authorization: Bearer`.

## What becomes a review item in Acre

| In d.velop | In Acre | Members |
| --- | --- | --- |
| Group of the identity provider | Review item marked **Group** | Its users and nested groups |
| Built-in administrator group | Review item marked **Role**, for example *Administrators (d.velop)* | Users with administrative rights |
| Repository permission (cloud) | Review item marked **Repository permission**, one per permission and combination of rights, for example *Archiv: Kreditoren (Read, Write)*, with its restrictions as scope | The groups it is assigned to |

Assignments to apps are not reviewed: apps are part of d.velop, not people. A permission assignment that denies every
right is no access and does not appear.

### Groups from Active Directory

On premises the identity provider usually reads users and groups straight from Active Directory. A d.velop group that
has the object GUID of a group in one of your enabled AD sources is linked to that AD group, like an Entra group
synchronized by Entra Connect: the AD group is reviewed, the d.velop copy is listed under *Synchronized copies* and is
not reviewed a second time. What remains for review are the groups maintained in d.velop itself and the
administrators.

> [!NOTE]
> **Check after the first synchronization**
>
> d.velop does not document how its identity provider names groups read from AD. If an AD group still appears as a
> group of its own after the first synchronization, its ID in d.velop is not the AD object GUID. In that case it is
> reviewed in both places; tell the person maintaining Acre so the link can be adapted.

### Account state

The identity provider does not report whether an account is disabled, so d.velop users show the state *Unknown*.
The [account matching](directories.md#account-matching-for-applications) shows the state of the person's AD or Entra
account instead, which is the one that counts when the identity provider signs in through AD.

## Step 1: Choose a technical user

Use a user only for Acre, for example `acre-reader`: a technical user in d.velop, or an AD account that the identity
provider knows. It needs **no administrator rights** to read users and groups.

In the d.velop cloud, Acre also reads the repository permissions if the user is a **tenant administrator**. That is a
powerful right for a reading account: grant it only if you want those permissions reviewed. Without it, Acre skips
them and reviews groups and administrators only.

## Step 2: Create an API key

As an administrator, create an API key for `acre-reader` in d.velop documents (identity provider, API keys) and confirm
it if your version asks for it (on premises from Current 2024.Q3). Copy the key: d.velop shows it only once. The menu
names differ slightly between versions.

## Step 3: Check the access

From a machine in the same network as Acre, show the user of the key and the first groups. The group names show that
address and key are right.

```bash
DV=https://dms.example.org
read -r -s -p "API key of acre-reader: " KEY; echo
curl -s -H "Authorization: Bearer $KEY" -H "Accept: application/json" "$DV/identityprovider/validate" | jq '{userName, displayName}'
curl -s -H "Authorization: Bearer $KEY" -H "Accept: application/json" \
  "$DV/identityprovider/scim/groups?startIndex=1&count=5" | jq '.totalResults, [(.resources // .Resources)[].displayName]'
```

## Step 4: Add the source in Acre

Open **Directories → Add a directory source**, choose **d.velop** and enter:

- *Address*: the HTTPS address of d.velop documents without a path, for example `https://dms.example.org` or
  `https://tenant.d-velop.cloud`.
- *New credential secret*: the API key.

Choose **Save and test**. The test checks the key and reads one user and one group. If d.velop uses a certificate from
your own authority, upload its root under *Settings → Trusted CAs* (see
[Certificates and trust](../operations/certificates.md#enterprise-ca-for-ldaps-and-smtp)).

## What Acre does not read

The **authorization profiles** of a d.3 repository on premises (which groups may see which document types) are
maintained in d.3 admin and have no interface Acre could read. Review them in d.3 admin; the groups they are assigned
to are reviewed in Acre.

## Account matching

d.velop users are matched to the people in your Active Directory and Entra ID sources. See
[Account matching](directories.md#account-matching-for-applications).
