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

### Change several groups at once

Select groups with the boxes in the first column (the box in the header selects every group on the page). Under
*Selected groups*:

- choose a directory user and **Assign owner**, or **Remove assignment** so the groups inherit from their folder again;
- choose a folder, or *Root (unplaced)*, and **Move**. Groups without an owner of their own then inherit from the new
  folder.

Up to 500 groups can be changed at once: choose how many rows a page shows (25, 50, 100, 250 or 500) under
*Per page* in the list's footer. Filters, page and page size stay as they were. Every change is recorded in
**Activity** per group, and open reviews are rerouted.

## Folders

**Folders** is a tree that exists only in Acre. Use it to organize groups across sources, for example by department,
application or location, and to assign owners to many groups at once. Folders never change the directory.

- Create root folders and child folders; move a folder by choosing another parent.
- Place a group in a folder on the group's page under *Platform placement*, or several at once from the group list
  (see above).
- Groups that are not placed anywhere are listed under *Root (unplaced)*.
- **Delete folder** at the bottom of a folder's page removes it. Its groups and subfolders move to its parent folder,
  or to the root for a top-level folder. The folder's own owner assignment is removed: groups without an owner of
  their own then inherit from the new parent. The confirmation shows how many groups and subfolders move, and the
  deletion is recorded in **Activity**.

## Owners

The owner receives the review invitations for a group. Acre resolves the **effective owner**:

1. the owner assigned to the group itself, otherwise
2. the owner of the nearest ancestor folder that has one, otherwise
3. none: the group is **unowned**, and its reviews go to the fallback mailbox.

To assign an owner, open the group or folder, search for a directory user under *Owner assignment* and save. Choose
*None (inherit when available)* to remove an explicit owner.

Only **enabled users of enabled, successfully synchronized sources** can be newly assigned. An owner can come from a
different source than the group, for example an Entra ID user owning an AD group.

### Owner overview

**Owners** lists everyone who owns at least one group, directly or through a folder, or who has a folder assigned:

- how many groups they own, split into direct assignments and inherited ones,
- how many folders are assigned to them,
- how many reviews of their groups are active, and how many of those are overdue,
- whether reviews can reach them, or why they go to the fallback mailbox (the same checks as below, from the last
  synchronization).

Filter by name, mail or source, or show only owners with problems. The page also links the number of unowned groups.

An owner's page lists every group they own with its folder, whether the assignment is direct or inherited (and from
which folder), and the active review. Under **Hand over responsibilities** you move all their direct group
assignments and folder assignments to another person in one step, for example when someone leaves the company.
Groups that inherit through those folders follow automatically. **Remove all assignments** clears them instead.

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

### When the directory cannot be reached

A timeout, a permission error or throttling is never taken as evidence that an owner was removed: reviews are not
rerouted to the fallback mailbox.

- **Routing and mail** go on with the last successful check for up to 24 hours. A short outage changes nothing for
  owners.
- **Decisions** always need a check that just succeeded. During an outage, owners and administrators see *Acre is
  updating this group* and the decision is not saved; they can decide again once the directory answers.
- **After 24 hours** without a successful check, the owner's reviews wait as **blocked**. They keep their packet, so
  nothing is announced twice when the directory is back.
- **One alert per source** appears after 30 minutes of failing checks, instead of one alert per group. It clears when
  checks succeed again.

If a source stops synchronizing for longer than *Maximum snapshot age*, reviews also wait for fresh membership data;
one alert covers all of them, next to the source's synchronization alert.

### Unowned groups

The dashboard counts groups *without owner*, and a summary alert lists them. Reviews of unowned groups are not
skipped: they go to the fallback, which gets one summary per occurrence. Administrators assign owners or decide under
*Reviews → Fallback*.
