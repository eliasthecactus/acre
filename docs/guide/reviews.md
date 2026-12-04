# Running reviews

**Reviews** lists all reviews with filter tabs (*Actionable*, *Blocked*, *Overdue*, *Unresolved issues*, *All reviews*) and links to each group's
history.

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

## A review's page

The page of a review shows:

- **Status**: when it was opened, its scheduled occurrence (or *Manual review*), the deadline, where it was routed and
  why.
- **Decision**: who decided, when, whether it was after the deadline, and the comment.
- **Membership snapshots**: every snapshot version with direct and effective members. A new version is taken when the
  membership changes while the review is open; the owner is then sent a fresh link.
- **Recent delivery jobs**: the invitation and reminder emails, their state, attempts and errors.

## Reissue a link

While a review is open or blocked, two actions are available:

- **Reissue using normal routing** revokes the current link and sends a new one to the effective owner once membership
  and routing can be verified. Use it when an owner lost the email or the link expired with a session.
- **Reissue to the fallback administrator** sends the review to the fallback mailbox instead, for example when the
  owner is on leave. That link can only be used by an administrator signed in with two factors.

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
