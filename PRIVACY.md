# Privacy

**English** · [Italiano](#italiano)

This policy applies to Baton 1.5.0 and later. Baton is a download manager that runs on your computer. It has no account,
no server of its own and no advertising.

## No telemetry

Baton collects nothing about you or how you use it: no usage statistics, no crash reports, no identifiers, no "phone
home". The browser extension does not either.

## Who Baton talks to

Only these, and only for what you ask:

- **The servers you download from**: the addresses you add, those the browser extension hands over, the pages and files
  the grabber visits on the sites you choose (including their `robots.txt`), FTP/FTPS servers, and the proxy or PAC
  address you configure. With each request Baton sends what that download needs: its address, the referrer, and the
  cookies, user name or password that belong to it.
- **This repository's releases on GitHub** (`api.github.com` and `github.com`, or the update address you set instead),
  for updates: only when you turn on *Check for updates at startup* (off by default) or press *Check now*. After an
  update, or when a check finds the browser extension next to the app out of date, Baton also fetches the signed
  extension of its own version. The server sees what it sees from any visitor: your IP address and the User-Agent
  (`Baton/<version>` by default); nothing else about you is sent.

The browser extension talks only to the Baton app on the same computer (through the browser's native messaging), never
to a server. It watches the browser's downloads and the video streams of the open tabs, and briefly keeps the data of
a form you submit, so that it can pass them to the app when a download goes to Baton; it keeps them in the browser's
session memory, and never for private windows. It reads the cookies of a download's site only to hand them to the app
with that download, and never from private windows.

## Your data stays on your computer

- In `%LOCALAPPDATA%\Baton` (portable version: the `Data` folder next to `Baton.exe`): the download list with each
  download's address, queues, categories, settings, rules and the log of the rules applied, grabber projects, saved
  logins, trusted certificates, and the logs. The database keeps addresses as given, including any token inside them;
  the logs mask the query string and values that look like passwords, tokens or cookies. Of removed downloads Baton
  keeps a keyed hash of the address, the file name and path, the size, the ETag or Last-Modified and the date, to
  recognize duplicates. The extension keeps its settings in the browser's own storage.
- **Passwords, cookies and form data** are encrypted with Windows DPAPI, tied to your Windows account: they are never
  written in clear in the database, in the logs or on screen.
- Each downloaded file gets the usual Windows "downloaded from the internet" mark, which records its address and
  referrer.
- Uninstalling from the window asks whether to keep this data; a silent uninstall (for example with winget) keeps it.
  Delete the folder above to remove it. Downloaded files are never deleted.

## Off unless you turn them on

Clipboard monitoring (a copied link is judged and forgotten, never stored), the local API (on this computer only,
`127.0.0.1` or `localhost`, with a token), automation through MCP, and the antivirus scan of finished downloads (Windows
Defender unless you choose another program).

## Nothing goes to third parties

Baton does not sell, share or send your data to anyone. The only other programs involved are those you choose, run on
your computer: the antivirus and ffmpeg for videos.

Questions: open an issue, or for anything sensitive use the private channel in [SECURITY.md](SECURITY.md).

---

## Italiano

Vale per Baton 1.5.0 e successive. Baton è un download manager che funziona sul tuo computer: nessun account, nessun
server suo, nessuna pubblicità.

**Nessuna telemetria.** Baton non raccoglie nulla su di te o su come lo usi: niente statistiche d'uso, segnalazioni di
crash, identificativi o contatti nascosti. Neanche l'estensione del browser.

**Con chi parla Baton**, solo per quello che chiedi:
- **i server da cui scarichi**: gli indirizzi che aggiungi, quelli che passa l'estensione, le pagine e i file che il
  grabber visita sui siti scelti da te (compreso il loro `robots.txt`), i server FTP/FTPS e il proxy o il file PAC che
  imposti. A ogni richiesta invia ciò che serve a quel download: indirizzo, referrer e cookie, utente o password che gli
  appartengono;
- **le release di questo repository su GitHub** (`api.github.com` e `github.com`, o l'indirizzo di aggiornamento che
  imposti al loro posto), per gli aggiornamenti: solo se attivi *Controlla gli aggiornamenti all'avvio* (spento
  all'inizio) o premi *Controlla ora*. Dopo un aggiornamento, o se un controllo trova vecchia l'estensione accanto
  all'app, scarica anche l'estensione firmata della sua versione. Il server vede ciò che vede di ogni visitatore:
  indirizzo IP e User-Agent (`Baton/<versione>` per impostazione); nient'altro su di te.

L'estensione parla solo con l'app Baton sullo stesso computer (native messaging del browser), mai con un server. Osserva
i download del browser e i flussi video delle schede aperte, e tiene per poco i dati di un modulo che invii, per
passarli all'app quando un download va a Baton; li tiene nella memoria di sessione del browser, e mai per le finestre
private. Legge i cookie del sito di un download solo per passarli all'app con quel download, e mai dalle finestre
private.

**I tuoi dati restano sul tuo computer**, in `%LOCALAPPDATA%\Baton` (portable: cartella `Data` accanto a `Baton.exe`):
elenco dei download con il loro indirizzo, code, categorie, impostazioni, regole e registro delle regole applicate,
progetti del grabber, accessi salvati, certificati considerati affidabili e registri. Il database tiene gli indirizzi
come sono, compresi eventuali token; i registri nascondono la parte dopo il `?` e i valori che sembrano password, token o
cookie. Dei download rimossi resta un hash con chiave dell'indirizzo, il nome e il percorso del file, la dimensione,
l'ETag o la data di modifica e la data, per riconoscere i doppioni. L'estensione tiene le sue impostazioni nella memoria
del browser. **Password, cookie e campi dei moduli** sono cifrati con DPAPI di Windows, legati al tuo account: mai in
chiaro nel database, nei registri o sullo schermo. Ogni file scaricato riceve il normale contrassegno di Windows
«scaricato da Internet», che ne riporta indirizzo e referrer. La disinstallazione dalla finestra chiede se tenere i dati;
quella silenziosa (per esempio con winget) li tiene: per toglierli cancella la cartella. I file scaricati non vengono
mai cancellati.

**Spenti finché non li attivi**: controllo degli appunti (un link copiato viene valutato e dimenticato, mai salvato), API
locale (solo su questo computer, `127.0.0.1` o `localhost`, con token), automazione via MCP e controllo antivirus dei
download finiti (Windows Defender, se non scegli un altro programma).

**Nessun dato a terzi**: Baton non vende, non condivide e non invia i tuoi dati a nessuno. Gli unici altri programmi
coinvolti sono quelli che scegli tu, eseguiti sul tuo computer: l'antivirus e ffmpeg per i video.
