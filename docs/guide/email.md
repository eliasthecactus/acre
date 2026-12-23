# Email delivery

Acre sends review mails (invitations, follow-ups, reminders) and alert digests through an SMTP server or through
Exchange Online. Choose one in *Settings → Email delivery*.

![Email settings](../assets/screens/email.png)

## SMTP or Exchange Online

| | Use it for |
| --- | --- |
| **SMTP** | Your own mail server or relay, or another provider. The fields are described below. |
| **Exchange Online** | A Microsoft 365 mailbox, without a mailbox password. Follow [Exchange Online](exchange-online.md). |

Saving one of them switches to it and requires a new test. The settings of the other one stay stored, encrypted.

## SMTP

| Field | Meaning |
| --- | --- |
| **SMTP server hostname** | The relay, for example `smtp.example.com`. Use the name on its certificate. |
| **SMTP port** | Usually `465` for implicit TLS, `587` or `25` for STARTTLS. |
| **Transport security** | *Implicit TLS*, *Mandatory STARTTLS* or *Unencrypted (internal relay only)*. |
| **Sender mailbox** | The `From` address, for example `acre@example.com`. |
| **Sender name** | The name mail programs show as the sender, for example `IT Security`. Empty uses the application name from *Branding*. Changing it does not require a new acceptance test. |
| **Relay username and password** | Optional. Leave both empty for an unauthenticated relay. Stored encrypted; leave empty to keep the stored values. |

> [!WARNING]
> **Unencrypted SMTP**
>
> Review invitations contain personal links: whoever has one can record a decision. Unencrypted, anyone on the network
> path to the relay can read them. Choose *Unencrypted* only for a relay in a trusted network that cannot offer TLS.
> It works only without relay credentials, so a password never travels in clear text, and switching to it is recorded
> in **Activity**. Most relays (Exchange, Postfix) offer STARTTLS on port 25: prefer that, with your CA uploaded
> under *Trusted CAs*.

