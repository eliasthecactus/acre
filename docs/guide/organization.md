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
- **Review schedule**: global, from a folder, the group's own or paused. See [Review schedules](schedules.md).
- **Description for the owner**: an optional text of up to 2,000 characters, for example what the group grants.
  When set, the owner sees it in the review portal and in change summaries; when empty, nothing is shown.
- **When members change**: what Acre does with membership changes of this group (see below).
- The active review, if any, and a button to **start a manual review**.
- For a group synchronized from AD to Entra: the linked group on the other side (see below).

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

All folders sit under one **root**. The root stands for the fallback mailbox: groups directly in it are *not assigned
yet*, and their reviews go to the fallback mailbox until they move into a folder or get an owner of their own.

- **Create a folder in place**: hover a node in the tree (the root included) and use **+**, or use **Create folder**
  at the top. Every new folder needs an owner; the owner it would inherit is preselected.
- **Move a folder** by dragging it onto another folder or onto the root and confirming, or choose *Located in* on the
  folder's page. A folder cannot move into its own subfolders.
- A folder's owner can be **replaced, but not removed**. Folders created before Acre 0.6.0 without an owner are marked
  with a warning in the tree and on their page until you assign one.
- Place a group in a folder on the group's page under *Platform placement*, or several at once from the group list
  (see above).
- **Delete folder** at the bottom of a folder's page removes it. Its groups and subfolders move to its parent folder,
  or to the root for a top-level folder. The folder's own owner assignment is removed: groups without an owner of
  their own then inherit from the new parent. The confirmation shows how many groups and subfolders move, and the
  deletion is recorded in **Activity**.

### Folder overview

Clicking a folder or the root opens its overview:

- the effective owner and where it comes from (the folder itself, an ancestor, or the fallback mailbox),
- subfolders, groups (directly in the folder and in the whole subtree) and distinct members,
- running and overdue reviews, open issues and the last completed review,
- what needs attention: an owner who cannot receive reviews, folders without an owner, unowned groups and groups that
  were read incompletely.

The root shows the groups that are not assigned yet, with a link to select and move them from the group list.

A folder's overview also lists **exceptions**: groups in the folder or its subfolders whose own owner differs from the
owner they would inherit. Select some and use **Remove assignment** so they follow their folder again. Groups whose own
owner is the same person they would inherit anyway are not exceptions; the overview counts them and removes those
assignments in one step on request.

### Change history

Every directory synchronization records what changed: members added to or removed from a group, and groups that
appeared or disappeared. The first successful synchronization of a source is the starting point and records nothing,
and a group that was read incompletely records no member changes in that run. The history is kept for two years,
independent of the general retention period.

The latest changes appear on each group's page and on the folder overview (for the folder and its subfolders, or for
all groups on the root). **All changes** opens the *Changes* tab under **Activity** with the matching filter, where you
can search, filter by source, folder, type and date, and export the result as CSV.

### When members change

What Acre does with the changes a synchronization finds is set under **Settings → Schedule → Membership changes**
for the whole installation, and can be overridden on a folder's overview (for its subfolders and groups) and on a
group's page. A group follows its own setting, then the nearest folder that has one, then the installation's.

| Setting | What happens |
| --- | --- |
| **Record only** (default) | The changes appear in the change history. Nothing is sent. |
| **Mail to the owner** | At the mail times, the group's effective owner gets one summary of the changes in all their groups, with each group's description. Groups without an owner who can receive mail go to the fallback mailbox. |
| **Start a review** | A review of the group starts, unless one is already running (it then follows the changes through its snapshot) or the group's schedule is paused. The owner sees which changes started it and approves or reports an issue. |

Summaries go out at most twice a day, at local times you choose (07.00 and 13.00 by default, in the time zone of the
global schedule). One summary lists at most 200 changes and says how many more there are. Each summary is recorded
under **Activity**.

### Groups synchronized from AD to Entra

When Entra Connect or Cloud Sync synchronizes an AD group to Entra ID, the same group appears once per source. Acre
links the two by the AD security identifier (SID), which Entra keeps on the synchronized copy. The name is not used:
two groups with the same name are only linked when the Entra group really is synchronized from that AD group.

- The **AD group** is reviewed as usual. Its page lists the Entra copies under *Synchronized to Entra*.
- The **Entra copy** gets no reviews, no change mails and no change reviews of its own, and needs no owner. Its
  members are written from AD, so the review of the AD group covers it. In **Groups** it is marked *From AD* and
  links to the AD group; it does not count as unowned.
- An active review of a group that becomes a copy is cancelled, with the reason shown on the review.

The link holds only while the AD group is present in an enabled AD source. If you disable or remove that source, or
the group is converted to a cloud group in Entra, the Entra group is reviewed on its own again. Both sources must be
configured in Acre; the SID is read on the next synchronization after upgrading.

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
Groups that inherit through those folders follow automatically. **Remove all assignments** clears their group
assignments instead; it is refused while they still own folders, because folder owners can only be handed over.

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
