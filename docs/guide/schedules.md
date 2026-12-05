# Review schedules

The **global schedule** in *Settings → Review schedule* applies to every group that has no override. A new instance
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

## Overrides and pauses

A group follows the first schedule it finds: its own, then the schedule of its folder or the nearest parent folder
that has one, then the global schedule. The *Review schedule* card on a group's or folder's page says which one
applies.

On a folder's overview, **Use an own schedule for this folder** sets a schedule for every group in the folder and its
subfolders, unless a subfolder or the group has its own.

On a group's page, under *Review schedule*:

- **Use an own schedule for this group** gives the group its own rule with the same fields, for example quarterly
  reviews for a low-risk group (*Every N days*, 91).
- **Pause scheduled reviews of this group** stops new scheduled occurrences. A reason is required and shown on the
  group. Manual reviews remain possible.

## What happens at each occurrence

1. At the send time, the worker starts a review for every due group that has an effective schedule.
2. If the previous review of that group is still open, it is closed as **expired** (superseded) and an overdue alert
   is kept in the history.
3. The new review captures a snapshot and verifies the owner. When both are ready, it joins the owner's packet, and
   the owner gets one invitation for all groups of this run; otherwise the review stays **blocked** until they are.
4. If groups are still open, one reminder is sent after the configured number of days.
5. After the deadline the review is **overdue**: it stays open, and an alert is raised.

## Manual reviews

**Start a manual review** on a group's page starts a review immediately. It does not change the group's scheduled
occurrences. A group can have only one active review; the button links to it if one exists.
