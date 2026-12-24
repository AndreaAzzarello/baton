# Roadmap

**English** · [Italiano](#italiano)

Where Baton is heading. There are no dates: each item ships when it is ready, tested and signed.

| Status | Meaning |
|---|---|
| **In progress** | being built now |
| **Planned** | decided, after what is in progress |
| **Exploring** | an idea being evaluated: it may change or not happen |

## In progress

### 1.3.x — polish

- **The browser extension updated together with the app**: the in-app update installs the signed extension package of
  the same version next to `Baton.exe`, and Chromium browsers reload it by themselves.
- **Packaging**: the winget package, and code signing of `Baton.exe` and the installer through SignPath Foundation, so
  Windows SmartScreen recognizes the files.

## Done

### 1.4.0 — "Automation", first step

- **Command line** (`batonctl`): add, list, pause and query downloads from scripts, see [docs/CLI.md](docs/CLI.md).
- **Duplicate detection** before downloading the same file again, with notification buttons that work even when Baton is closed.
- **Clipboard monitor**: offers to download a copied link (off by default).
- **IDM-style save folders**: one folder or a subfolder per file type, your choice.

## Planned

### 1.4.1 — "Automation", the local API and rules

- **Local API** on `127.0.0.1` with a token, levels, rate limit and a guard against private networks, see [docs/API.md](docs/API.md).
- **Automatic rules**: site, address, type, size or origin → folder, category, queue, name, scan and more.
- **Activity log** of what the API and the rules did.

### 1.4.2 — "Automation", MCP

- **MCP server** (`batonctl mcp`), so AI agents (Claude Code, Claude Desktop and others) can control Baton: add downloads, read
  their state, manage queues, with levels, fixed limits and an activity log. See [docs/MCP.md](docs/MCP.md).

### 1.4.3 — polish

- **Refinements** after the 1.4.2 review: a wider window gallery (every settings tab, minimum widths, error states), text that is cut
  in a few windows, a check that the generated texts match their sources, uniform terminology, small command-line fixes, and
  network errors shown in the language of the interface.
- Left over from the 1.4.2 review: window gallery and cut texts (C2, C3), checks on the generated texts (C6), terminology (C7),
  small command-line fixes (B11), network errors in the interface language (C8), the `PublicOnly` flag kept in its own column (A27),
  a confirmation in the interface for `open` from the command line (A23), the rule "Rename" for downloads from the browser (it does not
  apply when the browser already gives the name, while the preview shows it), the trial scripts (`*-trial.ps1`) that call `ui.ps1`
  without `-ProcessId`, and the "What" column of the activity log cut. Taken into 1.5 (step 0, done): the UI tests' fixed starting culture, `SHA256SUMS.txt` with LF line endings, `.doc`, `.xls` and `.ppt` among the types "Open when done" refuses, and the project guard's false positive on a read-only `reg query` of the Run key. Left for the guard, kept strict on purpose (a false positive is better than a gap): a read with a redirection, a variable or a parenthesis next to a `New-Item`, and registry paths built from pieces of text, `Invoke-Expression` or `-EncodedCommand`, which a check on the text cannot see.
- Also from the final review of 1.4.2 (not fixed in 1.4.2): the rule form checks numbers as decimals but reads them as integers (`2,5`, `1e3`, `Infinity` pass and are dropped); rules on domains with accents never match (the address arrives as punycode); `ui.ps1` drives the only Baton process even without `-ProcessId` (it can be the real app); `_agentStartedQueues` is not cleared when the scheduler starts or stops the queue or the end action is None; an unknown queue name falls back to the main queue without a word (a category has `NoCategory`); an imported rule whose action queue is missing stays on instead of off; `AgentText` collapses double spaces and cuts long paths (the path an agent gets may not exist); the folder of a rule wins over the category an agent chose; `docs/API.md` calls `url` complete while it has had no query or user info since 1.4.0; and the registry snapshot (before and after a trial or an install) becomes a script of the repository instead of one in a scratchpad.
- **Retries, known limits** (review of 1.5.1): a form (POST) download is still sent again by the retries inside a run and by a queue's "attempts on error"; a manual download due for its automatic attempt can wait behind a queue that fills the limit; a queue with "attempts on error" set to 1 retries less than one with 0 (which gets the automatic attempts).
- **Duplicate rule 3 too eager** (found in the CI of 1.5): a download is paused as a possible duplicate when a finished one has the same size and the same ETag (without one, the same Last-Modified), whatever the address and the name. Parts of an archive of the same size, published in the same second or with an ETag built from date and size, can meet it. To weigh: compare the address or the name as well, or ask for the confirmation only after the hash of the first bytes. No data is lost: the download waits for the user's choice.

### 1.5 — "Speed and launch"

- **A benchmark you can run yourself** (`tools/bench`): a local server with bandwidth, latency, instability, connection limits and no-Range
  scenarios, compared with the browser, curl and a multi-connection command-line downloader; the method and the numbers are in
  `docs/benchmarks.md`.
- **Engine optimizations**, each kept only if it measurably helps: fewer and cheaper checkpoints, `Retry-After`, a fair connection budget per
  host, the first connection reused for data, coalesced writes (adaptive connections were measured and dropped, see Exploring).
- **A lighter download** for people who already have the .NET 10 Desktop Runtime, kept up to date by the signed updater.
- **A new README** and **translations from the community** without touching the code.
- Not in this stage: HLS/DASH (`MediaJob`) keeps its own retry and checkpoint code, HTTP/2 and HTTP/3, a DNS cache.

### 1.6 — "AI, optional and privacy-first"

- **Natural-language commands**: "download all PDFs from this page into Invoices".
- **Assisted grabber filters**: describe what you want, review the rules it proposes.
- **Smart file names** for downloads whose name says nothing.
- **Plain-language error diagnosis**: why a download failed and what to try.

Off by default, with **your own API key**. Cookies, passwords and form data are **never sent**. See [PRIVACY.md](PRIVACY.md).

## Exploring

- Multi-mirror and **Metalink** downloads.
- **Archive auto-extraction** after the download.
- **Statistics**: what was downloaded, when, at what speed (kept on your computer).
- The extension on the **browser stores** (Chrome Web Store, Edge Add-ons, Firefox Add-ons).
- More **interface languages**: the machinery is in 1.5 (`locales/*.json`, see CONTRIBUTING), which languages ship depends on contributions the
  author has reviewed. Not covered yet: `batonctl` and the installer have their own English and Italian texts (the CLI picks the language from
  Windows with its own code, because it is built without culture data).
- **HTTP/2 and HTTP/3** for downloads (they put every segment on one connection, which is what per-connection speed limits punish), and a short
  **DNS cache** (Windows already caches).
- HLS/DASH downloads (`MediaJob`) sharing the engine's retry, `Retry-After` and checkpoint code.
- **Signature that carries the file's role** (a second statement format next to `version + name + SHA-256`), so a signed file cannot stand in for another role on a client that does not restrict names (limit of 1.1 to 1.4.2, `docs/SIGNING.md`).
- **Pin the SignPath action** in `release.yml` to a full commit hash instead of the movable `@v2` tag, and check that the SignPath policy limits the refs that can sign.
- **Adaptive connections**: to try again only with tests on real servers (real slow start). The local benchmark cost 6 % on S1 with a simulated slow start, so it was dropped (`docs/benchmarks.md`).

### Cross-platform 2.x

- The interface on **Avalonia**, then **Linux** (AppImage/Flatpak) and possibly **macOS**.

---

## Italiano

Dove va Baton, senza date: ogni punto esce quando è pronto, provato e firmato. Stati: **In progress** (in corso),
**Planned** (deciso), **Exploring** (idea da valutare, può cambiare o non arrivare).

- **In progress — 1.3.x**: l'estensione del browser aggiornata insieme all'app; pacchetti (winget) e firma del codice
  tramite SignPath Foundation.
- **Fatto — 1.4.0**: riga di comando (`batonctl`), rilevamento dei duplicati, monitor degli appunti, cartelle «alla IDM».
- **Fatto — 1.4.1**: API locale, regole automatiche e registro delle attività.
- **Fatto — 1.4.2**: server MCP (`batonctl mcp`) perché gli agenti AI (Claude Code, Claude Desktop…) possano comandare Baton.
- **Planned — 1.4.3**: rifiniture dopo la revisione della 1.4.2 (galleria delle finestre più ampia, testi tagliati, controllo dei testi generati, terminologia, piccole correzioni della riga di comando, errori di rete nella lingua dell'interfaccia; inoltre C2, C3, C6, C7, B11, C8, A27, A23 (conferma in interfaccia per `open` dalla riga di comando), la rinomina delle regole per i download del browser (non vale se il browser dà già il nome, ma l'anteprima la mostra), gli script `*-trial.ps1` da aggiornare con `-ProcessId`, la colonna «Che cosa» troncata nel Registro attività; passati alla 1.5 (passo 0, fatti): la lingua di partenza fissa dei test della UI, `SHA256SUMS.txt` con fine riga LF, `.doc`, `.xls`, `.ppt` tra i tipi che «Apri al termine» rifiuta e il falso positivo del guard su `reg query` in sola lettura; resta al guard, stretto di proposito (meglio un falso positivo di un varco): una lettura con redirezione, variabile o parentesi accanto a un `New-Item`, e i percorsi del registro composti da pezzi di testo, `Invoke-Expression` o `-EncodedCommand`, che un controllo sul testo non vede). Dalla revisione finale della 1.4.2, non corretti: la finestra delle regole valida i numeri come decimali ma li legge come interi (`2,5`, `1e3`, `Infinity` passano e vengono scartati); le regole su domini con accenti non scattano mai (punycode); `ui.ps1` pilota l'unico processo Baton anche senza `-ProcessId` (può essere l'app vera); `_agentStartedQueues` non si svuota se lo scheduler avvia o ferma la coda o l'azione finale è Nessuna; una coda inesistente ricade in silenzio sulla principale (per la categoria c'è `NoCategory`); una regola importata senza la coda dell'azione resta attiva invece che spenta; `AgentText` comprime gli spazi doppi e tronca i percorsi lunghi (il percorso che riceve un agente può non esistere); la cartella di una regola prevale sulla categoria scelta da un agente; `docs/API.md` dice che `url` è completo mentre dalla 1.4.0 non ha query né utente; lo snapshot del registro (prima e dopo una prova o un'installazione) diventa uno script del repository e non della scratchpad.
- **Planned — 1.5 "Velocità e lancio"**: un banco di prova che chiunque può rifare (`tools/bench`, risultati in
  `docs/benchmarks.md`), ottimizzazioni del motore tenute solo se misurate (checkpoint, `Retry-After`, budget di connessioni per host,
  prima connessione riusata, scritture accorpate; le connessioni adattive sono state misurate e scartate, vedi Exploring), una variante leggera per chi ha già il runtime .NET 10
  Desktop (fatta: `Baton-lite-net10.exe`; restano da fare il passaggio da una variante all'altra dall'app e la leggera per il .NET successivo,
  oggi chi ha la leggera e trova una release per un altro .NET riceve solo un avviso che dice di installarlo o passare alla completa), un nuovo README e le traduzioni della comunità senza toccare il codice. Fuori da questa tappa: HLS/DASH (`MediaJob`, ha il
  suo codice di retry e checkpoint), HTTP/2 e HTTP/3, una cache DNS.
- **Planned — 1.6 "AI, opzionale e rispettosa della privacy"**: comandi in linguaggio naturale, filtri del grabber
  assistiti, nomi dei file intelligenti, spiegazione degli errori in parole semplici. Spenta all'inizio, con la tua chiave
  API; cookie e password mai inviati.
- **Exploring**: download da più mirror e Metalink, estrazione automatica degli archivi,
  statistiche, estensioni negli store dei browser, altre lingue (il meccanismo è nella 1.5; restano da tradurre `batonctl` e l'installer, che
  hanno testi propri in inglese e italiano), HTTP/2 e HTTP/3 per i download, cache DNS, HLS/DASH sul motore
  comune, connessioni adattive: da riprovare solo con prove su server reali (slow start vero); 2.x multipiattaforma (interfaccia su Avalonia, poi Linux e
  forse macOS).

È una direzione, non una promessa: idee e voti sono benvenuti nelle Discussions (link qui sotto).

---

This roadmap is a direction, not a promise. Ideas and votes are welcome in
[GitHub Discussions](https://github.com/AndreaAzzarello/baton/discussions/categories/ideas).
