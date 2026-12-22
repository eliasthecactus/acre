# Administrators

**Settings → Administrators** lists everyone who can sign in to the administration, with the state of the account and
the last sign-in. There is one role: every administrator has full access.

## Add an administrator

1. Enter the person's email address and choose **Create link**.
2. Pass the link on over a trusted channel. Acre does not send it and shows it only once.
3. The person opens it, chooses a password with at least 14 characters and enrolls an authenticator.

The link works once and expires after 24 hours. Whoever has it can take over the account until then. If it expired or got
lost, choose **Reset access**: that creates a new link and invalidates the old one.

If the administration is limited to [allowed networks](admin-access.md), the link works only from there.

## Reset access

For someone who lost the password or the authenticator. Acre deletes the password, the authenticator and all recovery
codes, ends open sessions and shows a new one-time link.

## Remove an administrator

Open sessions end at once. The audit log and past decisions keep the person's email address. Adding the same address
again later restores the account with a new link.

You cannot reset or remove yourself, so one administrator always remains. If nobody can sign in any more, use
[administrator recovery](admin-recovery.md).

## Your own account

Open **Your account** from the menu at the bottom of the navigation:

- **Password**: asks for the current one. Changing it signs you out everywhere else.
- **Recovery codes**: shows how many are left and creates ten new ones. All earlier codes stop working.

Wrong passwords count towards the lockout here too.
