# Users and roles

**Settings → Users** lists the local accounts that can sign in to the console, with their role, state and last sign-in.
People who sign in with Microsoft Entra ID, Keycloak, authentik or a directory are managed by group under [Single sign-on](single-sign-on.md) instead.

## Roles

| | Maintainer | Administrator |
| --- | --- | --- |
| Dashboard, activity and audit log | yes | yes |
| Review items, folders and owners, including their schedule and change policy | yes | yes |
| Start, send again, decide, cancel and resolve reviews | yes | yes |
| Start a synchronization, retry failed mail | yes | yes |
| Create and download membership exports | yes | yes |
| Own password and two-factor sign-in | yes | yes |
| Add, change or test directory sources | no | yes |
| Pause, resume or discard mail | no | yes |
| All settings, users and roles | no | yes |

Choose the role when you add someone. To change it later, open the menu in the **Role** column. The change applies at
once, also to open sessions.

## Add a user

1. Enter the person's email address, choose the role and then **Create link**.
2. Pass the link on over a trusted channel. Acre does not send it and shows it only once.
3. The person opens it and chooses a password with at least 14 characters. Acre then offers to add an authenticator.

The link works once and expires after 24 hours. Whoever has it can take over the account until then. If it expired or got
lost, choose **Reset access**: that creates a new link and invalidates the old one.

If the administration is limited to [allowed networks](admin-access.md), the link works only from there.

## Reset access

For someone who lost the password or the authenticator. Acre deletes the password, the authenticator and all recovery
codes, ends open sessions and shows a new one-time link.

## Remove a user

Open sessions end at once. The audit log and past decisions keep the person's email address. Adding the same address
again later restores the account with a new link.

You cannot change, reset or remove your own account here, and one local administrator with a password always remains. If no administrator can
sign in any more, use [administrator recovery](admin-recovery.md).

## Your own account

Open **Your account** from the menu at the bottom of the navigation. Every change asks for your current password.

- **Password**: changing it signs you out everywhere else.
- **Two-factor sign-in**: optional. Add an authenticator app, and sign-in also asks for its code. Removing it needs a
  current code or a recovery code. The list of users shows who has it.
- **Recovery codes**: shows how many are left and creates ten new ones. All earlier codes stop working.

Wrong passwords and codes count towards the lockout here too.
