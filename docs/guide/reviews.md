# Running reviews

**Reviews** lists all reviews with filter tabs (*Actionable*, *Fallback*, *Blocked*, *Overdue*, *Unresolved issues*,
*All reviews*) and links to each review item's history.

## Lifecycle

A review starts as **Blocked**, on schedule or by hand. From there:

| From | To | When |
| --- | --- | --- |
| Blocked | Open | The snapshot is complete and the owner verified |
| Open | Blocked | The membership is incomplete or the owner cannot be verified |
| Open | Approved | The owner approves |
| Open | Issue reported | The owner reports an issue. An administrator or maintainer then records the resolution. |
| Blocked, Open | Expired | The next occurrence supersedes it |
| Blocked, Open | Cancelled | The review item was removed, its source disabled, the account disabled, its folder ignored, or the review cancelled by hand |

Approved, expired and cancelled reviews are finished.

## Review mails

Acre never sends one email per review item. Reviews are collected in **packets**: one packet per recipient and schedule
occurrence. Each recipient gets:

| Email | When |
| --- | --- |
| **Invitation** | Once per occurrence, 15 minutes after the first review of the packet is ready, so that all review items of the same run arrive together. If some review items of the run are still blocked, Acre waits for them up to two hours. |
| **Follow-up** | Only if review items were added to the packet afterwards (new reviews, rerouting, new snapshots). At most one a day. |
| **Reminder** | Once, after the configured number of days, if review items are still open. Owners only. |

The **owner mail** is an overview: the number of review items, a few names, the deadline and one link to the
[review page](../reviewers.md). The owner confirms the correct review items together and opens a single review item to
report a problem. A long list is shown in pages of 50, up to 500 with *Per page*, and is confirmed page by page.

The **fallback mail** contains no link to a review page. It summarizes why review items have no reachable owner (no owner assigned, owner
disabled, no usable address and so on) and links to the console, unless the
[links are turned off](email.md#who-gets-which-email). Administrators then either assign owners, so the
reviews go to them, or decide themselves (see below).

A packet ends when none of its reviews is open anymore. The next occurrence starts a new one.

## Reviews of accounts

[Accounts](organization.md#accounts) are reviewed on the same dates and in the same mails as review items. The owner sees
the last sign-in, the status and the groups of each account and chooses:

- **Still needed**: the review is finished. It counts as *Approved*.
- **No longer needed**: an alert is raised, as for a reported issue. A comment is optional. Disable the account in the
  directory: the report **resolves itself** once a synchronization finds the account disabled or removed. If you settle it another
  way, record the resolution on the review's page.

Reviews of accounts carry the badge *Account* in the list. The buttons above the list show only one kind of review. If you decide several reviews at once, **Approve** means *Still
needed* and **Report an issue** means *No longer needed*. A review waits as **Blocked** while the directory data is
older than the maximum snapshot age.

## Decide or cancel several reviews

On the *Actionable*, *Fallback*, *Blocked* and *Overdue* tabs, tick reviews (the header box selects the whole page, up
to 500 with *Rows per page*) and choose:

- **Approve** or **Report an issue** (with a comment) for open reviews. The decision is recorded with your account and
  replaces the owner's. A review that changed in the meantime is skipped.
- **Cancel reviews** for open or blocked reviews. Owners are not notified; their links stop working.

**Cancel all in this view** below the list cancels every open and blocked review of the current tab and filter, on
all pages. Cancelled review items get their next review at the next scheduled date; *Start a manual review* on a review item
starts one earlier. Every decision and cancellation is recorded in **Activity**.

For review items in the **Fallback** tab you can instead **assign owners** under *Review items* or *Owners*: open reviews are
rerouted to the owner and announced in their next mail. A single review can also be decided under **Decide as
administrator** or cancelled with **Cancel review** on its page.

## A review's page

The page of a review shows:

- **Status**: when it was opened, its scheduled occurrence (or *Manual review*), the deadline, where it was routed and
  why, its packet and when it was announced by mail.
- **Decision**: who decided, when, from which IP address, whether it was after the deadline, and the comment. Behind a
  reverse proxy the address is the browser's only if the proxy is listed under
  [trusted proxies](../operations/admin-access.md); otherwise it is the proxy's. Decisions from releases before 1.8.0
  have no address.
- **Membership snapshots**: every snapshot version with direct and effective members. A new version is taken when the
  membership changes while the review is open; the owner sees it on the review page and gets it in the next follow-up.
- **Recent delivery jobs**: the invitation, follow-up and reminder emails of its packet, their state, attempts and
  errors.

## Reissue a link

While a review is open or blocked, these actions are available:

- **Send the review mail again** checks the routing and sends the recipient one email with a new link for all open
  review items of their packet. The old link stops working at once. Use it when an owner lost the
  email, or after the deadline when their link expired: the new one works for the full response time. If the owner's
  mailbox rejected mail before, this tries it again, so use it also once the mailbox is repaired.
- **Move to the fallback mailbox** routes the review to the fallback instead, for example when the owner is on leave.
  It appears in the *Fallback* tab and in the next fallback summary, at most once a day.
- **Cancel review** closes it without a decision. The owner is not notified.

## Resolve a reported issue

When an owner reports an issue, the review moves to **Issue reported**, an alert is raised and the next digest is sent
immediately. Fix the membership in the directory, then on the review's page:

1. Describe what was done in **Resolution note** (required).
2. Optionally tick **Request a fresh review** to start a new review that the owner can confirm after the change.
3. Choose **Record resolution**.

A report that an [account](#reviews-of-accounts) is no longer needed resolves itself when the account is disabled.

Acre records decisions; it never changes directory access itself.

## Overdue reviews

After the deadline, the review stays open and is marked **overdue**. The dashboard counts overdue reviews and an alert
lists them. The owner can still decide; the decision is marked *after the deadline*. The next scheduled occurrence
closes the review as expired.
