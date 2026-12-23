# Localization

## Role

The UI's multilingual support: string dictionaries swapped on the fly (`en`, `ru`), resolved
from `ui.language`, with a flag selector in the window header and a key-parity test guarding
the dictionaries.

## Key Files

- `src/PrivateNetRouting.App/Localization/Loc.cs` — `Loc.S`, `Loc.F`, `Loc.Apply`, `Loc.LanguageChanged`
- `src/PrivateNetRouting.App/Localization/Strings.en.xaml`, `Strings.ru.xaml` — the dictionaries
- `src/PrivateNetRouting.Core/Configuration/AppLanguage.cs` — `Supported`, `Resolve`
- `src/PrivateNetRouting.App/LanguageFlag.cs` — `LanguageOption` + the drawn flag marks

## Behavior

- `auto` follows the system language, by its primary subtag — `RegionalSystemCultureUsesPrimaryTag`. The
  selector shows the resolved language and has no "system" entry; a manual pick writes the concrete
  code.
- The CLI and all machine text from Core (diagnostic lines, step details, logs) stay English by
  contract; the GUI localizes its own headings, state words, hints and controls. The frequent bring-up
  failures (a dead exit, a taken port, a failed health check) are recognised by type and component,
  not by their text, and get a localized message (`ErrorText`); any other is shown verbatim.
- Live state words keep their key, not their text, so a language change relabels them in place.

## Error Handling

- An unsupported code is English — `UnsupportedExplicitPreferenceFallsBackToEnglish`; a missing key
  shows as `[key]`, never as a broken window.

## Invariants

- A new language is one `Strings.<code>.xaml`, one code in `AppLanguage.Supported` and one mark in
  `LanguageFlag`; without the mark it gets the English flag.
- The dictionaries are the only localized text in the repository (rule #1).
- Every dictionary has the same keys and placeholders as the English one, and `Supported` matches the
  files — `DictionaryMatchesEnglishBaseline`, `SupportedListMatchesDictionaries`.

## Related Specs

- [App shell](README.md) — where the selector sits
- [Configuration](../configuration/README.md) — `ui.language`, `AppLanguage`
