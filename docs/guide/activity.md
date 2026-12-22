# Activity and audit

**Activity** contains the complete history of the instance in five tables:

| Tab | Content |
| --- | --- |
| **Alerts** | Every alert that was opened or materially changed, with its open and cleared time and a link to the affected object. |
| **Directory sync** | Every synchronization run per source: start, end, whether the inventory was complete, and diagnostics. |
| **Changes** | Every membership change a synchronization saw: member added or removed, review item appeared or disappeared, with the review item, its folder and the member. |
| **Mail delivery** | Every invitation, reminder and digest job: state, attempts, next attempt, acceptance time and error. |
| **Audit** | The append-only audit log: time, action, actor, target and outcome. |

![Activity log](../assets/screens/activity.png)

## Search, filter and sort

- **Search** looks in the message or alert code, the source or diagnostic, the review item, member or mail (changes),
  the error message, or (audit) the person, action, target and IP address.
- **Filters** depend on the tab: status or outcome, source, folder and type of change, job type, audit action, and a
  **from/to** date range in the instance's time zone. Selections apply immediately.
- The folder filter on **Changes** includes subfolders and uses the folder a review item is in now. *Root (unplaced)*
  shows review items in no folder.
- Click an action in the audit table to filter by it.
- **Sort** by clicking a column header; click again to reverse the order.
- The footer shows how many entries match and the time zone of the times shown.

Links from other pages open the right tab with a filter, for example a review's delivery history, a source's sync
runs, or the changes of a review item or folder.

## Export

**Export CSV** downloads the rows that match the current filters, in the current order, up to 100'000 rows.

- Column titles and texts are in your display language.
- The separator follows the language: comma for English, semicolon for German, so spreadsheet apps open the file
  directly.
- Times are ISO 8601 with offset, for example `2026-12-04T13:30:00+01:00`.
- The file is UTF-8 with byte order mark.
- Cells that start with `=`, `+`, `-` or `@` are prefixed with `'`, so spreadsheets do not run them as formulas.

## The audit log

The audit log records:

- sign-ins and sign-outs with the browser's IP address, including rejected ones and locked accounts; an email address
  that belongs to no account is recorded as `unknown`, because people type passwords into the wrong field,
- users: added, reset and removed, role changes, password and recovery code changes, two-factor sign-in and recovery,
- setup,
- changes to settings, branding, schedules, folders, placements and owners,
- directory sources: creation, changes, connection tests and sync requests,
- reviews: start, snapshots, routing changes, reissues, decisions and resolutions,
- delivery outcomes of every email and SMTP tests.

The database rejects updates to audit rows. Entries are removed only by the **retention** setting
(*Settings → General*, default 365 days), which also removes closed reviews and their snapshots.
