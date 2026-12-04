# Groups, folders and owners

## Groups

**Groups** lists every group imported from your sources. Filter by name or directory ID, by source and by folder,
show only unowned groups or include groups that were removed from the directory.

![Groups](../assets/screens/groups.png)

A group's page shows:

- **Inventory status**: present, removed, from another domain, source disabled or membership incomplete.
- **Membership**: the direct members as of the last synchronization.
- **Effective owner** and where it comes from (explicit or inherited from a folder).
- **Platform placement**: the folder the group belongs to.
- **Review schedule**: global, overridden or paused. See [Review schedules](schedules.md).
- The active review, if any, and a button to **start a manual review**.

## Folders

**Folders** is a tree that exists only in Acre. Use it to organize groups across sources, for example by department,
application or location, and to assign owners to many groups at once. Folders never change the directory.

- Create root folders and child folders; move a folder by choosing another parent.
- Place a group in a folder on the group's page under *Platform placement*.
- Groups that are not placed anywhere are listed under *Root (unplaced)*.

## Owners

The owner receives the review invitations for a group. Acre resolves the **effective owner**:

1. the owner assigned to the group itself, otherwise
2. the owner of the nearest ancestor folder that has one, otherwise
3. none: the group is **unowned**, and its reviews go to the fallback mailbox.

To assign an owner, open the group or folder, search for a directory user under *Owner assignment* and save. Choose
*None (inherit when available)* to remove an explicit owner.

Only **enabled users of enabled, successfully synchronized sources** can be newly assigned. An owner can come from a
different source than the group, for example an Entra ID user owning an AD group.

### Live owner checks

Before each invitation and while a review is open, Acre checks the owner live in the directory. The review is routed
to the fallback mailbox, and an alert is raised, when:

| Problem | Message |
| --- | --- |
| The user no longer exists | The directory user is missing. |
| The user is disabled | The directory user is disabled. |
| The account state cannot be determined | The directory user's enabled status is unknown. |
| The owner's source is disabled or never synchronized | The owner's directory source is disabled / has no successful sync. |
| No usable `mail` address | No usable directory mail address. |

A temporary outage of the directory is not taken as evidence that an owner was removed: the review waits (blocked)
instead of being rerouted.

### Unowned groups

The dashboard counts groups *without owner*, and a summary alert lists them. Reviews of unowned groups are not
skipped: they go to the fallback mailbox, where an administrator signed in with two factors decides.
