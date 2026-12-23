# Concepts

This page explains the terms used throughout Acre and how they fit together.

1. A **directory source** (Active Directory, Entra ID or an application) is synchronized, read-only.
2. That gives **review items** and their members. You can sort review items into platform **folders**.
3. Each review item has an **owner**, its own or inherited from a folder.
4. A **schedule** starts a **review**, which captures the members in a **snapshot**.
5. The owner gets one review mail for all due items and **approves** each or **reports an issue**.
6. Everything is recorded in the **audit log**; problems raise **alerts**.

## Directory source

A **source** is one AD DS domain or one Microsoft Entra tenant. Acre reads it on an interval (default 60 minutes)
into a normalized inventory of groups, users, devices, service principals and membership edges. Acre never writes to a
directory. Each source must pass a **connection test** before it synchronizes; changing its connection settings
requires a new test.

Add one source per AD domain. Members from another domain of the same forest are identified through the global
catalog and followed through that domain's own source.

See [Directory sources](directories.md).

## Review item

A **review item** is anything Acre reviews: an AD or Entra group, an Abacus role or user class, a Secret Server folder or
secret permission, a d.velop repository permission and so on. Every such object a source lists becomes a review item
in Acre, and all kinds are reviewed the same way; a badge shows the kind. Its page shows the inventory status, its direct membership, its
effective owner, its placement in a folder and its schedule. Groups that only appear as members of another
directory's group (foreign groups) are shown, but cannot be placed, owned or reviewed.

Membership that cannot be read completely (for example because the account lacks permission, or the group hides its
members) is marked **incomplete**. Reviews of such review items wait instead of showing a misleading empty list.

## Account

An **account** is a user of a source. Accounts are reviewed like groups: their owner says whether each one is
**still needed** or **no longer needed**. See [Accounts](organization.md#accounts).

## Platform folder

Folders organize imported review items across sources, for example by department or application. They exist only in Acre:
they do not change directory membership or nesting. A folder can have an owner; review items and subfolders without
a closer assignment inherit it.

You place review items by hand or let [dynamic rules](organization.md#dynamic-rules) place them by their name. A
placement by hand always wins.

An [ignored folder](organization.md#ignored-folders) holds review items that are not reviewed at all.

## Owner

The **owner** receives the review invitations for a review item. Acre resolves the **effective owner** like this:

1. the owner assigned to the review item itself, otherwise
2. the owner of the nearest ancestor folder that has one, otherwise
3. nobody: the review item is **unowned** and its reviews go to the fallback mailbox.

Owners are directory users from enabled, successfully synchronized sources. Before each invitation Acre checks the
owner **live** in the directory: a missing or disabled account, an unknown status or a missing mail address routes the
review to the fallback mailbox and raises an alert.

## Fallback mailbox

The mailbox set in *Settings → General*. It receives reviews that cannot be routed to an owner and the alert
digests. Instead of individual reviews it gets one summary per occurrence without a link to a review page; administrators assign
owners or decide in the console under *Reviews → Fallback*.

## Review

A **review** asks the owner to confirm a review item's membership. It is started by the schedule or manually by an
administrator. Its states:

| State | Meaning |
| --- | --- |
| **Blocked** | Started, but waiting: the snapshot is incomplete or older than allowed, or the owner could not be verified yet. Nothing is sent. |
| **Open** | The review was routed and announced, or will be with the next review mail. The owner can decide until the deadline; afterwards the review is **overdue** but still open. |
| **Approved** | The owner confirmed the membership. |
| **Issue reported** | The owner reported that someone should be added or removed. An administrator records a resolution. |
| **Expired** | Superseded by the next scheduled occurrence before a decision was made. |
| **Cancelled** | The review item was removed from the directory, its source was disabled, or an administrator cancelled the review. |

A review item has at most one active (blocked or open) review at a time.

## Snapshot

A **snapshot** is the membership of the review item when the review was prepared: direct members and effective members
including nested groups. *Settings → General → Maximum snapshot age* defines how old the underlying data may be. If
the membership changes while a review is open, Acre takes a new snapshot version. The owner always sees and decides
about the current version; a decision about an older one is not saved.

The snapshot of an account holds its details and direct groups instead. A new sign-in date alone makes no new version.

## Packet and review mail

A **packet** collects the reviews of one recipient and one occurrence. The recipient gets one invitation for the
whole packet, at most one follow-up a day when review items are added, and one reminder. Owner mails carry a personal link
(`/Review?token=...`) to a page listing all review items of the packet. The token is random, stored only as a hash and
expires one day after the last deadline or when an administrator sends a new link; a link sent after the deadline works
for the full response time again. See [Review mails](reviews.md#review-mails).

## Alert

An **alert** is a condition that needs an administrator: a failed synchronization, an unowned review item, an unusable
owner, an overdue review, a reported issue, failing mail delivery and similar. Alerts appear on the dashboard and in
the activity log and are mailed to the fallback mailbox as a digest. They clear themselves when the condition is
resolved.

## Audit log

Every security-relevant change, every decision and every delivery outcome is written to the append-only audit log.
The database rejects updates to audit rows; only the retention period removes old entries. See
[Activity and audit](activity.md).
