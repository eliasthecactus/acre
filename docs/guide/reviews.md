# Running reviews

**Reviews** lists all reviews with filter tabs (*Actionable*, *Fallback*, *Blocked*, *Overdue*, *Unresolved issues*,
*All reviews*) and links to each group's history.

## Lifecycle

```mermaid
stateDiagram-v2
  [*] --> Blocked: scheduled or manual start
  Blocked --> Open: snapshot complete and owner verified
  Open --> Blocked: membership incomplete or owner unverifiable
  Open --> Approved: owner approves
  Open --> IssueReported: owner reports an issue
  Open --> Expired: next occurrence supersedes it
  Blocked --> Expired: next occurrence supersedes it
  Open --> Cancelled: group removed or source disabled
  Blocked --> Cancelled: group removed or source disabled
  Approved --> [*]
  IssueReported --> [*]: resolution recorded
  Expired --> [*]
  Cancelled --> [*]
```

## Review mails

Acre never sends one email per group. Reviews are collected in **packets**: one packet per recipient and schedule
occurrence. Each recipient gets:

| Email | When |
| --- | --- |
| **Invitation** | Once per occurrence, 15 minutes after the first review of the packet is ready, so that all groups of the same run arrive together. If some groups of the run are still blocked, Acre waits for them up to two hours. |
| **Follow-up** | Only if groups were added to the packet afterwards (new reviews, rerouting, new snapshots). At most one a day. |
| **Reminder** | Once, after the configured number of days, if groups are still open. Owners only. |

The **owner mail** is an overview: the number of groups, a few names, the deadline and one link to the
[review page](../reviewers.md). The owner confirms the correct groups together and opens a single group to report a
problem.

The **fallback mail** contains no link. It summarizes why groups have no reachable owner (no owner assigned, owner
disabled, no usable address and so on) and links to the console. Administrators then either assign owners, so the
reviews go to them, or decide themselves (see below).

A packet ends when none of its reviews is open anymore. The next occurrence starts a new one.

## Decide reviews from the fallback mailbox

The **Fallback** tab lists open reviews that have no reachable owner. You can:

- **Assign owners** under *Groups* or *Owners*. Open reviews are rerouted to the owner and announced in their next
  mail.
- **Approve several reviews at once**: tick them and choose **Confirm selected**. Up to 500 per change; a review that changed
  in the meantime is skipped.
- **Decide one review** on its page under **Decide as administrator**, with *Approve* or *Report an issue* and a
  comment.

Decisions are recorded with your account in **Activity**.

## A review's page

The page of a review shows:

- **Status**: when it was opened, its scheduled occurrence (or *Manual review*), the deadline, where it was routed and
  why, its packet and when it was announced by mail.
- **Decision**: who decided, when, whether it was after the deadline, and the comment.
- **Membership snapshots**: every snapshot version with direct and effective members. A new version is taken when the
  membership changes while the review is open; the owner sees it on the review page and gets it in the next follow-up.
- **Recent delivery jobs**: the invitation, follow-up and reminder emails of its packet, their state, attempts and
  errors.

## Reissue a link

While a review is open or blocked, two actions are available:

- **Send the review mail again** checks the routing and sends the recipient one email with a new link for all open
  groups of their packet. The old link stops working. Use it when an owner lost the email.
- **Move to the fallback mailbox** routes the review to the fallback instead, for example when the owner is on leave.
  It appears in the *Fallback* tab and in the next fallback summary, at most once a day.

## Resolve a reported issue

When an owner reports an issue, the review moves to **Issue reported**, an alert is raised and the next digest is sent
immediately. Fix the membership in the directory, then on the review's page:

1. Describe what was done in **Resolution note** (required).
2. Optionally tick **Request a fresh review** to start a new review that the owner can confirm after the change.
3. Choose **Record resolution**.

Acre records decisions; it never changes directory access itself.

## Overdue reviews

After the deadline, the review stays open and is marked **overdue**. The dashboard counts overdue reviews and an alert
lists them. The owner can still decide; the decision is marked *after the deadline*. The next scheduled occurrence
closes the review as expired.
