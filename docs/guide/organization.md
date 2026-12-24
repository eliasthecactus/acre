# Review items, folders and owners

## Review items

**Review items** has two tabs: **Groups, roles and permissions**, described here, and [**Accounts**](#accounts).
The first tab lists everything Acre imported from your sources for review: AD and Entra groups, Abacus roles and
user classes, Secret Server folder and secret permissions, d.velop repository permissions and so on. A badge shows the
kind of each item (*Group*, *Role*, *Folder permission* …); all kinds are reviewed the same way.

![Review items](../assets/screens/groups.png)

### Filter, sort and save views

The filters combine; every one you set narrows the list further:

| Filter | Shows |
|---|---|
| Name or directory ID | Items whose name or ID contains the text. |
| Type | One kind: *Group* (also items without a kind), *Role*, *User class*, *Folder permission*, *Secret permission* or *Repository permission*. |
| Source type and source | All sources of one type (for example every Active Directory), or one source. |
| Folder | Items placed directly in the folder; with **Include subfolders** also those in folders below it. *Root (unplaced)* shows items without a folder. |
| Owner | Items this person is responsible for: assigned directly, or inherited from a folder whose closest owner is this person. |
| Assignment | *Assigned directly*, *Inherited from a folder* or *Without an owner* (without [ignored](#ignored-folders) items, which need none). |
| Review | *Review open*, *Review overdue*, *Never reviewed*, or *Not reviewed for* a number of days (365 by default). Items never reviewed count as not reviewed; both leave out ignored items and [copies of AD groups](#groups-synchronized-from-ad-to-entra). *Ignored* shows only items in [ignored folders](#ignored-folders). |
| Include removed | Also items that were removed from their source. |

The list shows the number of direct members and when an owner last decided a review of the item, with a badge for an
open or overdue review. The date of the last decision stays with the item when old reviews are deleted after the
retention period; after the upgrade to this version it is taken from the reviews still kept. Click the column headers *Name*, *Members* and *Last reviewed* to sort; click again to reverse.
Sorting by *Last reviewed* puts items that were never reviewed first.

To keep a combination, enter a name under **Save as view**. Saved views are shared by all administrators and are listed
under **Views** above the list; saving with the name of an existing view replaces it. Deleting a view changes no items.
Saving and deleting views is recorded in **Activity**.

A review item's page shows:

- **Inventory status**: present, removed, from another domain, source disabled or membership incomplete.
- **Membership**: the direct members as of the last synchronization.
- **Effective owner** and where it comes from (explicit or inherited from a folder).
- **Platform placement**: the folder the review item belongs to, and whether it was placed by hand or by a
  [dynamic rule](#dynamic-rules).
- **Review schedule**: global, from a folder, the review item's own or paused. See [Review schedules](schedules.md).
- **Next review**: when the next scheduled review starts. See [Next reviews](schedules.md#next-reviews).
- **Description for the owner**: an optional text of up to 2,000 characters, for example what the review item grants.
  When set, the owner sees it in the review portal and in change summaries; when empty, nothing is shown.
- **When members change**: what Acre does with membership changes of this review item (see below).
- The active review, if any, and a button to **start a manual review**.
- For a group synchronized from AD to Entra: the linked group on the other side (see below).

### Change several review items at once

Select review items with the boxes in the first column (the box in the header selects every review item on the page).
Under *Selected review items*:

- choose a directory user and **Assign owner**, or **Remove assignment** so the review items inherit from their folder again;
- choose a folder, or *Root*, and **Move**. Review items without an owner of their own then inherit from the new
  folder. They are then fixed there: [dynamic rules](#dynamic-rules) leave them alone. *Automatic (dynamic rules)*
  hands them to the rules again.

Up to 500 review items can be changed at once: choose how many rows a page shows (25, 50, 100, 250 or 500) under
*Per page* in the list's footer. Filters, page and page size stay as they were. Every change is recorded in
**Activity** per review item, and open reviews are rerouted.

## Accounts

The tab **Accounts** under **Review items** lists the user accounts of all sources. For an account, the review asks one question: **is it still needed?**
That is useful for service accounts, administrator accounts and accounts of external people, for example.

Accounts work **like groups**. An account can have its own owner, folder and schedule, and scheduled reviews can be paused.
Without its own owner or schedule it inherits them from its folder. **Without any owner, the review goes to the fallback
mailbox.** Assign owners and folders on the page of an account, for several accounts below the list, or with a
[dynamic rule](#dynamic-rules) for accounts.

The first review of an account starts on the **next date** of its schedule. The first synchronization of a directory, or an
upgrade from a version without account reviews, therefore starts no reviews at once.

> [!TIP]
> You do not want to review all accounts? Before that date, create an [ignored folder](#ignored-folders) and a dynamic rule
> for accounts with the pattern `*` that places them there. Rules above it can pick the accounts to review, for example `svc-*`.

These accounts are not reviewed:

- accounts in an [ignored folder](#ignored-folders);
- disabled and removed accounts, and accounts of a source that is turned off. A running review is cancelled;
- the Entra copy of an AD account. The review of the AD account covers it; if that one is ignored, so is the copy.
  Acre links the two by the AD security identifier (SID) and lists them as one row that names both sources. To see the copies
  as rows of their own, filter by the Entra source or turn on **Show Entra copies separately**. After an upgrade from a version
  before 1.13, the two are linked once **both** sources have been synchronized again.

**Nobody reviews their own account.** If the owner is the person the account belongs to, the next owner
further up reviews it. If there is none, the review goes to the fallback mailbox. Acre recognizes a person's accounts by the
SID and, for applications, by [account matching](directories.md#account-matching-for-applications).

The filters show, for example, accounts without an owner, disabled accounts or those with an overdue review. Two help to
clean up:

- **No sign-in for (days)** finds unused accounts. An account without a recorded sign-in counts from its creation. Sources that give
  no sign-in dates are left out, and dates from AD can be [up to 14 days behind](active-directory.md#what-acre-reads).
  For an AD account with an Entra copy, the later of the two sign-ins counts.
- *No longer needed, still active* under **Review** shows accounts that were reported but not disabled yet.

**Export CSV** downloads all accounts that match the filters, up to 100'000, with their details, folder, reviewer and last review
result. The format is the same as for the [activity export](activity.md#export). Each export is recorded in **Activity**.

Sorting by
*Last sign-in* puts accounts without a recorded sign-in first. The page of an account shows its
[account details](directories.md#account-details), its direct groups, its folder, who reviews it and its next review. You
can add a **note for the reviewer** and start a review there.

Membership changes do not start reviews of accounts, so accounts have no setting for them.

## Folders

**Folders** is a tree that exists only in Acre. Use it to organize review items across sources, for example by
department, application or location, and to assign owners to many review items at once. Folders never change the directory.

All folders sit under one **root**. The root stands for the fallback mailbox: review items directly in it are *not
assigned yet*, and their reviews go to the fallback mailbox until they move into a folder or get an owner of their own.

- **Create a folder in place**: hover a node in the tree (the root included) and use **+**, or use **Create folder**
  at the top. Every new folder needs an owner; the owner it would inherit is preselected.
- **Move a folder** by dragging it onto another folder or onto the root and confirming, or choose *Located in* on the
  folder's page. A folder cannot move into its own subfolders.
- A folder's owner can be **replaced, but not removed**. Folders created before Acre 0.6.0 without an owner are marked
  with a warning in the tree and on their page until you assign one.
- Place a review item in a folder on its page under *Platform placement*, or several at once from the list of review
  items (see above).
- **Delete folder** at the bottom of a folder's page removes it. Its review items and subfolders move to its parent folder,
  or to the root for a top-level folder. The folder's own owner assignment is removed: review items without an owner
  of their own then inherit from the new parent. The confirmation shows how many review items and subfolders move, and the
  deletion is recorded in **Activity**. If [dynamic rules](#dynamic-rules) use the folder, Acre also asks what happens to
  the review items they placed.

### Ignored folders

Some items never need a review, for example built-in groups or distribution lists. Put them in a folder, by hand or with
[dynamic rules](#dynamic-rules), and choose **Ignore this folder** on the folder's page. A reason is required. You can
ignore as many folders as you like; subfolders of an ignored folder are ignored too and cannot opt out.

While a folder is ignored, its review items

- get no scheduled reviews, no manual reviews and no reviews or mails because of membership changes. The changes are
  still recorded in the change history;
- need no owner: they raise no alerts and do not count as unowned;
- have their open reviews cancelled. Acre shows how many before you confirm; the owners are not notified.

Ignoring never hides access: an ignored group that is a member of another review item still appears in that item's review,
with its members.

Ignored folders are marked in the tree and wherever you choose a folder, and ignored items carry a badge in the list. The
dashboard shows how many there are. Ignoring a folder and reviewing it again are recorded in **Activity**, with the reason.

To review the items again, choose **Review again** on the folder or move them elsewhere. Their next review starts on the
next date of their schedule: dates that passed while they were ignored are not made up for.

> [!TIP]
> The first dynamic rule that matches wins, so put rules for ignored folders at the top of the list. Items placed by
> hand are not moved by rules.

### Dynamic rules

The **Dynamic** tab under **Folders** holds rules that place review items in folders by their name, for example
everything named `APP-SAP-*` in the folder *SAP*. Administrators and maintainers can manage them.

![Dynamic rules](../assets/screens/dynamic-rules.png)

| Field | Meaning |
|---|---|
| Place in folder | Where matching review items go. |
| This rule places | *Groups, roles and permissions* or [*Accounts*](#accounts). For accounts, the patterns apply to the display name and the sign-in name: one match is enough, and one matching exception leaves the account out. |
| How patterns are written | *Simple, with \* and ?* or [*Regular expression*](#regular-expressions). |
| Name patterns | One per line; one match is enough, and upper and lower case do not matter. Simple patterns must fit the whole name: `*` stands for any characters, `?` for exactly one. |
| Except | Patterns of review items the rule leaves out, written the same way. |
| Source and type | Optional: only review items of one source or one type. The type has no effect on rules for accounts. |

#### Regular expressions

Regular expressions describe names more precisely. They match **anywhere** in the name; use `^` for its start and `$` for
its end.

| Expression | Matches |
|---|---|
| `\d{5}_.?-Projekt` | Five digits, `_`, at most one more character, then `-Projekt`, as in `Team 12345_A-Projekt`. |
| `^APP-(SAP\|CRM)-` | Names that start with `APP-SAP-` or `APP-CRM-`. |
| `-(TEST\|DEV)$` | Names that end with `-TEST` or `-DEV`. |
| `\.` | A dot. Without the backslash, a dot stands for any character. |

Look-around, back references and very large repetitions are not possible, so that no expression can slow down a
synchronization. You can use emoji in an expression, but `.` counts most of them as
two characters: write `.{0,2}` where an emoji may stand.

#### Test a rule

Below the form, **Test the rule** shows while you type what the rule would do. Nothing is saved.

- **Try a name** tells you whether a name matches, which pattern or exception decided, and whether a rule further up
  takes it first. It checks only the name, not the source and type.
- The list shows every imported review item that matches, and what the rule does with it:

| Mark | Meaning |
|---|---|
| Will be placed | The rule puts it in its folder when you save. |
| Already placed | This rule has already placed it. |
| Placed by hand | It matches, but stays where it is. |
| Another rule first | It matches, but the named rule further up takes it. Change the order to give this rule precedence. |

#### Order and placements by hand

Rules run when you save them and after every successful synchronization, so new review items get their folder, and with it
their owner, at once. The rules are tried from top to bottom and **the first one that matches decides**; change the
order with the arrows. If a review item is renamed so that its rule no longer matches, the next matching rule places
it, or it goes to the root.

**A placement by hand always wins.** A review item you moved yourself is *fixed*: no rule moves it, also when you put it in
the root. Everything that was in a folder before the first version with dynamic rules (1.10.0) counts as placed by
hand; review items in the root at that time are open to rules. To hand a fixed review item to the rules, choose
*Automatic (dynamic rules)* on its page under *Platform placement*, or for several at once in the list of review items.
The list of rules shows how many matching review items are fixed elsewhere.

When you save, turn off, move or delete a rule and review items would change their folder, Acre shows them first,
with the new folder and the new owner. If some would leave the folder a rule put them in, choose what happens to them:

- **Keep them in their folder**: they are fixed there, as if you had placed them by hand.
- **Let them go**: the next matching rule places them. If none matches, they go to the root, where reviews of items
  without an owner of their own go to the fallback mailbox.

If you **delete the folder of a rule**, the rule stays in the list, greyed out with a warning, and does nothing until you
choose another folder. An alert stays open until you do that, turn the rule off or delete it. When deleting the
folder, you choose whether the review items the rule placed move to the parent folder and are fixed there, or are let go.
Review items of a folder directly below the root are always let go.

### Folder overview

Clicking a folder or the root opens its overview:

- the effective owner and where it comes from (the folder itself, an ancestor, or the fallback mailbox),
- subfolders, review items (groups and accounts, directly in the folder and in the whole subtree) and the distinct members of
  its groups,
- running and overdue reviews, open issues and the last completed review,
- whether the folder is [ignored](#ignored-folders), and why,
- what needs attention: an owner who cannot receive reviews, folders without an owner, unowned review items and review
  items that were read incompletely.

The root shows the review items that are not assigned yet, with a link to select and move them from the list of
review items.

A folder's overview also lists **exceptions**: review items in the folder or its subfolders whose own owner differs
from the owner they would inherit. Select some and use **Remove assignment** so they follow their folder again. Review items whose
own owner is the same person they would inherit anyway are not exceptions; the overview counts them and removes those
assignments in one step on request.

### Change history

Every directory synchronization records what changed: members added to or removed from a review item, and review
items that appeared or disappeared. The first successful synchronization of a source is the starting point and records nothing,
and a review item that was read incompletely records no member changes in that run. The history is kept for two years,
independent of the general retention period.

The latest changes appear on each review item's page and on the folder overview (for the folder and its subfolders,
or for all review items on the root). **All changes** opens the *Changes* tab under **Activity** with the matching filter, where you
can search, filter by source, folder, type and date, and export the result as CSV.

### When members change

What Acre does with the changes a synchronization finds is set under **Settings → Schedule → Membership changes**
for the whole installation, and can be overridden on a folder's overview (for its subfolders and review items) and on
a review item's page. A review item follows its own setting, then the nearest folder that has one, then the installation's.

| Setting | What happens |
| --- | --- |
| **Record only** (default) | The changes appear in the change history. Nothing is sent. |
| **Mail to the owner** | At the mail times, the review item's effective owner gets one summary of the changes in all their review items, with each review item's description. Review items without an owner who can receive mail go to the fallback mailbox. |
| **Start a review** | A review of the review item starts, unless one is already running (it then follows the changes through its snapshot) or the review item's schedule is paused. The owner sees which changes started it and approves or reports an issue. |

Summaries go out at most twice a day, at local times you choose (07.00 and 13.00 by default, in the time zone of the
global schedule). One summary lists at most 200 changes and says how many more there are. Each summary is recorded
under **Activity**.

### Groups synchronized from AD to Entra

When Entra Connect or Cloud Sync synchronizes an AD group to Entra ID, the same group appears once per source. Acre
links the two by the AD security identifier (SID), which Entra keeps on the synchronized copy. The name is not used:
two groups with the same name are only linked when the Entra group really is synchronized from that AD group.

- The **AD group** is reviewed as usual. Its page lists the Entra copies under *Synchronized to Entra*.
- The **Entra copy** gets no reviews, no change mails and no change reviews of its own, and needs no owner. Its
  members are written from AD, so the review of the AD group covers it. In **Review items** it is marked *From AD* and
  links to the AD group; it does not count as unowned or never reviewed.
- An active review of a review item that becomes a copy is cancelled, with the reason shown on the review.

The link holds only while the AD group is present in an enabled AD source. If you disable or remove that source, or
the group is converted to a cloud group in Entra, the Entra group is reviewed on its own again. Both sources must be
configured in Acre; the SID is read on the next synchronization after upgrading.

## Owners

The owner receives the review invitations for a review item. Acre resolves the **effective owner**:

1. the owner assigned to the review item itself, otherwise
2. the owner of the nearest ancestor folder that has one, otherwise
3. none: the review item is **unowned**, and its reviews go to the fallback mailbox.

To assign an owner, open the review item or folder, search for a directory user under *Owner assignment* and save. Choose
*None (inherit when available)* to remove an explicit owner.

Only **enabled users of enabled, successfully synchronized sources** can be newly assigned. An owner can come from a
different source than the review item, for example an Entra ID user owning an AD group or an Abacus role.

### Owner overview

**Owners** lists everyone who owns at least one review item, directly or through a folder, or who has a folder assigned:

- how many review items they own, split into direct assignments and inherited ones,
- how many folders are assigned to them,
- how many reviews of their review items are active, and how many of those are overdue,
- whether reviews can reach them, or why they go to the fallback mailbox (the same checks as below, from the last
  synchronization).

Filter by name, mail or source, or show only owners with problems. The page also links the number of unowned review items.

An owner's page lists every review item they own with its folder, whether the assignment is direct or inherited (and from
which folder), and the active review. Under **Hand over responsibilities** you move all their direct
assignments of review items and their folder assignments to another person in one step, for example when someone leaves the company.
Review items that inherit through those folders follow automatically. **Remove all assignments** clears their direct
assignments of review items instead; it is refused while they still own folders, because folder owners can only be handed over.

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
  updating this review item* and the decision is not saved; they can decide again once the directory answers.
- **After 24 hours** without a successful check, the owner's reviews wait as **blocked**. They keep their packet, so
  nothing is announced twice when the directory is back.
- **One alert per source** appears after 30 minutes of failing checks, instead of one alert per review item. It clears when
  checks succeed again.

If a source stops synchronizing for longer than *Maximum snapshot age*, reviews also wait for fresh membership data;
one alert covers all of them, next to the source's synchronization alert.

### Unowned review items

The dashboard counts review items *without owner*, and a summary alert lists them. Reviews of unowned review items
are not skipped: they go to the fallback, which gets one summary per occurrence. Administrators assign owners or decide under
*Reviews → Fallback*.
