# Email delivery

Acre sends review invitations, reminders and alert digests through an SMTP relay. Configure it in
*Settings → Email delivery*.

![Email settings](../assets/screens/email.png)

## Transport

| Field | Meaning |
| --- | --- |
| **SMTP server hostname** | The relay, for example `smtp.example.com`. Use the name on its certificate. |
| **SMTP port** | Usually `465` for implicit TLS or `587` for STARTTLS. |
| **Transport security** | *Implicit TLS* or *Mandatory STARTTLS*. Unencrypted SMTP is not supported. |
| **Sender mailbox** | The `From` address, for example `acre@example.com`. |
| **Relay username and password** | Optional. Leave both empty for an unauthenticated relay. Stored encrypted; leave empty to keep the stored values. |

The relay's certificate must be trusted by the container. For an internal CA see
[Certificates and trust](../operations/certificates.md).

## Test emails

The **Send a test email** box sends with the **saved** settings:

| Email | What it is |
| --- | --- |
| **Test message** | A short message confirming that delivery works. |
| **Review invitation** | A sample invitation with example group and member counts. |
| **Review reminder** | The same as a reminder. |
| **Alert summary** | A digest of the currently open alerts, or two examples if there are none. |

Choose the recipient and the language. Samples carry `[Sample]` in the subject and use your branding.

!!! info "The acceptance test"
    A **test message to the fallback mailbox** is the acceptance test: invitations are only sent after one succeeded
    with the current settings. Changing the SMTP settings or the fallback mailbox requires a new test. Other test
    emails only report whether the relay accepted them.

SMTP acceptance does not prove inbox delivery. Check spam filters, SPF, DKIM and DMARC for the sender domain.

## Who gets which email

| Email | Recipient | Language |
| --- | --- | --- |
| Invitation and reminder | The effective owner, or the fallback mailbox | The owner's `preferredLanguage` from the directory if supported, otherwise the organization language |
| Alert digest | The fallback mailbox | Organization language |
| Test emails | The chosen recipient | The chosen language |

Emails are sent as HTML with a plain-text alternative. PNG, JPEG and WebP logos are embedded; with an SVG logo the
emails show the name instead.

## Delivery and retries

Emails are queued in a durable outbox and sent by the background worker. Temporary errors are retried with increasing
delays, up to six attempts. A definitive rejection of an owner's address reroutes the review to the fallback mailbox.
Failed jobs raise an alert; the dashboard counts them, and **Activity → Mail delivery** lists every job with its
state, attempts and error.

Alert digests group everything that changed: reported issues go out at once, other alerts wait at least five minutes
after the previous digest, and one digest lists at most 25 alerts.
