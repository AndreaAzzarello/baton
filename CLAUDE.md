# Baton — regole per Claude Code

Baton, download manager per Windows: C# / .NET 10 / WPF (tema Fluent), più estensione MV3 per Chromium e Firefox.
Fino alla 1.1 si chiamava DownloadManager (la cartella del progetto ha ancora quel nome: non rinominarla). Licenza MIT, repository GitHub `AndreaAzzarello/baton`.
I tag e le release pubblicati restano dove sono: le release sono firmate e gli aggiornamenti si basano su quei tag, quindi spostarli romperebbe aggiornamenti e verifica delle firme.
L'utente scrive in italiano: rispondi in italiano; codice e commenti in inglese.

Le regole generali (piano, conferme, report finale) e il vault delle lezioni stanno in `~/.claude/CLAUDE.md`.

## Finito quando
`dotnet build Baton.slnx` e `dotnet test Baton.slnx` passano con zero avvisi; il test include i test Node dell'estensione, `HardCodedTextTests` e `WindowGalleryTests`. Nel report dichiara ciò che non hai provato: prove reali nei browser, installer, firma, Firefox/AMO. A fine fase usa la skill `fine-fase`.
Prima di ogni commit: `dotnet build Baton.slnx --no-incremental` (la build incrementale nasconde gli avvisi CA1416).

## Vincoli permanenti
- Usa solo codice originale, grafica, icone e nomi propri: niente materiale di altri prodotti.
- Di "Download with…" (MPL 2.0) riprendi solo idee, mai codice (dichiarato nei README).