The relay's certificate must be trusted. For an internal CA, upload its root under *Settings → Trusted CAs* (see
[Certificates and trust](../operations/certificates.md#enterprise-ca-for-ldaps-and-smtp)).

## Test emails

The **Send a test email** box sends with the **saved** settings:

| Email | What it is |
| --- | --- |
| **Test message** | A short message confirming that delivery works. |
| **Review invitation** | A sample owner mail with example review items. |
| **Review reminder** | The same as a reminder. |
| **Summary for the fallback mailbox** | A sample of the summary for review items without a reachable owner. |
| **Alert summary** | A digest of the currently open alerts, or two examples if there are none. |

Choose the recipient and the language. Samples carry `[Sample]` in the subject and use your branding.

> [!NOTE]
> **The acceptance test**
>
> A **test message to the fallback mailbox** is the acceptance test: invitations are only sent after one succeeded
> with the current settings. Changing how mail is sent or the fallback mailbox requires a new test. Other test
> emails only report whether the mail server accepted them.

An accepted mail has not necessarily reached the inbox. Check spam filters, SPF, DKIM and DMARC for the sender domain.

## Who gets which email

| Email | Recipient | Language |
| --- | --- | --- |
| Invitation, follow-up and reminder | The effective owner: one mail for all its review items per occurrence | The owner's `preferredLanguage` from the directory if supported, otherwise the organization language |
| Fallback summary | The fallback mailbox: one mail for all review items without a reachable owner | Organization language |
| Alert digest | The fallback mailbox | Organization language |
| Test emails | The chosen recipient | The chosen language |

Mails to the fallback mailbox link to the administration: the review summary, membership changes and alerts. If the people
who read the mailbox cannot sign in there, turn off **Link to the administration in mails to this mailbox** under
*Settings → General*. The mails then say the same without links.

See [Review mails](reviews.md#review-mails) for when they are sent. Emails are sent as HTML with a plain-text alternative.

## Mail design

**Settings → Mail design** sets how every mail looks: reviews, reminders, change summaries, the fallback mailbox and
alerts. The name, colour and support contact come from [Branding](branding.md).

| Template | Looks like | Good for |
|---|---|---|
| **Standard** | A card with the logo on top, the items in a box and a button. | Most organizations. |
| **Plain** | A letter: "Hello", the text, a list, a link and the closing lines, without a card or button. | Classic Outlook for Windows, and recipients who distrust formatted mails. |
| **Bold** | A header band in the brand colour with the logo and title, and a wide button. | Making review mails stand out in the inbox. |

- **Header**: the logo (the name when there is no logo), only the name, or both.
- **Greeting**: how review and change mails address the owner. *Formal* opens with "Hello Alex Smith" ("Guten Tag
  Max Muster"), *informal* with "Hi Alex" ("Hallo Max"), *none* starts with the text. Names come from the first and
  last name in AD or Entra ID and are read at the next directory sync. Without a first name, both greetings use the
  formal form with the display name. Mails to the fallback mailbox and alerts never carry a name. The greeting and the closing lines use the
  same font and size as the rest of the text, Outlook included.
- **Closing lines**: optional text at the end of every mail, in German and English; each recipient gets their
  language. The plain template closes with "Kind regards" and the name when it is empty.
- **Logos for mails**: mail clients show neither SVG nor WebP, so mails use PNG or JPEG only. Upload a *mail logo*
  (transparent background, about 400 × 120 pixels) and optionally a *mail logo for dark mode* with light lettering.
  Without a mail logo, Acre uses the branding logo or icon if it is a PNG or JPEG; otherwise the header shows the name.
  Logos are embedded in the mail, so Outlook shows them without "download pictures".
- **Preview**: shows a sample review mail in the chosen template, light and dark, before you save. For a final check,
  send a sample under *Test emails* and open it in Outlook in both modes.

### Dark mode

Mails carry a light design and a dark one. Apple Mail, Outlook on the web, the new Outlook for Windows and Outlook
for Mac, iOS and Android switch to the dark design and to the dark logo. Without a dark logo, the light logo keeps a
small white frame in dark mode so dark lettering stays readable.

Classic Outlook for Windows and Gmail recolour mails themselves; a mail cannot turn that off. The templates are built to
survive it: buttons have a border in the brand colour and logos should have a transparent background. If mails look
wrong in classic Outlook, the *Plain* template is the most robust choice.

## Delivery and retries

Emails are queued in a durable outbox and sent by the background worker. Temporary errors are retried with increasing
delays: six attempts within the first half hour, then hourly for about three days. So nothing is lost when the relay is
down over a weekend. A definitive rejection of an owner's address reroutes the owner's open reviews to the fallback mailbox.
Failed jobs raise an alert; the dashboard counts them, and **Activity → Mail delivery** lists every job with its
state, attempts and error.

Errors that waiting does not fix, such as wrong credentials, a missing permission or an untrusted certificate, fail at once. Fix the
cause, then choose **Retry failed mail** at the top of **Activity → Mail delivery**: it sends everything again that
failed in the last seven days, and brings forward mail that waits for its next attempt. Older mail has **Send again** in
its row. Review mails get a new link. Mails whose reviews are closed meanwhile are cancelled instead.

Alert digests group everything that changed: reported issues go out at once, other alerts wait at least five minutes
after the previous digest, and one digest lists at most 25 alerts. After 12 digests within 24 hours, further digests
wait an hour, so a condition that keeps coming and going cannot trip the mail brake. While a digest waits to be sent, no
second one is queued: after an outage or a pause, one digest lists what is still open.

## Pause and mail brake

**Activity → Mail delivery** shows at the top whether mail is being sent and how many mails are waiting:

- **Pause sending** holds every mail in the queue. Nothing is lost.
- **Resume sending** sends the queue.
- **Discard queued mail** cancels every waiting mail and invalidates its links. Open reviews are announced again in
  one bundled mail per recipient, at the earliest after 24 hours. Alerts appear again in the next digest.
  Reminders and change summaries are not sent again; the changes stay in **Activity → Changes**.

The **mail brake** under *Settings → Email delivery* protects mailboxes from floods: if one recipient would get more
mails within 24 hours than allowed (default 50), Acre pauses all sending, raises an alert and waits for an
administrator to resume. `0` turns the brake off. Normally a recipient gets one mail per occurrence, at most one
follow-up a day and one reminder, so the default leaves a lot of room.

To start a container without sending anything, set the environment variable `Acre__PauseMail=true`. Sending stays
paused, whatever the console says, until the variable is removed and the container restarted. Use it after a restore,
when moving to a new host, or to inspect the queue before an upgrade.

`Acre__MailSettleMinutes` (default `15`, `0` to `120`) sets how long Acre waits after the first review of a packet is
ready before it sends the invitation.
