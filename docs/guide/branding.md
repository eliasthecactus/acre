# Branding

*Settings → Branding* lets you make Acre look like your organization's own tool. Changes apply immediately to the
console, the sign-in and review pages and the HTML emails.

![Branding settings](../assets/screens/branding.png)

## Options

| Option | Effect |
| --- | --- |
| **Application name** | Replaces "Acre" in the header, page titles, emails and the authenticator entry. The footer then reads "Powered by Acre". |
| **Support contact** | Optional email address shown in the footer of public pages and emails ("Questions? Contact ..."). |
| **Brand colour** | Buttons, links, active navigation and email buttons. Pick one of the suggestions or any hex colour; a live preview shows the result. Text on email buttons switches between white and black for contrast. |
| **Neutral tone** | The grey scale of backgrounds and borders: neutral, slate, gray, zinc, stone or mist. |
| **Typeface** | Inter (bundled), the system font, a serif or a monospace stack. |
| **Corners** | Sharp, default or round. |

## Images

| Image | Use | Recommendation |
| --- | --- | --- |
| **Logo** | Header of console and public pages, emails | Wide format, transparent background, about 4:1 |
| **Logo for dark mode** | Replaces the logo in dark mode | Light variant of the logo |
| **Icon** | Favicon and compact mark | Square, at least 64 × 64 px |

- Formats: PNG, JPEG, WebP or SVG, at most 1 MB each.
- SVG files must not contain scripts, event handlers, embedded HTML or external references; Acre rejects them
  otherwise. Images are served with a restrictive Content Security Policy.
- Emails embed PNG and JPEG logos only, because many mail clients show neither SVG nor WebP. Upload separate mail
  logos under [Mail design](email.md#mail-design); without them, emails use this logo if it is a PNG or JPEG, or show
  the name.
- Without an icon, Acre generates one from the first letter of the name on the brand colour.

Images and the generated stylesheet are cached by browsers and refreshed automatically after every change.

## Display preferences

Independently of the branding, every person can choose light, dark or system appearance and the language in the
**display menu** (account menu in the console, *Display* on public pages). The appearance is stored in the browser;
the language in a cookie.