## Architettura (dove mettere le cose)
- `src/Baton.Core` — motore senza UI: `DownloadService` (code, scheduler, quote), `DownloadJob` (file a segmenti) e `Media/MediaJob` (HLS/DASH, lingue audio, sottotitoli WebVTT, DASH multi-periodo) dietro `IDownloadJob`, `Grabber`
  (`GrabberEngine` scansione statica con AngleSharp, `RobotsTxt`, `HostThrottle`, `TrapGuard`, `LocalPaths` per percorsi sicuri,
  `GrabberService` progetti, sincronizzazione e pianificazione), `Net` (trasporti HTTP/FTP, proxy, PAC), `Security` (credenziali DPAPI, certificati), `Integration` (protocollo con l'estensione, `MessageValidator`, host nativo, pipe), `Platform` (registro), `DownloadStore` (SQLite), `Resources/Strings.resx`.
- `src/Baton.Protocol` — senza dipendenze, trim/AOT-safe: `Messages` e DTO (`ChannelMessage`/`ChannelReply`), `ChannelClient` (client della pipe), `ProtocolJson` (source generator), `PipeNames` (nome pipe uguale per app e CLI), `Origins`, `Urls`, `RequestContext`. Namespace `Baton.Core.Integration`/`Baton.Core`.
- `src/Baton.Cli` — `batonctl.exe`: parla con l'app solo via `Baton.Protocol` (`ArgParser`, `CliApp`); codici di uscita 0/1/2/3/4, `--json`; avvia `Baton.exe --tray` se chiusa. Viaggia nel pacchetto firmato `baton-extension-<v>.zip` (`ExtensionPackage.CliName`).
- `src/Baton.App` — WPF in MVVM: `ViewModels`, `Views`, `Services` (dialoghi, tray, tema, notifiche). Le view model non creano finestre: passano da `IDialogService`.
- `extension/` — sorgente unico dell'estensione, caricabile così com'è in Chromium; `node tools/build-extension.mjs` crea `dist/chromium` e `dist/firefox`. Logica pura in `rules.js` (testata con Node).
- `src/Baton.App/Controls/ListSelection.cs` — mouse delle liste come in Esplora file; stili `ListCell`/`ListRow` in `Themes/Controls.xaml` (selezione disegnata dalle celle). Usali per ogni nuovo DataGrid.
- `docs/brand/kit` — brand kit ufficiale, fuori dalla licenza MIT: non ridisegnarlo; `docs/brand/brand.mjs` ne ricava solo i formati mancanti, `tools/make_icons.py` compone `app.ico`.
- `installer/Baton.iss` — installer Inno Setup per utente (AppId fisso, uguale a `SystemRegistration.UninstallKey`): la logica
  sta in `Baton.exe --setup-check/--import-data/--uninstall` (`SetupCommands`, `Core.Setup.SetupCheck`). Portable =
  `portable.flag` accanto all'exe (`AppEnvironment.IsPortable`, dati in `Data`, registro tramite `PortableUserRegistry`).
  Pacchetti: `tools/build-packages.ps1` (Inno 6 in `%LOCALAPPDATA%\Programs\InnoSetup6`), manifest `tools/make-manifests.ps1`.
- `tests/` — xUnit con server locali (HTTP, FTP/FTPS, proxy, fixture HLS/DASH, sito multi-host `GrabberTestSite`) e `tests/extension` (`node --test`), eseguiti anche da `dotnet test`; `tests/Baton.UiTests` prova le liste WPF in-process (finestra fuori schermo, Ctrl/Maiusc solo sul thread del test con `SetKeyboardState`, senza simulare input sul desktop dell'utente).

## Comandi
- Usa `"C:\Program Files\dotnet\dotnet.exe"`: quello x86 viene prima nel PATH.
- Build `dotnet build Baton.slnx`; test `dotnet test Baton.slnx`; pubblicazione `dotnet publish src\Baton.App -c Release -r win-x64 -o publish` e `dotnet publish src\Baton.Cli -c Release -r win-x64 --self-contained -o publish` (batonctl.exe, single-file con trimming, ~14 MB; Native AOT non è possibile senza linker MSVC).
- Il progetto ha il suo repository git; anche la home dell'utente è un repo: non fare commit lì.
- PowerShell 5.1 toglie le virgolette al JSON passato ai programmi esterni: passa i messaggi tramite file.

## Dati, registro, sicurezza
- Database: ogni modifica di schema incrementa `PRAGMA user_version` (`DownloadStore.SchemaVersion`) con un `MigrateToN`, eseguito in un'unica transazione dopo il backup `downloads.db.v<N>.bak`. I download esistenti non devono andare persi: il DB reale contiene quelli dell'utente.
- Il registro si tocca solo tramite `IUserRegistry` / `SystemRegistration` (avvio con Windows, host nativo `com.andreaazzarello.baton` per Chromium e Firefox, notifiche, link `baton:`). I test vietano il registro reale (`WindowsUserRegistry.Forbidden`): non aggirare il divieto.
- Dati in `%LOCALAPPDATA%\Baton`: al primo avvio `LegacyData` copia (senza spostare) `%LOCALAPPDATA%\DownloadManager`;
  `SystemRegistration.RemoveLegacy` toglie le registrazioni del vecchio nome. Le entropie DPAPI e il testo firmato degli
  aggiornamenti contengono ancora "DownloadManager": non cambiarli (segreti e firme esistenti diventerebbero illeggibili).
- Segreti (password, cookie, campi dei moduli) cifrati con DPAPI: non finiscono in chiaro nel DB, nei log o nell'interfaccia. Ogni messaggio dal browser passa da `MessageValidator`.
- Protocollo con l'estensione versionato (`Messages.ProtocolVersion`, ora 3: `grab`, lingue e sottotitoli) e retrocompatibile con le estensioni precedenti.
- Grabber: solo HTML/CSS statici (nessuno script), robots.txt rispettato per impostazione, ogni percorso locale passa da `LocalPaths`
  (resta dentro la cartella della copia), le espressioni regolari dell'utente solo con `RegexOptions.NonBacktracking`.
- Rilascio: la procedura (tag `v*` → `release.yml`, SignPath, firma ECDSA, pubblicazione) è in `docs/SIGNING.md`. Vincoli: `tools\sign-release.ps1 -Exe <file>` si esegue sui file già firmati con Authenticode, perché Authenticode cambia l'hash; la chiave ECDSA non va mai nella CI.
- Aggiornamenti firmati (dalla 1.1.0): le chiavi private stanno solo in `%LOCALAPPDATA%\Baton-signing` o, se create prima della
  rinomina, `%LOCALAPPDATA%\DownloadManager-signing` (lì c'è la principale `b80f666050fcbc7d`; `tools\sign-release.ps1` le legge entrambe)
  e non vanno nel repository né nell'output; le pubbliche sono in `src/Baton.Core/Updates/release-keys.txt`. I test usano chiavi proprie, mai quella reale.
- Firma di Firefox: `tools\sign-firefox.ps1` legge `AMO_JWT_ISSUER`/`AMO_JWT_SECRET` dall'ambiente; nessuna chiave nel repository.
  Eseguilo solo su richiesta dell'utente: pubblica su AMO.

## Documentazione
- `README.md` in inglese, breve (presentazione, installazione, verifica, known issues); `README.it.md` è la guida completa in
  italiano: le funzioni nuove vanno descritte lì, e in sintesi nel README inglese. File di comunità: `CONTRIBUTING.md`,
  `CODE_OF_CONDUCT.md`, `.github/ISSUE_TEMPLATE`, `.github/PULL_REQUEST_TEMPLATE.md`.

## Testi e accessibilità
- La fonte dei testi sono i file `locales/app/<codice>.json` e `locales/extension/<codice>.json` (`en` e `it` obbligatori; `_meta.status`
  `complete` o `draft`: i generatori emettono solo le `complete`). `python tools/make_resx.py src` genera `Strings.resx` (inglese, neutra) e
  `Strings.<codice>.resx` (segnala chiavi mancanti o inutilizzate, si ferma su segnaposto diversi); `python tools/make_locales.py extension`
  genera `_locales/<codice>/messages.json`. Con `--check` non scrivono e falliscono se i file generati sono diversi da `locales/` (lo fa
  `LocaleFilesTests`, quindi anche la CI). `src/languages.props` (lingue `complete` dell'app: `SatelliteResourceLanguages` e metadato `BatonLanguages`
  di `Baton.Core`) lo scrive `make_resx.py`; `LocaleContentTests` controlla copertura (≥ 95 %, `it` 100 %), segnaposto, HTML, limiti dello store. I file generati non si modificano a mano. In XAML `{l:Loc Chiave}`, non `x:Static`
  (non segue il cambio di lingua dal vivo); menu nel codice con `.Text(nameof(Strings.X))`. `WindowGalleryTests` controlla i testi tagliati in en/it (`BATON_SHOTS` per gli screenshot).
- Ogni controllo ha `AutomationProperties.Name` e la navigazione da tastiera; nell'estensione aria-label, focus visibile e tema chiaro/scuro.

## Prove reali: non toccare i dati né il Desktop dell'utente
- Usa la skill `prova-reale` (browser: `chromium-trial.mjs`, `firefox-trial.mjs`; grabber: `grab-trial.ps1` sul sito locale
  `/grab/` o su books.toscrape.com con pochi giri): app isolata con `BATON_DATA` (registro in memoria, pipe e istanza propria; `DOWNLOADMANAGER_DATA` da sola isola allo stesso modo, accanto a `BATON_DATA` indica i dati 1.1 da migrare), cartella di lavoro `%TEMP%\dm-trials`, cartelle delle categorie riportate lì prima di scaricare (quelle reali puntano al Desktop).
- L'utente lavora al PC durante le prove: non simulare input di mouse o tastiera sul desktop. App solo via UI Automation (`tools/trials/ui.ps1`, screenshot con `shot.ps1 -NoFront`); browser solo headless con profili temporanei.
- Installer, portable, Scoop: `install-trial.ps1` (installa in `dm-trials\inst` con `BATON_DATA`; si rifiuta se Baton è
  installato davvero), `portable-trial.ps1` (alla domanda sull'host nativo rispondi sempre «No»), Scoop solo in `dm-trials\scoop` con
  `XDG_CONFIG_HOME` reindirizzato e PATH ripristinato con il suo tipo. Pulsanti di Inno: `ui.ps1 -Action click` (BM_CLICK).
- Toast veri da un'app isolata: `BATON_TOAST_TRIAL=<file>` (vale solo con `BATON_DATA` impostata; testato) li mostra e ne registra l'XML; procedura nella skill `prova-reale`.
- A fine prova `tools\trials\finish.ps1` (prima senza `-Apply`): niente processi di prova aperti, nessuna traccia di Firefox portabile nel registro.

## Fine fase
Usa la skill `fine-fase`. L'app reale dell'utente è installata con l'installer in `%LOCALAPPDATA%\Programs\Baton`; `publish\` è solo l'output di build. Estensioni (Chromium e Firefox), notifiche e host nativo devono puntare a quell'exe, senza riferimenti a build di prova o a `publish\` nel registro e senza voci non richieste nella chiave Run.

## Hook del progetto (`.claude/hooks`)
- `guard.ps1` blocca la scrittura su `...\CurrentVersion\Run` e `NativeMessagingHosts` e le cancellazioni sul Desktop fuori dal progetto. Se un comando legittimo viene bloccato, spiega all'utente cosa serve invece di aggirare il blocco.
- `extension-check.ps1` controlla sintassi e test Node dopo ogni modifica in `extension/`; `stop.ps1` fa una build incrementale a fine risposta e segnala i processi di prova rimasti. Test degli hook: `.claude\hooks\test-hooks.ps1`.

## Flusso e strumenti
Dettagli e tabella strumento→compito: `docs/dev/claude-tooling.md`.
- All'inizio di ogni sessione leggi le ultime 3 voci di `HISTORY.md` (diario di sviluppo nella radice, pubblico: voci datate AAAA-MM-GG, la più recente in alto, 5-8 righe ciascuna; una voce a ogni commit tuo e a ogni autosave, con la stessa data si aggiorna la voce invece di duplicarla; mai dati sensibili né percorsi personali, solo percorsi relativi al repository; non sostituisce `CHANGELOG.md`, che è per gli utenti).
- Funzione nuova rilevante (1.4 Automation, funzioni con agenti/AI): `/grill-me` prima di scrivere il piano.
- Controlla `/context`: oltre ~60% proponi `/handoff` e salvalo in `%USERPROFILE%\Documents\ClaudeVault\prompt\baton-handoff-AAAA-MM-GG.md` (se esiste già nello stesso giorno aggiungi `-2`, `-3`…, non in %TEMP%); ricordami di aprire una nuova sessione incollandolo.
- Decisioni architetturali → `ClaudeVault\decisioni\` (un file per decisione: data, contesto, scelta, alternative scartate); lezioni → `ClaudeVault\lezioni\`.
- Il vault ClaudeVault è locale dell'autore: se `%USERPROFILE%\Documents\ClaudeVault` non esiste (clone nuovo), salta handoff, decisioni e lezioni senza crearlo.
- Ponytail resta spento durante lo sviluppo (`/ponytail off`); si usa solo per le revisioni finali.
- Non usare mai la modalità bypassPermissions in questo progetto.
- GitHub (repository pubblico): mai creare, modificare o chiudere issue, PR, commenti, etichette o release senza la mia conferma esplicita ogni volta (le regole `ask` in `.claude/settings.json` lo impongono per `gh`).

## Grafo del codice (Graphify, locale, solo codice)
- Prima di esplorare file per «dove si gestisce X», «chi chiama Y» e prima di modifiche su più moduli, interroga il grafo: `graphify affected "Simbolo" --depth 1` (chi lo usa), `graphify explain "Simbolo"`, `graphify path "A" "B"`. Funziona per nome di simbolo; le domande libere (`graphify query`) sono rumorose. Nome ambiguo → usa l'id che l'errore elenca.
- Rigenera dopo modifiche strutturali: `graphify update .` (incrementale); da zero `graphify extract . --code-only --force`. `graphify-out/` è git-ignored; esclusioni in `.graphifyignore`.
- A ogni fase o versione e dopo ogni modifica strutturale (nuovo progetto, spostamento di tipi, nuovi servizi): `graphify update .` e una query di prova su un simbolo nuovo; poi decisioni e lezioni nel vault (solo se esiste). Il riepilogo finale dichiara «grafo aggiornato: sì/no» e «vault aggiornato: file». Nessun hook git: costerebbe ~7 s a commit; la regola vive in `/fine-fase`.
- Mai Graphify Cloud, mai senza `--code-only` (le variabili `GRAPHIFY_*` sono in `.claude/settings.json`).

## Agent skills
### Issue tracker
GitHub Issues di `AndreaAzzarello/baton` (`gh`); ogni scrittura solo dopo conferma. Vedi `docs/agents/issue-tracker.md`.
### Domain docs
Single-context; le decisioni (ADR) stanno nel vault, non in `docs/adr/`. Vedi `docs/agents/domain.md`.
