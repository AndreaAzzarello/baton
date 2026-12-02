# Contributing to Baton

Thanks for your interest! Bug reports, translations, documentation and code are all welcome.
*In italiano: vedi [più sotto](#contribuire-in-italiano).*

## Before you start

- **Security issues**: never in a public issue. Follow [SECURITY.md](SECURITY.md) (private report on GitHub).
- **Bugs and ideas**: open an [issue](https://github.com/AndreaAzzarello/baton/issues/new/choose) with the templates; for
  larger changes, discuss them in an issue first.
- Everyone taking part follows the [Code of Conduct](CODE_OF_CONDUCT.md).

## Build and test

Requirements: Windows 10/11 x64, [.NET 10 SDK](https://dotnet.microsoft.com/download), [Node.js](https://nodejs.org) 22 or later.

```powershell
dotnet build Baton.slnx          # must build with zero warnings
dotnet test Baton.slnx           # xUnit (local HTTP/FTP/proxy servers), WPF UI tests, extension tests (node --test)
node tools/build-extension.mjs   # dist\chromium and dist\firefox
```

Run the app on separate data while you work, so your own downloads are never touched:
`$env:BATON_DATA = "$env:TEMP\baton-dev"; dotnet run --project src\Baton.App`. With `BATON_DATA` the app keeps its
registry entries in memory and uses its own pipe and single-instance lock. Tests must never touch the real registry: any
access fails the test.

## Where things live

| Path | What |
|---|---|
| `src/Baton.Core` | Engine without UI: downloads, queues, network, media, grabber, browser protocol, SQLite store |
| `src/Baton.App` | WPF app (MVVM): view models never open windows themselves, they go through `IDialogService` |
| `extension/` | The browser extension (Manifest V3); pure logic in `rules.js`, tested with Node |
| `tests/` | `Baton.Tests` (xUnit), `Baton.UiTests` (WPF lists, in process), `extension` (Node) |

The [full guide](README.it.md#struttura) (Italian) describes every folder.

## Pull requests

1. Fork, create a branch from `main`, keep the change focused on one topic.
2. Add or update tests for what you change; `dotnet build` with zero warnings and `dotnet test` must pass (CI checks both).
3. Fill in the [pull request template](.github/PULL_REQUEST_TEMPLATE.md): what, why, how you tested it.
4. A database schema change needs a new `MigrateToN` step (bump `DownloadStore.SchemaVersion`, backup first): users'
   downloads must never be lost.

## Code style

- C# / .NET 10, nullable enabled, the conventions already in the file you touch; code and comments in **English**.
- Comments explain *why*, not *what*. Small, readable changes beat clever ones.
- Every control has an accessible name (`AutomationProperties.Name`) and keyboard navigation; in the extension,
  `aria-label`, visible focus, light and dark theme, contrast ≥ 4.5:1.
- Secrets (passwords, cookies, form fields) are encrypted with DPAPI and never logged; every browser message goes
  through `MessageValidator`.
- Only original code. No code, graphics, icons, names or trademarks of other products; ideas from other open-source
  projects are fine when credited, their code is not copied.

## Texts and translations

Texts are generated, never edited by hand:

- **App**: the texts are `locales/app/<code>.json` (key and text, one file per language); run `python tools/make_resx.py src`
  to regenerate `Strings.resx` (English, the neutral language) and `Strings.<code>.resx` (it reports missing and unused keys and
  stops on different placeholders). In XAML use `{l:Loc Key}`, so the text follows a language change at once.
- **Extension**: `locales/extension/<code>.json`; run `python tools/make_locales.py extension`.
- **Check**: both generators take `--check` (write nothing, fail if a generated file differs from `locales/`); the unit tests run it, so
  CI fails when a JSON file changes without the generated files.
- **Layout**: `python tools/make_resx.py src --pseudo` adds a pseudo-language 40% longer; `WindowGalleryTests` (with
  `BATON_SHOTS=<folder>` for pictures) opens every window in every language the app ships and fails on cut texts.

### Translating Baton

A new language needs no change to the code: two JSON files and the two generators. English (`en`) is the source of the keys and Italian
(`it`) is always complete; no other language is required, and a language joins a release only after the maintainer has reviewed it.

1. **Start from English.** Copy `locales/app/en.json` to `locales/app/<code>.json` and `locales/extension/en.json` to
   `locales/extension/<code>.json`. `<code>` is a language tag with a hyphen: `de`, `fr`, `pt-BR`, `zh-Hans`. For the extension it has to be
   one of [Chrome's locales](https://developer.chrome.com/docs/extensions/reference/api/i18n#locales) (`de`, `pt-BR`, `zh-CN`…; the folder
   is written `pt_BR`), or the browser ignores it. A new language is best announced in an issue first.
2. **Set `_meta`** at the top of each file: `{ "status": "draft", "source": "human" }`. A `draft` is not built, not shipped and not offered in
   Settings, so you can work on it, and push it, without any effect. `source` says where the text comes from: `human`, `machine` or
   `machine-reviewed`. A machine translation (including one made with an AI assistant) can only stay `draft`; it becomes `complete` once a
   person who speaks the language has read all of it and `source` is `machine-reviewed` or `human`.
3. **Translate the values, never the keys.** Keep the placeholders exactly as in English (`{0}`, `{1}` and formats like `{0:dddd d MMMM}`
   in the app; `$1`, `$NAME$` in the extension). Keep the `_` before the access-key letter of a label, and a tag like `<local>` where English
   has it; add no HTML and no `javascript:`. A blank text counts as missing.
4. **Missing texts show English.** A `complete` language needs at least **95 %** of the English texts; the rest falls back to English by
   itself (Windows resources, Chrome and Firefox all do), and the generators list what is missing. Names and descriptions of the extension must
   fit the stores: `extName` at most 45 characters and `extDescription` at most 132.
5. **Run the generators**: `python tools/make_resx.py src` and `python tools/make_locales.py extension`. They stop on an unknown or duplicate
   key, a bad `_meta`, a placeholder that differs from English, or a file name that is not a language code. Then
   `dotnet test Baton.slnx`: it checks the 95 %, the placeholders, the tags, the store limits, and that every window of the app fits in
   your language (`WindowGalleryTests`).
6. **Go `complete`** by changing `status` and running the generators again. In the pull request say who reviewed the translation; the
   maintainer's review is what makes it ship.
7. **Licence and credit.** Translations are contributions like any other: they are under the project's [MIT licence](LICENSE). Put no name or
   contact in the files; credit stays in the git history.

What to expect: each language adds about 0.8 MB to `Baton.exe` (measured: 793,503 bytes, 0.79 MB, for Italian). A user who chose a language that is later
set back to `draft` or removed sees Automatic, and the choice stays stored, so it comes back with the language; built-in names saved in the
database (categories, main queue) that were still the default of that language stay as they are, like a name the user typed.
Windows' own messages (network, disk) arrive in the language of Windows. `batonctl` and the installer have their own, separate texts (English and
Italian).

## Brand

The Baton name, logo and icons ([`docs/brand/kit`](docs/brand/kit)) are not covered by the MIT license and must not be
redrawn or altered in contributions. Missing sizes are derived by `docs/brand/brand.mjs`.

---

## Contribuire (in italiano)

Grazie! Sono benvenuti segnalazioni, traduzioni, documentazione e codice.

- **Vulnerabilità**: mai in una issue pubblica, segui [SECURITY.md](SECURITY.md).
- **Bug e proposte**: apri una [issue](https://github.com/AndreaAzzarello/baton/issues/new/choose) con i modelli; per
  modifiche grandi parliamone prima in una issue.
- **Compilare e provare**: .NET 10 SDK e Node.js; `dotnet build Baton.slnx` (zero avvisi), `dotnet test Baton.slnx`,
  `node tools/build-extension.mjs`. Per provare l'app senza toccare i tuoi dati usa `BATON_DATA` (vedi sopra).
- **Pull request**: un ramo da `main`, una modifica per argomento, test aggiornati, il modello compilato. Un cambio di
  schema del database richiede un passo `MigrateToN` con backup.
- **Stile**: codice e commenti in inglese, commenti sul *perché*, nomi accessibili e navigazione da tastiera per ogni
  controllo, segreti cifrati con DPAPI e mai nei log, solo codice originale e nessun riferimento ad altri prodotti.
- **Testi**: mai a mano nei file generati. App: `locales/app/<codice>.json`, poi
  `python tools/make_resx.py src`; in XAML `{l:Loc Chiave}`. Estensione: `locales/extension/<codice>.json`, poi
  `python tools/make_locales.py extension`. Con `--check` i generatori non scrivono e falliscono se i file generati non corrispondono
  a `locales/` (lo fanno anche i test, quindi la CI).

### Tradurre Baton

Una lingua nuova non richiede modifiche al codice: due file JSON e i due generatori. L'inglese (`en`) è la fonte delle chiavi, l'italiano
(`it`) è sempre completo; nessun'altra lingua è obbligatoria, e una lingua entra in una release solo dopo la revisione di chi mantiene il
progetto.

1. **Parti dall'inglese**: copia `locales/app/en.json` in `locales/app/<codice>.json` e `locales/extension/en.json` in
   `locales/extension/<codice>.json`. Il `<codice>` è un tag di lingua col trattino: `de`, `fr`, `pt-BR`, `zh-Hans`. Per l'estensione deve
   essere uno dei [locali di Chrome](https://developer.chrome.com/docs/extensions/reference/api/i18n#locales) (`de`, `pt-BR`, `zh-CN`…; la
   cartella si scrive `pt_BR`), altrimenti il browser lo ignora. Conviene annunciare la lingua in una issue.
2. **Imposta `_meta`** in cima a ogni file: `{ "status": "draft", "source": "human" }`. Una `draft` non viene compilata, distribuita né offerta
   nelle Impostazioni: ci puoi lavorare, e pubblicarla, senza effetti. `source` dice da dove viene il testo: `human`, `machine` o
   `machine-reviewed`. Una traduzione automatica (anche fatta con un assistente AI) può restare solo `draft`; diventa `complete` quando una
   persona che parla la lingua l'ha letta tutta e `source` è `machine-reviewed` o `human`.
3. **Traduci i valori, mai le chiavi.** Lascia i segnaposto identici all'inglese (`{0}`, `{1}` e formati come `{0:dddd d MMMM}` nell'app;
   `$1`, `$NAME$` nell'estensione), il `_` prima della lettera di accesso rapido di un'etichetta e un tag come `<local>` dove c'è
   nell'inglese; niente HTML e niente `javascript:`. Un testo vuoto vale come mancante.
4. **I testi mancanti si vedono in inglese.** Una lingua `complete` deve avere almeno il **95 %** dei testi inglesi; il resto ricade
   sull'inglese da solo (lo fanno le risorse di Windows, Chrome e Firefox) e i generatori elencano cosa manca. Nome e descrizione
   dell'estensione devono stare nei limiti degli store: `extName` al massimo 45 caratteri, `extDescription` al massimo 132.
5. **Lancia i generatori**: `python tools/make_resx.py src` e `python tools/make_locales.py extension`. Si fermano su una chiave sconosciuta
   o duplicata, un `_meta` sbagliato, un segnaposto diverso dall'inglese o un nome di file che non è un codice di lingua. Poi
   `dotnet test Baton.slnx`: controlla il 95 %, i segnaposto, i tag, i limiti degli store e che ogni finestra dell'app stia nella tua lingua
   (`WindowGalleryTests`).
6. **Passa a `complete`** cambiando `status` e rilanciando i generatori. Nella pull request scrivi chi ha rivisto la traduzione; la
   revisione di chi mantiene il progetto è ciò che la fa entrare in una release.
7. **Licenza e crediti.** Le traduzioni sono contributi come gli altri: stanno sotto la [licenza MIT](LICENSE) del progetto. Nei file niente
   nomi né contatti; i crediti restano nella storia di git.

Cosa aspettarsi: ogni lingua aggiunge circa 0,8 MB a `Baton.exe` (misurati: 793.503 byte, 0,79 MB, per l'italiano). Chi ha scelto una lingua che poi torna
`draft` o sparisce vede Automatica, e la scelta resta salvata, quindi torna con la lingua; i nomi predefiniti salvati nel database (categorie,
Coda principale) che erano ancora quelli di quella lingua restano come sono, come un nome scritto dall'utente. I messaggi di Windows (rete,
disco) arrivano nella lingua di Windows. `batonctl` e l'installer hanno testi propri, a parte (inglese e italiano).
