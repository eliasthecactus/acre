# Active Directory

Acre only reads from Active Directory. A **plain domain user** is enough: by default every authenticated user may read
groups, members, account state and email addresses. Do not use an administrative account.

Replace `corp.example.com`, `DC=corp,DC=example,DC=com` and `dc01` with your own names.

## What Acre reads

| Object | Attributes |
| --- | --- |
| Users, computers, other principals | `objectGUID`, `objectClass`, `objectSid`, `displayName`, `name`, `givenName`, `sn`, `mail`, `userAccountControl`, `primaryGroupID`, `preferredLanguage`, `sAMAccountName`, `lastLogonTimestamp`, `whenCreated`, `accountExpires` |
| Groups | `objectGUID`, `objectSid`, `displayName`, `name`, `uSNChanged`, `member` (ranged), `nTSecurityDescriptor` (DACL only) |

The DACL is read only to decide whether an empty `member` list really means "no members" or "not allowed to read".

The last sign-in comes from `lastLogonTimestamp`, the only sign-in date that AD replicates between domain controllers. AD
updates it only when it is 9 to 14 days old, so it can be up to 14 days behind: good enough to find unused accounts, not to
see who signed in yesterday. If the domain does not let the account read this attribute, Acre shows *Not read* instead of
guessing.

## Step 1: Create a service account

Run this in PowerShell on a domain-joined computer with the Active Directory module (RSAT), as someone allowed to
create users. If you have an OU for service accounts, use its path instead of the default Users container.

```powershell
Import-Module ActiveDirectory
$domain = Get-ADDomain
$password = Read-Host "Password for acre-reader" -AsSecureString
New-ADUser -Name "acre-reader" -SamAccountName "acre-reader" `
  -UserPrincipalName "acre-reader@$($domain.DNSRoot)" `
  -Path $domain.UsersContainer `
  -Description "Acre: read-only directory access" `
  -AccountPassword $password -Enabled $true `
  -CannotChangePassword $true -PasswordNeverExpires $true
```

If your password policy does not allow passwords that never expire, leave out the option `PasswordNeverExpires` and
update the password in Acre whenever you rotate it.

## Step 2: Restrict the account

Do not add the account to any group: membership in *Domain Users* is all it needs. Mark it as sensitive so it cannot
be delegated, and check that the group list shows only *Domain Users*.

```powershell
Set-ADAccountControl -Identity "acre-reader" -AccountNotDelegated $true
Get-ADPrincipalGroupMembership -Identity "acre-reader" | Select-Object Name
```

Optionally deny the account local and Remote Desktop sign-in through a group policy
(*Computer Configuration → Policies → Windows Settings → Security Settings → Local Policies → User Rights Assignment*).

## Step 3: Look up the values for Acre

The search base must be the **root of the domain**. Choose a domain controller whose DNS name is on its LDAPS
certificate. If it is also a global catalog, Acre can identify members from other domains of the forest.

```powershell
$domain = Get-ADDomain
"Search base:   $($domain.DistinguishedName)"
"Bind identity: acre-reader@$($domain.DNSRoot)"
Get-ADDomainController -Filter * | Select-Object HostName, IsGlobalCatalog
```

## Step 4: Check the encrypted connection from the Acre host

Acre connects only with TLS:

| Transport | Domain controller | Global catalog |
| --- | --- | --- |
| LDAPS (implicit TLS) | 636 | 3269 |
| Mandatory StartTLS | 389 | 3268 |

Open these ports from the Acre host to the domain controller. The certificate must be trusted: upload the root of your
enterprise CA under *Settings → Trusted CAs* (see
[Certificates and trust](../operations/certificates.md#enterprise-ca-for-ldaps-and-smtp)). Test from the Docker host:

```bash
DC=dc01.corp.example.com
openssl s_client -connect "$DC:636" -servername "$DC" -verify_return_error </dev/null 2>&1 | grep -E "subject=|Verify return code"
ldapsearch -H "ldaps://$DC" -D "acre-reader@corp.example.com" -W \
  -b "DC=corp,DC=example,DC=com" -s base "(objectClass=domain)" objectSid
```

`Verify return code: 0 (ok)` means the host trusts the certificate. `ldapsearch` (OpenLDAP client) checks the account
and the search base.

## Step 5: Add the source in Acre

Open **Directories → Add a directory source**, choose **AD DS** and enter:

| Field | Value |
| --- | --- |
| Name | A label, for example `corp.example.com` |
| Sync interval in minutes | `60` (default) |
| Domain controller hostname | `dc01.corp.example.com` (the name on its certificate) |
| Port | `636` for LDAPS, `389` for StartTLS |
| Transport security | *LDAPS (implicit TLS)* or *LDAP with mandatory StartTLS* |
| Type members from other domains through the global catalog | On if the domain controller is a global catalog |
| Domain search base | `DC=corp,DC=example,DC=com` |
| Read-only bind identity | `acre-reader@corp.example.com` |
| New credential secret | The password from step 1 |

Choose **Save and test**. Add one source per domain.

## Groups with hidden members

If a group restricts who may read its members, Acre marks it as incomplete instead of showing it empty. Grant the
account read access to the `member` attribute of just those groups, for example:

```powershell
dsacls "CN=Secret Group,OU=Groups,DC=corp,DC=example,DC=com" /G "CORP\acre-reader:RP;member"
```

## Rotate the password

Set a new password in AD, enter it as *New credential secret* in the source (leave the field empty to keep the stored one) and choose
**Save and test**. The stored password is encrypted with the instance's Data Protection key ring.
