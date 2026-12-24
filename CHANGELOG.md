# Changelog

Versioni di Baton (app ed estensione), che fino alla 1.1 si chiamava **DownloadManager**. Formato ispirato a
[Keep a Changelog](https://keepachangelog.com/it-IT/1.1.0/); numerazione [SemVer](https://semver.org/lang/it/). Le date sono
quelle dei commit.

## [1.5.1] — 2026-12-24

- **Corretto: due casi potevano salvare un file corrotto come «Completato»** (c'erano anche nella 1.5.0). Un file che cambiava
  sul server prima che Baton ne avesse scritto un byte veniva scaricato con la divisione in parti vecchia; un file `.part`
  cancellato o accorciato da altri programmi veniva riempito di zeri. Se un download messo in pausa,
  interrotto o fallito e poi ripreso con una versione precedente ti sembra danneggiato, riscaricalo: il file può aprirsi lo
  stesso. Se il sito pubblica un hash, confrontalo.
- Il parziale lo scartano solo **Avvia** e **Riprova** chiesti da te nell'app: non le code, i tentativi automatici, un nuovo
  indirizzo, l'API, l'MCP o `batonctl`. Il doppio clic su una riga in errore apre solo la finestra di avanzamento. Fa eccezione un server
  senza ripresa: lì una coda riparte per forza dal primo byte, mentre API, MCP e
  `batonctl` rifiutano la ripresa (`resume all` dice quanti ne ha saltati).
- Una pausa non viene più annullata da un tentativo automatico, e «Pausa tutto» ferma anche i tentativi in attesa.
- La nuova ripresa automatica non reinvia i moduli (POST); anche le attese chieste dal server contano nei 10 tentativi; una coda non
  risulta finita mentre riprende un download; senza ripresa sul server, una pagina web non sostituisce i dati già scaricati.

- **I download che si fermavano con «!» ripartono da soli.** Rete caduta, server che non risponde, errore 408, 429 o 5xx: il
  download torna in attesa e riprova dopo 30 s, 1, 2, 4, 8 minuti e poi ogni 10, fino a 10 tentativi senza nuovi dati (un
  `Retry-After` più lungo vince). Vale anche per quelli avviati a mano; l'ora del prossimo tentativo è nel tooltip. Se la coda ha
  i suoi «tentativi in caso di errore», comandano quelli.
- **Il parziale non si perde.** Se al posto del file risponde una pagina web (link scaduto) Baton si ferma e conserva i dati, e
  una coda o un tentativo automatico non ripartono mai da zero su un file cambiato (lo fa solo Avvia o Riprova). Prima la pagina poteva essere salvata come file completato.
- Una connessione rifiutata (403, 404, 410) non ferma le altre; per un link rifiutato il messaggio dice di usare **Aggiorna
  indirizzo**, e con i dati conservati il download riparte da solo.

## [1.5.0] — 2026-12-09

«Velocità e lancio» (le altre voci della 1.5 si aggiungono qui man mano che sono pronte).

- **Traduzioni della comunità senza toccare il codice.** I testi dell'app e dell'estensione stanno in `locales/app/<codice>.json` e
  `locales/extension/<codice>.json`; una lingua `complete` diventa risorsa dell'app e cartella `_locales`, una `draft` no. Una lingua
  nuova sono due file e due comandi (`tools/make_resx.py`, `tools/make_locales.py`); le chiavi che mancano si vedono in inglese, ma una
  lingua completa ne ha almeno il 95 % (l'italiano tutte), con segnaposto uguali all'inglese, senza HTML né script e con i limiti degli
  store per nome e descrizione dell'estensione. La guida è «Tradurre Baton» in CONTRIBUTING; ogni lingua pesa circa 0,8 MB in più.
  I file generati (`Strings*.resx`, `_locales`) sono identici a prima: oggi l'app è ancora in italiano e inglese.
- **Impostazioni › Lingua**: «Automatica (lingua)» in cima, indicando quale lingua darebbe, poi le lingue col loro nome, in ordine
  alfabetico. «Automatica» sceglie la lingua di Windows se Baton la ha (anche come lingua madre: pt-BR cade su pt), altrimenti
  l'inglese; i testi seguono la lingua scelta e le date il formato regionale di Windows solo se è di quella lingua.
- La lingua è salvata come codice (`auto`, `it`, `pt-BR`…) e salvare altre impostazioni non la cambia mai; una lingua salvata che
  l'app non ha mostra Automatica senza errori.
  **Nota per chi torna indietro**: una 1.4.2 rimessa dopo la 1.5 non riconosce il codice salvato e usa Automatica (con Windows in
  italiano non cambia nulla; chi aveva scelto una lingua diversa da quella di Windows la sceglie di nuovo). Il database non cambia.
- Corretti i test che restavano sull'inglese o sull'italiano scritto a mano; la galleria delle finestre controlla ogni lingua
  distribuita.
- **Variante leggera** (`Baton-<versione>-portable-lite.zip`, 17,42 MB invece dei 75,32 MB dello zip portable completo; `Baton.exe` leggero 34,57 MB invece di 165,87 MB): lo stesso
  programma senza il .NET incluso, per chi ha già il .NET 10 Desktop Runtime. Impostazioni › Aggiornamenti dice quale variante è
  installata. Gli aggiornamenti scelgono il programma per nome esatto: la completa `Baton.exe`, la leggera `Baton-lite-net10.exe`
  (sul disco resta `Baton.exe`); non si prende più «il primo `.exe`» della release, e una variante non passa mai all'altra da sola. Una
  leggera con una release che non ha la sua variante (o ha solo quella per un altro .NET) lo dice una volta per release e lascia
  com'è. L'app controlla anche il file scaricato (versione e variante) prima di sostituire quello in uso. Il manifest degli
  aggiornamenti (`latest.json`) tiene la completa al primo livello, come lo leggono le versioni precedenti, e la leggera in
  `variants.lite`; `batonctl` è lo stesso in entrambe. Per chi pubblica: una leggera non si firma mai come `Baton.exe` (gli strumenti
  lo rifiutano) e `Baton.exe` va caricato per primo (`docs/SIGNING.md`); l'API di GitHub però elenca gli asset per nome, quindi la 1.1, che sceglie il primo `.exe`, prende `Baton-lite-net10.exe` (limite noto, già `Baton-Setup-1.4.2.exe` per la 1.4.2; dalla 1.2 si sceglie per nome).
- **Corretto: un download aggiunto mentre un altro usa tutte le connessioni di un sito non restava più fermo su «Connessione…».** Con
  le impostazioni predefinite, due download dallo stesso sito occupano le 16 connessioni e un terzo restava a 0 B finché uno dei primi
  non finiva, senza dirlo e senza che nessuno cedesse una connessione. Ora il terzo (nuovo o ripreso) aspetta il suo turno nel budget
  delle connessioni: la riga dice «In attesa di una connessione libera», chi ne ha più della sua parte ne cede una al momento utile e il
  nuovo download parte. Trovato con la prova reale dell'app isolata del Passo 4.
- **Colonna Stato della lista: i testi lunghi non sono più tagliati di netto.** «In attesa di una connessione libera», «Completato · verifica…»
  e simili finiscono con i puntini di sospensione e il suggerimento (tooltip) della cella li mostra per intero, con la nota della riga se c'è;
  vale anche per chi ha già salvato la larghezza delle colonne. Larghezze predefinite ritoccate (Stato, Tempo rimasto, Dimensione, Avanzamento,
  Aggiunto) perché «Connessione…» e l'intestazione «Tempo rimasto» non siano più tagliate di 2 px alla finestra predefinita.
  Chi ha già salvato le larghezze delle colonne le mantiene: «Connessione…» può finire con i puntini e «Tempo rimasto» resta corta di 2 px
  finché non usa «Reimposta colonne» (menu dell'intestazione).

## [1.4.2] — 2026-11-17

Terza tappa di «Automation»: il server MCP.

- **Nuovo: server MCP** (`batonctl mcp`, spento di default; Impostazioni › Automazione › Agenti AI). Gli agenti AI (Claude Code,
  Claude Desktop…) elencano e comandano i download con 11 strumenti, filtrati dal livello scelto (sola lettura, lettura e aggiunta,
  controllo esteso). Solo id espliciti (mai «tutti»), al massimo 50 elementi per chiamata, 2 chiamate in volo, 120 richieste al
  minuto, indirizzi solo pubblici; nomi e testi che vengono dai siti sono ripuliti da caratteri nascosti e di controllo. Il pulsante
  «Copia la configurazione MCP» dà il testo da incollare nel client. Ogni chiamata è nel registro delle attività (origine `mcp`).
  Vedi [docs/MCP.md](docs/MCP.md).
- Protocollo con l'app 5 (retrocompatibile): `probe` (a livello «lettura e aggiunta»), `capabilities`, elenco a pagine e un codice
  d'errore stabile nelle risposte (`ChannelReply.Code`). L'API 1.4.1 e `batonctl --json` non cambiano nei campi né negli status.
- `batonctl probe <url>`; `batonctl` non reinvia più un comando se la connessione si è chiusa dopo l'invio (rischio di doppia
  aggiunta) e avvia Baton senza fargli ereditare l'output.
- **Sicurezza** (revisione indipendente): i download chiesti da agenti (MCP e API) non usano i login salvati in Baton e rifiutano
  i nomi che non si risolvono entro 5 secondi; gli agenti non rimuovono dalla lista i download non finiti (si cancellerebbe il file
  parziale); se un agente avvia una coda, l'azione di fine coda (spegni, sospendi…) non parte da sola: chiede un clic. La pipe dell'app rifiuta esplicitamente i client di rete (gruppo NETWORK) e, se Baton gira
  con diritti di amministratore, MCP e API sono spenti (un programma qualsiasi dello stesso utente non deve comandare un processo con più diritti).
  «Apri a fine download» vale per MCP e API solo se la regola
  elenca quell'origine; più tipi di file contano come eseguibili (script, pagine HTML/SVG, file RDP…).
- Controlli più stretti per gli agenti: niente cookie né moduli (POST) da MCP e API, l'origine `clipboard` non è accettata sulla pipe,
  caratteri di controllo C1 rifiutati nei testi, indirizzi IPv6 Teredo trattati come privati, il token dell'API copiato negli appunti
  resta fuori dalla cronologia degli appunti di Windows, `GET /downloads?limit=&after=` dà l'elenco a pagine (senza parametri è tutto, come prima).
- Testi puliti per gli agenti: nomi, errori, code, categorie e percorsi che l'API e `batonctl` restituiscono perdono i caratteri
  nascosti (controllo, bidirezionali, a larghezza zero, selettori di variante, tag); gli stessi caratteri non entrano più nei nomi dei
  file scaricati. Gli agenti non possono lasciare più di 1000 download in attesa. L'API ha un campo nuovo `displayUrl` (schema, host e
  nome del file, senza utente, password, query e frammento) accanto a `url`, che resta com'era: gli script esistenti non cambiano.
  Se Baton è aperto ma ha tutte le connessioni occupate, l'estensione riceve «Baton è occupato» (non lo riavvia né aspetta l'avvio).
  Le richieste senza il token non riempiono più il registro delle attività: sono contate in una riga al minuto.
- **Cambiamento visibile nei nomi dei file nuovi**: i caratteri invisibili vengono tolti, e tra questi c'è il selettore «mostra come
  emoji» (U+FE0F) che segue molte emoji. Un file chiamato «❤️.jpg» viene salvato come «❤.jpg» (stesso disegno, senza il selettore);
  nelle sequenze unite da ZWJ (U+200D), come la bandiera arcobaleno, le parti restano separate. I download già nell'elenco non cambiano
  nome. Un test fissa il comportamento.
- Riga di comando e MCP, dopo le prove reali: con Baton avviato come amministratore `batonctl` dice «Baton è avviato come amministratore: avvialo normalmente oppure usa batonctl da un terminale amministratore» (esito 3, `"code":"appElevated"` con `--json`) e MCP risponde con l'errore `appElevated`, invece di una chiave di risorsa .NET o di «An error occurred.»; gli errori che arrivano da Baton (`noDownload`, `noCategory`, `noQueue`, ogni codice) sono scritti in italiano quando Windows lo è (`--json` resta in inglese); la finestra di fine coda di una coda avviata da un agente si intitola «Coda finita» invece di «… tra poco», perché non parte da sola. Il comportamento del collegamento del browser verso un Baton avviato come amministratore non è verificato.
- Registro delle attività: l'utente e la password di un indirizzo non restavano tolti quando nel percorso c'era una «@» (per esempio `ftp://utente:segreto@host/dir/file@2x.png`); ora vengono tolti sempre (trovato dalla revisione finale).
- Revisione finale: il registro delle attività non si riempie più con un ciclo di richieste MCP (i rifiuti sono una riga al minuto per
  motivo, poi contati; le letture riuscite non sono scritte); il secondo avvio di Baton, i pulsanti delle notifiche e il collegamento del
  browser non vanno più in errore quando l'app chiude la connessione senza rispondere o è avviata come amministratore; un codice di
  rifiuto che questa versione non conosce (un Baton più nuovo con un `batonctl` più vecchio) è letto come rifiuto generico, non come
  «connessione interrotta».
- **Limite noto**: l'azione «Rinomina» di una regola non si applica ai download del browser quando il browser fornisce già il nome del
  file (l'anteprima della regola, invece, mostra il nome rinominato). Da correggere nella 1.4.3 (comportamento o anteprima).
- Righe di fine riga uniformi (LF) in tutto il repository, con controlli in `/fine-fase`.

## [1.4.1] — 2026-11-16

Seconda tappa di «Automation»: API locale, regole automatiche e registro delle attività. Il server MCP arriva con la 1.4.2.

- **Nuovo: API REST locale** (spenta di default; Impostazioni › Automazione). Ascolta solo su `127.0.0.1`, richiede un token
  (Mostra, Copia, Nuovo token) e accetta solo l'Host esatto, senza header `Origin` (nessun CORS): una pagina web non può
  usarla. Livelli: spenta, sola lettura, lettura e aggiunta, controllo esteso (pausa, ripresa, nuovo tentativo, rimozione dalla
  lista, code). Limiti: 1 MB per richiesta, 120 richieste al minuto. Indirizzi ammessi: http, https e ftp, mai quelli di questo
  computer o della rete locale (impostazione «Consenti indirizzi della rete locale», spenta); il controllo si ripete a ogni
  connessione e a ogni redirect, anche per FTP (nome risolto da Baton, connessione dati sempre allo stesso indirizzo del
  controllo). L'API non sceglie la cartella (solo la categoria) e non apre mai file. Vedi [docs/API.md](docs/API.md) e
  [docs/openapi.json](docs/openapi.json).
- **Nuovo: regole automatiche** (finestra «Regole»). Condizioni in AND: sito (con sottodomini), modello d'indirizzo o
  espressione regolare (senza backtracking), estensione, categoria, dimensione (se nota), origine. Azioni: cartella, categoria,
  coda, avvio (subito, in coda, in pausa), rinomina (`{name}{ext}{host}{date}{time}{category}{n}`; l'estensione reale resta
  sempre e non si può aggiungere un'estensione di programma), scansione, connessioni, user agent, limite di velocità,
  «aggiungi senza chiedere», «mostra nella cartella», «apri a fine download» (mai per programmi o script e solo dopo una
  scansione senza minacce). Si valutano una sola volta, all'aggiunta; vince la prima che corrisponde e ciò che scegli tu vince
  sempre. Anteprima «quale regola si applica a questo indirizzo». I flussi HLS/DASH prendono solo cartella, categoria e coda.
- **Nuovo: registro delle attività**: richieste dell'API (rifiuti e modifiche), regole applicate e duplicati saltati, per 30
  giorni o 10.000 righe, senza query string né segreti.
- Correzioni dalla revisione della 1.4.0: lo storico dei duplicati conserva le voci di un disco scollegato; un «Salta»
  ricordato non fa più sparire il download in silenzio; il controllo «stesso nome» usa il nome finale.
- **Comportamento noto dell'aggiornamento dalla 1.3.6**: il suo aggiornatore non sa estrarre un pacchetto che contiene
  `batonctl.exe`; la 1.4.x, al primo avvio, completa da sé l'installazione (estensione e `batonctl.exe`) e lo scrive nel log.
  Non serve fare nulla.
- **Regole e dialogo Aggiungi**: la coda (e la categoria o cartella) preselezionata nel dialogo non è più una scelta
  esplicita, quindi una regola «sito → coda» funziona anche dal dialogo; il dialogo mostra «Regola: nome» e la coda e la cartella
  che ne risultano, e ciò che cambi tu vale più della regola.
- **Regole e dimensione dal browser**: l'estensione invia la dimensione quando il browser la conosce (campo opzionale `size`,
  retrocompatibile: le estensioni e le app precedenti lo ignorano), così le condizioni sulla dimensione valgono anche per i
  download intercettati.
- **Regole in esportazione e importazione**: «Esporta impostazioni…» include le regole (categorie e code per nome, senza id né
  segreti); all'importazione hanno anteprima e gestione dei duplicati come il resto, non sono preselezionate, e quelle che
  aprono file o saltano la conferma, o che nominano una categoria o coda inesistente, entrano disattivate.
- **Registro delle attività nella lingua dell'interfaccia**: azioni, esiti e motivi dei rifiuti sono tradotti (italiano e
  inglese) al momento della visualizzazione; nel database restano codici stabili.
- **Regole che questa versione non sa leggere** (per esempio dopo un ritorno a una versione precedente) non vengono più perse:
  restano nel database com'erano, compaiono disattivate come «Regola non leggibile da questa versione», non si modificano e si
  eliminano solo con conferma. Le espressioni regolari delle regole sono compilate una sola volta.
- **Firma**: le release non hanno la firma Authenticode, perché SignPath Foundation ha rifiutato la domanda (non è «in
  arrivo»). Restano la firma ECDSA della release e lo SHA-256; Windows SmartScreen può avvisare al primo avvio.
- «Programmazione» in una regola equivale a scegliere una **coda pianificata**: non c'è un orario per singola regola.

## [1.4.0] — 2026-11-04

Prima tappa di «Automation»: cartelle come in IDM, duplicati, appunti e riga di comando. L'API locale e le regole arrivano
con la 1.4.1, il server MCP con la 1.4.2.

- **Nuovo: `batonctl`, la riga di comando** (`batonctl add | list | status | pause | resume | retry | queues | open | remove |
  version`, `--json`, codici di uscita 0-4). Se Baton è chiuso lo avvia nell'area di notifica. Distribuita con Baton:
  l'installer propone di aggiungerla al `PATH` (e la toglie alla disinstallazione), è nello zip portable e in Scoop, e gli
  aggiornamenti dell'app la portano con sé. Dettagli in [docs/CLI.md](docs/CLI.md). Dietro ci sono il protocollo 4
  (origine dei messaggi e permessi per origine; l'estensione del browser non può usare i nuovi comandi) e il nuovo progetto
  `Baton.Protocol`, condiviso da app e CLI. La CLI è pubblicata self-contained, single-file e con trimming (circa 14 MB);
  Native AOT non è possibile senza il linker MSVC.
- **Nuovo: rilevamento dei duplicati.** Stesso indirizzo già in elenco, stesso nome nella cartella di destinazione, oppure
  (dopo la risposta del server) stessa dimensione ed ETag di un file già scaricato. Scelte: Aggiungi comunque (nome
  numerato), Sovrascrivi (il vecchio file va nel Cestino, con conferma), Apri il file esistente, Salta; con «ricorda la
  scelta». Lo storico dei download rimossi conserva l'indirizzo solo come HMAC con una chiave per installazione, cifrata da
  Windows: nessun indirizzo in chiaro. Gli ingressi automatici (riga di comando) non chiedono: saltano il duplicato e lo
  segnalano (a terminale con il motivo, in italiano o in inglese secondo la lingua di Windows; con `--json` un codice
  stabile: `sameUrl`, `sameName`, `sameFile`), e non sovrascrivono mai.
- **Nuovo: pulsanti nelle notifiche dei duplicati** («Scarica comunque», «Apri il file esistente», «Rimuovi»): funzionano
  anche con Baton chiuso, lo avviano nell'area di notifica e poi agiscono, se il link (firmato, valido 7 giorni) è valido e
  il download è ancora in elenco.
- **Nuovo: monitor degli appunti** (spento di default, Impostazioni › Generale › Integrazione). Un link singolo a un tipo di
  file noto, copiato altrove, fa comparire una notifica con «Scarica» (apre il dialogo di aggiunta già compilato),
  «Ignora» e «Non per questo sito». Ignora le copie di Baton e i contenuti riservati; il testo degli appunti non viene mai
  salvato né registrato.
- **Corretto: i download finivano in `Desktop\Video`.** Le categorie avevano una cartella relativa «Video» e la modalità
  «sottocartella per tipo» era attiva senza che l'utente l'avesse mai scelta. Ora la scelta è nel wizard (predefinito:
  tutto in una cartella) e, per chi aggiorna, in un avviso una tantum; Impostazioni › «Salva in» mostra l'anteprima del
  percorso, permette di riportare tutto alla cartella principale e di ricordare l'ultima cartella per tipo; il dialogo di
  aggiunta sceglie «cartella principale / sottocartella del tipo» per quel download; «Cambia categoria» e «Proprietà» spostano
  il file (con conferma, mai sovrascrivendo).
- Schema del database 9 (migrazione in un'unica transazione, dopo un backup del database; i download esistenti restano).
- Test: 675 nel Core, 55 sull'interfaccia.

## [1.3.6] — 2026-10-26

- **Corretto: le notifiche dei download tolti con «Rimuovi tutti i completati» restavano nel Centro notifiche.** Windows
  non permette a un'app non pacchettizzata di togliere una per una le notifiche senza gruppo (`History.Remove` rifiuta il
  gruppo vuoto, e l'errore veniva ignorato). Ora le notifiche di download completato hanno il gruppo `downloads` e
  vengono tolte davvero (verificato con l'identità registrata di Baton). Quelle già mostrate dalle versioni precedenti
  non hanno gruppo: restano finché non le chiudi tu.
- Test: `PackagesTests` usa il `Baton.exe` della versione del progetto, non una build Release più vecchia rimasta in `bin`.

## [1.3.5] — 2026-10-26

Le novità della 1.3.4, che non ha una release: il tag `v1.3.4` è pubblico ma la sua build in CI si è fermata su un test
nuovo che dava per scontato il repository dentro un "Desktop" (sul runner è `D:\a\...`). I tag pubblicati non si
spostano, quindi la stessa versione esce come 1.3.5, con il test corretto (esegue una copia del guard da un progetto
di prova su un Desktop) e `finish.ps1` che toglie anche l'icona della tray di `publish\Baton.exe` lasciata dalle prove.

## [1.3.4] — 2026-10-26 (tag senza release)

La cartella predefinita scelta dall'utente vale sempre; nuova pulizia della cronologia.

- **Corretto: cartella predefinita ignorata dai download dell'estensione.** Causa: la proposta della Fase 6 di spostare le
  cartelle fuori dal Desktop, se accettata, aveva scritto nelle categorie predefinite una cartella **assoluta**
  (`Download\DownloadManager`); una cartella assoluta di categoria vince sulla predefinita, e il dialogo di conferma non lo
  diceva. Tornando a scegliere il Desktop come cartella predefinita, zip, pdf, video ecc. andavano ancora lì; solo i file
  senza categoria rispettavano la scelta. Il Desktop non viene mai sostituito in silenzio: la proposta resta una tantum.
- **Una sola regola** (`Category.ResolveFolder`) per aggiunta manuale, estensione, "Scarica tutto", video, grabber e
  import, con le impostazioni correnti (le modifiche valgono subito).
- **Usa sottocartelle per categoria** (Impostazioni › Generale, attiva): disattivata, i file vanno direttamente nella
  cartella predefinita, tranne le categorie con una cartella assoluta.
- Il dialogo di aggiunta/conferma mostra «Cartella della categoria X, al posto della cartella predefinita» con il link
  **Cambiala** (editor delle categorie su quella categoria). In Impostazioni, sotto la cartella predefinita, l'elenco delle
  categorie che la scavalcano e **Riporta tutte alla cartella predefinita**.
- **Rimuovi tutti i completati** (Ctrl+Maiusc+Canc, menu Altro, pulsante della barra, menu del nodo Completati): solo i
  completati senza controlli in corso; file intatti o, a scelta, nel Cestino (con numero e dimensione nella conferma);
  "solo in questa categoria/coda" o "tutti". Pulizia automatica facoltativa dopo 1–365 giorni (orologio iniettabile nei
  test). Le notifiche dei download rimossi spariscono dal Centro notifiche; il grabber non ripropone i file rimossi.
- Sviluppo: il guard degli hook riconosce la cartella del progetto dove si trova (spostata in `Desktop\App\Baton`);
  nuove prove reali `folder-trial.mjs` (Edge) e `clear-trial.ps1`.

## [1.3.3] — 2026-10-22

L'estensione si aggiorna insieme all'app; manifest winget allo schema 1.12, privacy e roadmap pubbliche.

- **Pacchetto dell'estensione firmato** in ogni release: `baton-extension-<versione>.zip` (la cartella `extension` per
  Chromium e `baton-firefox.xpi`) con `.sha256` e `.sig`, lo stesso schema di firma di `Baton.exe` («versione + nome del
  file + SHA-256»). `sign-release.ps1` e `verify-release.ps1` lo gestiscono (versione letta dal nome, niente Authenticode
  per uno zip); `build-packages.ps1` lo crea con gli stessi file dello zip portable.
- **Aggiornamento dall'app**: prima dello scambio scarica il pacchetto, ne verifica hash e firma, lo estrae in
  `extension.new` accanto al programma (solo `extension/…` e l'xpi; rifiutati percorsi fuori dalla cartella, nomi
  assoluti o con `..`, collegamenti simbolici, file doppi, più di 2000 voci o più di 128 MB estratti, contati durante la
  scrittura) e controlla che `manifest.json` abbia la versione della nuova app. Poi cartella e xpi in uso diventano
  `extension.old` e `baton-firefox.xpi.old`; uno scambio interrotto rimette i precedenti. Se il pacchetto manca, la firma
  non è valida o la cartella non si può scrivere, il programma si aggiorna e l'estensione no, con un avviso che spiega
  perché e come aggiornarla. Vale per la copia installata e per la portable.
- **Ripristina la versione precedente** (e il guardiano, se la nuova versione non parte) rimette anche `extension.old`,
  solo se è della versione ripristinata.
- **Dalla 1.3.2**: quella versione aggiorna solo `Baton.exe`; al primo avvio la 1.3.3 trova la cartella `extension` più
  vecchia e installa da sé il pacchetto firmato della propria versione (release `v1.3.3`). L'app contatta le release solo
  dopo un aggiornamento e con il controllo degli aggiornamenti.
- **Ricaricamento nei browser Chromium**: la risposta a `hello` contiene la versione della cartella su disco
  (`extensionVersion`); se l'app è più recente e la cartella è già aggiornata, l'estensione chiama
  `chrome.runtime.reload()` una volta per versione (al risveglio, al massimo ogni 15 minuti, o aprendo popup e verifica
  della connessione). Se dopo il ricaricamento la versione non cambia non riprova, e il popup dice di ricaricarla da
  `chrome://extensions`. In Firefox il popup spiega come caricare il nuovo `baton-firefox.xpi`.
- L'installer toglie anche `extension.old`, `extension.new` e `baton-firefox.xpi.old` alla disinstallazione.
- Il messaggio dell'host nativo «Baton non ha risposto in tempo» (e «Impossibile avviare Baton», prima scritto in
  italiano nel codice) usa la lingua scelta nell'app, letta solo quando serve un testo d'errore.
- Il testo sul pacchetto per Firefox e l'avviso di «Avvia con Windows» nella portable seguono il cambio di lingua a
  finestra aperta. «Avvia con Windows» della procedura guidata e delle impostazioni è un solo modello condiviso, e la
  finestra di permesso del registro della portable è un unico blocco `using` (prima due copie della stessa logica).
- Finestre di avanzamento, proprietà e certificato: un valore su due righe non sposta più il valore accanto rispetto
  alla sua etichetta.
- Manifest winget allo schema 1.12.0 (verificati con `winget validate`); un test controlla schema, hash e testo italiano.
- `PRIVACY.md` (nessuna telemetria, con chi parla l'app, dati solo in locale, segreti con DPAPI, nulla a terzi) e
  `ROADMAP.md`; GitHub Discussions attive. GIF del README in inglese, quella italiana in `README.it.md`.

## [1.3.2] — 2026-10-22

Versione di correzione, emersa provando la portable su un altro PC: l'estensione è inclusa, nessun download separato.

- L'installer (`{app}\extension`), lo zip portable e Scoop contengono l'estensione della stessa versione accanto a
  `Baton.exe`: la cartella `extension` (build Chromium non pacchettizzata, «Carica estensione non pacchettizzata») e
  `baton-firefox.xpi` (non firmato da Mozilla: in Firefox normale si carica come componente temporaneo).
- Procedura guidata e Impostazioni › Generale mostrano il percorso completo della cartella accanto a `Baton.exe`, con
  **Apri la cartella dell'estensione** (ora attivo) e **Copia il percorso**; indicano il pacchetto per Firefox e, in una
  build di sviluppo senza quei file, rimandano alla pagina della release. Prima i testi parlavano della «cartella
  extension del progetto» e il pulsante restava spento.
- **Avvia Baton con Windows** non è preselezionato in nessuna modalità. La portable ora può attivarlo, con una voce
  propria («Baton portable») che non prende il posto di quella della copia installata: un avviso spiega che punta a quella
  cartella e smette di funzionare se la sposti. Nella portable il registro accetta solo quella voce, solo durante la scelta.
- Limite noto: l'aggiornamento dall'app sostituisce solo `Baton.exe`, l'estensione accanto resta alla versione precedente
  finché non si esegue il nuovo setup o si estrae il nuovo zip.
- Il workflow di rilascio compila l'estensione prima dei pacchetti; `tools\build-packages.ps1` controlla che lo zip la
  contenga.
- Manifest winget: la descrizione italiana della 1.3.1 aveva le lettere accentate rovinate («piÃ¹»), perché
  `tools\make-manifests.ps1` aveva perso il BOM e Windows PowerShell lo leggeva come ANSI. Un test controlla ora il BOM
  di ogni script con testo accentato.

## [1.3.1] — 2026-10-22

Versione di correzione: verdetto dei controlli dopo il download sempre presente, rilascio riproducibile.

- Verifica dell'hash (a fine download e con «Copia hash»): un file appena scritto e tenuto aperto per un attimo da un
  altro programma (per esempio l'antivirus) non lascia più il controllo senza esito: si legge insieme agli altri lettori e,
  se un programma lo sta scrivendo, si riprova fino a 5 volte (mai durante una scrittura); un file sparito fallisce subito.
- Un download con controlli (hash o antivirus) non viene più mostrato per un istante come «Completato» prima di
  «Completato · verifica…»: chi lo leggeva in quel momento lo trovava senza verdetto.
- `tools\build-packages.ps1` accetta cartelle relative (il workflow di rilascio si fermava).
- Build riproducibile anche tra PC e GitHub Actions: `.gitattributes` fissa il fine riga (LF), i generatori dei testi
  scrivono LF e il workflow non esporta più `VERSION`, che MSBuild applicava come versione a tutti i progetti. Lo stesso
  commit dà lo stesso `Baton.exe` byte per byte (verificato); installer e zip restano diversi tra macchine.
- Test indipendenti dalla lingua di Windows (la CI gira in inglese) e da PowerShell 7 come processo padre.

## [1.3.0] — 2026-10-21

**Ready for everyone**: Baton in inglese, con installer, winget, Scoop e versione portable.

**Interfaccia in inglese e italiano**
- Tutta l'app è tradotta: finestre, menu, barra degli strumenti, area di notifica, notifiche, dialoghi, procedura guidata,
  grabber, conto alla rovescia, testi per lo screen reader e i messaggi di errore del motore (29 che erano scritti in inglese
  nel codice). `Strings.resx` è ora in inglese (lingua neutra) e `Strings.it.resx` in italiano, generati da un'unica tabella
  di coppie (`tools/make_resx.py`), che si ferma se i segnaposto delle due lingue differiscono.
- Lingua automatica dalla lingua di Windows (italiano → italiano, qualsiasi altra → inglese) o scelta in **Impostazioni ›
  Generale › Lingua**; il cambio vale subito, senza riavvio (anche menu costruiti nel codice e pannello laterale).
- Date, ore, numeri e dimensioni seguono la lingua scelta (formato regionale di Windows se della stessa lingua).
- Categorie predefinite e Coda principale seguono la lingua finché non vengono rinominate.
- Pseudo-localizzazione (`--pseudo`, `BATON_PSEUDO=1`) e test che apre ogni finestra in entrambe le lingue cercando testi
  tagliati: corretti la conferma della password in chiaro (usciva dalla finestra) e il segnaposto della ricerca.

**Barra di stato**
- La selezione mostra il già scaricato e la dimensione totale: «3 selezionati · 1,2 GB di 4,8 GB»; con una dimensione
  ignota il totale è «?», con il suggerimento «Dimensione totale sconosciuta». Si aggiorna mentre scarica.

**Installer, pacchetti e versione portable**
- Installer per singolo utente (Inno Setup 6, nessun diritto di amministratore) in `%LOCALAPPDATA%\Programs\Baton`, menu
  Start e Desktop facoltativo, voce in App installate, italiano e inglese, tema chiaro o scuro come Windows.
  Disinstallazione completa (host nativo, link `baton:`, notifiche, avvio con Windows solo se puntano a quella copia) con la
  domanda se tenere i dati, «tieni» come scelta predefinita.
- L'installer trova copie precedenti: importa i dati di una copia portable (con la copia sicura già usata per DownloadManager),
  ripunta le registrazioni di altre copie, lascia la migrazione da DownloadManager al primo avvio.
- **Versione portable** (`Baton-<versione>-portable.zip`): dati nella cartella `Data` accanto all'exe, nessuna scrittura
  nel registro tranne l'host nativo dopo conferma; notifiche dall'icona dell'area di notifica.
- Manifest per **winget** (`AndreaAzzarello.Baton`) e **Scoop** (`baton.json` con `checkver` e `autoupdate`), generati dai
  file della release (`tools/make-manifests.ps1`).
- Gli aggiornamenti dall'app funzionano per la copia installata (aggiornando anche la versione in App installate) e per
  quella portable; restano firma, ritorno automatico e `Baton.exe.old`.

**Rilascio e firma**
- Workflow di rilascio (`release.yml`, da tag `v*`): build riproducibile (SDK fissato in `global.json`), installer, zip,
  pacchetti dell'estensione, `SHA256SUMS.txt`; firma Authenticode con **SignPath Foundation** quando il progetto sarà
  approvato, altrimenti gli stessi file senza. La chiave della release (ECDSA) resta sul PC dell'autore e firma i file già
  firmati da SignPath. Policy di firma in `docs/SIGNING.md`.
- `tools/verify-release.ps1` controlla anche la firma Authenticode, quando c'è, e verifica l'installer come `Baton.exe`.

**Altro**
- `SatelliteResourceLanguages`: solo le risorse inglesi e italiane di .NET nell'exe (da 173 a 165 MB).
- User agent predefinito `Baton/1.3`.
- Colonne «Aggiunto» e «Completato» più larghe (minimo 150 px anche con un layout salvato): l'orario inglese con AM/PM veniva tagliato.

## [1.2.0] — 2026-10-21

Prima versione pubblica, con il nuovo nome **Baton**: il testimone della staffetta, come le connessioni che si passano i
pezzi del file nella segmentazione dinamica. Comprende la 1.1.1, mai pubblicata.

**Mouse e selezione multipla**
- Le righe selezionate non si vedevano: il template delle celle toglieva l'evidenziazione e il tema Fluent ignora lo sfondo
  della riga. Ora le celle disegnano selezione (sfondo pieno, testo ≥ 4,5:1), passaggio del mouse e focus da tastiera,
  nell'elenco principale, in "Scarica tutto" e nell'anteprima del grabber.
- Mouse come in Esplora file: clic sul vuoto deseleziona; clic su una riga di una selezione multipla la riduce solo al rilascio
  (si trascinano più file); trascinamento oltre la distanza di sistema; tasto destro che seleziona solo se la riga non lo era;
  menu anche con il tasto Menu e Maiusc+F10.
- Menu contestuale sull'intera selezione con Riprova, Cambia categoria e le voci "Rimuovi N download" / "Elimina N download
  dalla lista e dal disco"; Canc rimuove dalla lista (conferma se più di uno o se un download non è finito), **Maiusc+Canc** sposta i file nel Cestino dopo
  una conferma con numero e dimensione: prima "elimina i file" li cancellava definitivamente. Pulsante facoltativo *Elimina dal
  disco* nella barra. Barra di stato con "N selezionati · dimensione".

**Riquadro dei video**
- Si chiude (× o Esc) per la scheda, ricompare con un video diverso o ricaricando la pagina; menu ⋯ con *Nascondi su questa
  pagina*, *Non mostrare mai su questo sito*, *Riduci a icona* (linguetta con il logo).
- Comparsa a scelta nel popup: sempre visibile, ridotto a icona (predefinita), solo dal menu dell'estensione (badge con il
  numero di video e download dal popup).
- Mai sopra i controlli del player, posizione ricordata per sito, nascosto a schermo intero; colori del brand kit.
- Corretto: dopo un ricaricamento il badge restava vuoto e i video della pagina non venivano ricontati.

**Nuovo nome e identità**
- App `Baton.exe`, progetti `Baton.*`, estensione «Baton» con le voci «Scarica con Baton», «Scarica tutto con Baton…» e
  «Cattura questo sito con Baton…»; user agent `Baton/1.2`.
- Logo e icone dal **brand kit ufficiale** (una "B" con la freccia di download): app, finestre, area di notifica, notifiche,
  estensione (anche grigia per «solo menu»), logo del README per tema chiaro e scuro, immagine per GitHub. Generati solo i
  formati mancanti (20 e 40 px dagli SVG del kit, le grigie desaturando i PNG del kit). Il marchio non rientra nella licenza MIT.
- Accento del tema dai colori del kit (#0449EF chiaro, #049AFF scuro) con contrasto ≥ 4,5:1.

**Passaggio da DownloadManager (automatico)**
- Al primo avvio i dati di `%LOCALAPPDATA%\DownloadManager` (download, impostazioni, credenziali e certificati, progetti
  del grabber, log, controlli in sospeso) vengono **copiati** in `%LOCALAPPDATA%\Baton`: database tramite il backup di
  SQLite e verificato prima dell'uso, poi messo al suo posto per ultimo. La cartella vecchia non viene toccata; se la copia
  non riesce, Baton usa la cartella vecchia, lo segnala e riprova al prossimo avvio.
  Se DownloadManager è ancora aperto, Baton chiede di chiuderlo prima di copiare (le due app non lavorano mai insieme
  sugli stessi download).
- Registrazioni rinominate: host nativo `com.andreaazzarello.baton` (Chrome, Edge, Chromium, Brave, Opera, Firefox), link
  delle notifiche `baton:` firmati, identità delle notifiche `Baton.App`. Quelle di DownloadManager vengono rimosse; la
  voce di avvio con Windows passa a Baton solo se c'era.
- Aggiornamento dalla 1.1: la 1.1 installa `Baton.exe` al posto di `DownloadManager.exe`; al primo avvio Baton prende il
  suo nome, sposta la versione precedente in `Baton.exe.old` (per «Ripristina la versione precedente», che rimette la 1.1
  come `DownloadManager.exe` con i suoi dati) e aggiorna i collegamenti su Desktop, menu Start e barra delle applicazioni.
  Il ripristino automatico della 1.1 resta valido finché Baton non segnala di essere partito.
- Estensione: nuovo ID per Firefox (`baton@andreaazzarello`, va reinstallata); in Chromium l'ID resta lo stesso (chiave
  pubblica nel manifest). Esportazioni con formato `Baton`; quelle di DownloadManager si importano ancora.

**Dalla 1.1.1 (mai pubblicata)**
- **Aggiornamenti**: indirizzo predefinito le release di questo repository
  (`https://api.github.com/repos/AndreaAzzarello/baton/releases/latest`); il controllo automatico resta disattivato
  finché non lo attivi. Un indirizzo vuoto (o quello provvisorio della 1.1.1) diventa quello predefinito.
- **Firma**: aggiunta la chiave pubblica di riserva `cc691630b30bf7f1` (protetta da password, conservata fuori dal PC)
  accanto alla principale `b80f666050fcbc7d`. `tools/verify-release.ps1` verifica SHA-256 e firma di una release.
  `tools/sign-release.ps1` legge le chiavi da `%LOCALAPPDATA%\Baton-signing` e da quella di prima della rinomina.
- Repository: licenza MIT, `THIRD-PARTY-NOTICES.md` con i testi completi in `THIRD-PARTY-LICENSES.txt` (allegato anche
  alla release), `SECURITY.md`, questo changelog, CI su GitHub Actions (build e test,
  nessuna firma), README per GitHub con screenshot.

**Test**
- Nuovi test: migrazione dei dati (anche interrotta a metà e con database danneggiato), rimozione delle vecchie
  registrazioni (registro in memoria), schema `baton:`, aggiornamento da `DownloadManager.exe` a `Baton.exe` con
  ripristino, collegamenti, nessun testo visibile con il vecchio nome.
- Nuovo progetto `tests/Baton.UiTests` (WPF su thread STA, finestra fuori schermo, Ctrl e Maiusc impostati solo sul
  thread del test): selezione con mouse e tastiera, menu da tastiera, comandi sulla selezione, Cestino con conferma.
- Corretti tre test instabili: timer lunghi che tenevano vivo Node (da 15 s a meno di 1 s), lettura del log mentre altri
  test scrivono, contesto di un modulo letto un istante prima del salvataggio.

## [1.1.0] — 2026-10-19

Rafforzamento della sicurezza.

- **Aggiornamenti firmati**: ECDSA P-256 su "versione + nome del file + SHA-256" nell'allegato `.sig`; chiavi pubbliche
  incorporate con rotazione; firme assenti, errate, di chiavi sconosciute o ripresentate vengono rifiutate.
  `tools/sign-release.ps1` crea la chiave fuori dal repository (DPAPI o password) e firma.
- **Credenziali** legate a schema + host + porta; conferma esplicita per password in chiaro (Basic su http, FTP). DB v8.
- **Proxy**: password solo ai proxy scelti; PAC solo https o file locale, mai da cartelle di rete.
- **Video**: solo http/https, mai indirizzi locali o privati da pagine pubbliche (controllo dopo il DNS, alla connessione
  e a ogni redirect).
- **Pipe** con connessioni limitate e timeout; **link delle notifiche** legati al download e con scadenza.
- **Import** sicuro (cartelle solo locali e non di sistema, nulla preselezionato, rete a parte con avviso).
- **Nomi dei file** senza caratteri bidi/invisibili né nomi di dispositivo; **ffmpeg** con formato esplicito e solo
  protocollo `file`; **copia offline** senza script per impostazione.
- Estensione 1.1.0: cookie secondo SameSite, moduli tenuti al massimo 15 s, conferma per i POST di un altro sito,
  permesso `alarms`.

## [1.0.1] — 2026-10-18

- L'hash di un aggiornamento da GitHub si legge solo dall'allegato `DownloadManager.exe.sha256` (più formati); una release
  senza allegato valido non viene installata e l'app spiega il motivo.
- Testo unico per l'esito dell'antivirus.

## [1.0.0] — 2026-10-18

- Verifica dell'hash (MD5/SHA-1/SHA-256) e scansione antivirus facoltativa a fine download.
- Esportazione e importazione di elenco e impostazioni (senza segreti).
- Controllo degli aggiornamenti (disattivato per impostazione) con installazione, guardiano e ritorno automatico alla
  versione precedente.
- Prima configurazione guidata; proposta di spostare le cartelle dal Desktop.
- Barra degli strumenti personalizzabile, log ruotati e senza dati riservati, finestra d'errore con "Copia dettagli",
  virtualizzazione delle righe e memoria restituita nella tray. DB v7.

## [0.7.0] — 2026-10-15

- **Grabber**: procedura in cinque passi, modalità File e Copia offline (solo HTML/CSS statici), robots.txt, limiti e
  protezione dalle trappole, progetti salvati, sincronizzazione e pianificazione.
- **Video**: scelta della lingua audio, sottotitoli WebVTT (file accanto o incorporati con ffmpeg), DASH multi-periodo.
- Estensione: "Cattura questo sito"; protocollo 3. Firma "non elencata" per Firefox (`tools/sign-firefox.ps1`). DB v6.

## [0.6.0] — 2026-10-15

- **Video** HLS e DASH con qualità e dimensioni stimate; unione con ffmpeg se presente (mai incluso); DRM, dirette e siti
  che lo vietano esclusi.
- **Moduli** (POST) ripetuti dall'app; "Scarica tutto"; protocollo 2 con `MessageValidator` nell'host e nella pipe.
- Estensione 0.6.0 con un solo sorgente per Chromium e Firefox, modalità automatica o solo menu, regole, pulsante video.
- Correzione successiva per Firefox: attesa breve dell'evento del modulo arrivato dopo il download. DB v5.

## [0.5.0] — 2026-10-14

- FTP/FTPS (esplicito e implicito) con ripresa e segmenti; certificati mai accettati in silenzio.
- Proxy (sistema, HTTP/HTTPS/SOCKS5, PAC in sandbox) e autenticazione HTTP (Basic, Digest, NTLM, Negotiate) con
  credenziali cifrate con DPAPI.
- Registro dietro `IUserRegistry`, esecuzione isolata con `DOWNLOADMANAGER_DATA`; icona della tray senza Windows Forms. DB v4.

## [0.4.0] — 2026-10-14

- Code con nome, limiti, tentativi, quota oraria e pianificazione (anche con timer di riattivazione).
- Azioni di fine coda con conto alla rovescia accessibile; icona nella tray con limite di velocità; avvio con Windows. DB v3.

## [0.3.0] — 2026-10-14

- Categorie predefinite e personali; interfaccia MVVM con albero laterale, colonne configurabili, ricerca.
- Temi chiaro, scuro e di sistema (Fluent); finestra di avanzamento con mappa dei segmenti; notifiche di Windows.
- "Aggiorna indirizzo" che conserva i dati scaricati; schema versionato con migrazione e backup. DB v2.

## [0.2.0] — 2026-10-14

- Prima versione: download segmentato con pausa e ripresa persistenti, coda, integrazione con il browser tramite native
  messaging.

[1.2.0]: https://github.com/AndreaAzzarello/baton/releases/tag/v1.2.0
[1.1.0]: https://github.com/AndreaAzzarello/baton/releases/tag/v1.1.0
[1.0.1]: https://github.com/AndreaAzzarello/baton/releases/tag/v1.0.1
[1.0.0]: https://github.com/AndreaAzzarello/baton/releases/tag/v1.0.0
