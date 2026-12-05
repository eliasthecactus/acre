# Roadmap

Planned work, in no fixed order. Nothing on this page is available yet.

## Administrator sign-in through directories

Administrators sign in with their Active Directory or Microsoft Entra ID account instead of a local Acre account.
Acre already connects to these directories, so it reuses the existing directory sources.

### Configuration

- Configured in **Settings → Administrators**, not on the integration pages. There you choose an existing directory
  source and enable it for administrator sign-in.
- For each enabled source you grant access to specific **users and groups**, picked from the synchronized inventory.
  Everyone granted becomes an administrator.
- The tab also lists all administrators (local and directory) with their source and last sign-in, and lets you end
  their sessions or block an account.

### Sign-in

- **Active Directory:** the existing sign-in form accepts a UPN or `DOMAIN\user` with the directory password. Acre
  finds the account with the service account, checks that it is enabled and granted, then binds as the user over TLS.
  Empty passwords are rejected (they would be an anonymous bind), and every failure shows the same message.
- **Microsoft Entra ID:** a "Sign in with Microsoft" button per enabled source, using OpenID Connect (authorization
  code with PKCE) and the source's existing app registration and credential. The app registration needs a redirect
  URI and the delegated permissions `openid profile email`; the setup guide gets a step for this.
- **No multi-factor step in Acre** for directory administrators. Multi-factor authentication is the directory's
  responsibility (for example Conditional Access in Entra ID). Active Directory sign-in is password-based, so restrict
  the granted accounts and protect them in the directory.
- On the first sign-in Acre creates a linked administrator account without a local password, so audit entries and
  session revocation work as for the local administrator.

### Access checks

- Access is checked **live at every sign-in**, including nested group membership: in AD through the
  matching rule in chain, in Entra ID through `checkMemberGroups`. No additional Graph permissions are needed.
- When a sync shows that an administrator was disabled, deleted or removed from the granted groups, or when a grant
  is removed, Acre ends that administrator's sessions immediately.
- All sign-ins (accepted and rejected with the reason), grants and revocations are recorded in the audit log.

### Unchanged

- The local administrator from the setup stays as a break-glass account with password and authenticator, and
  `--recover-admin` keeps working when a directory is unavailable.

### Known limits of the first version

- One role only: every granted person is a full administrator.
- In AD, grants through the primary group (such as Domain Users) and memberships from other domains are not
  evaluated.
- No Kerberos single sign-on.
