# Languages

Acre ships in **English** and **German** (Swiss conventions: no ß, `1'000` as thousands separator, dates like
`05.11.2026` and times like `13.30 Uhr`).

## Which language is used where

| Where | Language |
| --- | --- |
| Console and public pages | The person's choice in the display menu (cookie), otherwise the browser's preferred language, otherwise the organization language |
| Review invitations and reminders | The owner's `preferredLanguage` from the directory if Acre supports it, otherwise the organization language |
| Alert digests and mail to the fallback mailbox | The organization language |
| Test emails | The language chosen in the test form |
| CSV exports | The person's display language (also decides the separator) |
| Administrator recovery command | The operator's terminal language (`LANG`), otherwise English |

Times are shown in the instance's default time zone; the activity tables name it in their footer.

## Adding a language

Texts live in `Localization/Resources/<language>.json`. To add a language:

1. Copy `en.json` to the new language code and translate every value. Keep placeholders such as `{0}` and `{0:N0}`.
2. Add the code to `Cultures.Supported` in `Localization/Text.cs`.
3. Run the tests: they check that every language has the same keys and placeholders and that every key used in the
   code exists.
