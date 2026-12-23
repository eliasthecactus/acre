# Review schedules

The **global schedule** in *Settings → Review schedule* applies to every review item that has no
override. A new instance
starts with a monthly review on the 1st at 09.00 in the time zone chosen during setup, a 7-day response window and a
reminder after 5 days.

## Fields

| Field | Meaning |
| --- | --- |
| **Recurrence** | *Weekly*, *Monthly* or *Every N days*. |
| **Start date** | The first possible occurrence. Weekly schedules repeat on this date's weekday. |
| **Local send time** | When invitations are prepared, in the schedule's time zone. |
| **Time zone** | An IANA time zone such as `Europe/Zurich` or `UTC`. Choose it from the searchable list. |
| **Day of month** | Monthly only. If a month is shorter, Acre uses its last day. |
| **Days between sends** | *Every N days* only. |
| **Response window in days** | How long the owner has to decide. Must be shorter than the interval (7 for weekly, 28 for monthly). |
| **Send a reminder after this many days** | Must be at least 1 day after the invitation and before the deadline. |

## Next reviews

Below the fields, Acre lists the next three dates of the schedule with their weekday, and updates them while you edit.
The page of a review item or folder also shows its **Next review**, with inherited schedules and pauses taken into
account. *Starts shortly* means that the review is due and starts within the next minutes. *None* comes with the reason:
ignored, paused or, for an account, disabled. The Entra copy of an AD account or group shows the next review of the original.

The dates cover scheduled reviews only. A manual review, or a membership change set to *Start a review*, can start
one sooner.

> [!IMPORTANT]
> A schedule whose latest date has already passed starts a review **right away** for every review item that had none for
> that date, and closes a review that is still open as expired. Before you save such a schedule, Acre shows how many
> reviews would start, and saves only after you confirm. To start later, choose a start date in the future.

## Overrides and pauses

A review item follows the first schedule it finds: its own, then the schedule of its folder or the nearest parent folder
that has one, then the global schedule. The *Review schedule* card on a review item's or folder's page says which
one applies.

On a folder's overview, **Use an own schedule for this folder** sets a schedule for every review item in the folder and
its subfolders, unless a subfolder or the review item has its own.

On a review item's page, under *Review schedule*:

- **Use an own schedule for this review item** gives the review item its own rule with the same fields, for example
  quarterly reviews for a low-risk review item (*Every N days*, 91).
- **Pause scheduled reviews of this review item** stops new scheduled occurrences. A reason is required and shown on
  the review item. Manual reviews remain possible.

To exclude review items from every kind of review, put them in an [ignored folder](organization.md#ignored-folders).

[Accounts](organization.md#accounts) follow the same schedules. An account that Acre sees for the first time gets its first review on the
next date, not at once.

## What happens at each occurrence

1. At the send time, the worker starts a review for every due review item that has an effective schedule.
2. If the previous review of that review item is still open, it is closed as **expired** (superseded) and an overdue alert
   is kept in the history.
3. The new review captures a snapshot and verifies the owner. When both are ready, it joins the owner's packet, and
   the owner gets one invitation for all review items of this run; otherwise the review stays **blocked** until they are.
4. If review items are still open, one reminder is sent after the configured number of days.
5. After the deadline the review is **overdue**: it stays open, and an alert is raised.

## Manual reviews

**Start a manual review** on a review item's page starts a review immediately. It does not change the review item's
scheduled occurrences. A review item can have only one active review; the button links to it if one exists.
