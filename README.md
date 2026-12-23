<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/brand/kit/01_Logo_SVG/BATON_logo_orizzontale_bianco.svg">
    <img src="docs/brand/kit/01_Logo_SVG/BATON_logo_orizzontale_scuro.svg" width="360" alt="Baton">
  </picture>
</p>

<p align="center"><b>A fast segmented download manager for Windows</b></p>

<p align="center">
  <a href="https://github.com/AndreaAzzarello/baton/actions/workflows/ci.yml"><img src="https://github.com/AndreaAzzarello/baton/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue.svg" alt="License: MIT"></a>
  <a href="https://github.com/AndreaAzzarello/baton/releases/latest"><img src="https://img.shields.io/github/v/release/AndreaAzzarello/baton" alt="Latest release"></a>
  <a href="https://github.com/AndreaAzzarello/baton/releases"><img src="https://img.shields.io/github/downloads/AndreaAzzarello/baton/total" alt="Total downloads"></a>
  <img src="https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D4" alt="Platform: Windows 10/11 x64">
</p>

<p align="center"><b>English</b> · <a href="README.it.md">Italiano</a></p>

> **A 524.3 MB file (524,288,000 bytes) in 32.9 s, 15.9 MB/s**: measured end to end with the real app, on the benchmark's S1 setup (8 connections, each capped at 2 MB/s, 40 ms latency; the setup allows 16 MB/s). Median of 10 alternated rounds, spread under 0.1 %.
> The same file over one connection at that cap would take 262 s (a calculation, 524,288,000 / 2,000,000, not a measurement).
> On these links Baton 1.5 takes the same time as Baton 1.4.2 (within 0.3 %): what changed is the cost around the transfer, 20 to 24 % less CPU and a first byte 56 to 68 % earlier, and ten downloads from one host open 46 connections instead of 162 (engine alone).
> Conditions, every table and the commands to repeat it: [docs/benchmarks.md](docs/benchmarks.md).

| Light theme | Dark theme |
|---|---|
| ![Baton's main window in the light theme, three downloads selected](docs/screenshots/main-light.png) | ![Baton's main window in the dark theme, three downloads selected](docs/screenshots/main-dark.png) |

<p align="center"><img src="docs/screenshots/demo.gif" width="560" alt="Adding a download: the progress window shows eight connections working on the file's segments, then pause and resume"></p>

<p align="center"><i>Screenshots made with test data. The animation is real time, on the same server conditions as the benchmark (a 104.9 MB file, 104,857,600 bytes).</i></p>

## Why Baton?

In a relay race the baton is passed from runner to runner; in Baton, connections hand pieces of a file to each other:
when one finishes its range it takes over half of the largest range still left (dynamic segmentation), so a download keeps every
connection busy until the end. Baton is open source (MIT), written from scratch, and has **no telemetry**: it talks only to
the servers you download from and, when you enable or ask for an update check, to this repository's releases. Updates are **signed** and verified
before they are installed, and passwords, cookies and form data are encrypted with Windows DPAPI, never written in clear.
Details in [PRIVACY.md](PRIVACY.md).

## Features

- **Segmented downloads** with up to 32 connections (8 by default), dynamic segmentation, pause and resume (also after a restart).
- **Goes on by itself** after network errors, timeouts, 429 and 5xx, with growing waits; the partial file is kept when a link expires.
- **Queues and scheduling**: named queues, days and hours, hourly quotas, wake timers, end-of-queue actions.
- **Categories**: one folder for everything or a subfolder per file type, your choice; a category can have a folder of its own. Light, dark and system themes; notification-area icon.
- **HTTP/HTTPS, FTP/FTPS**, proxies (system, HTTP, SOCKS5, PAC) and authentication (Basic, Digest, NTLM, Negotiate).
- **HLS and DASH video** with quality, audio language and subtitles; merged into MP4 if you install ffmpeg.
- **Site grabber**: filtered files or an offline copy of static pages, respecting robots.txt, with sync and scheduling.
- **Browser integration** for Chrome, Edge, Opera, Brave and Firefox: captured downloads, context menu, forms (POST),
  "Download all", and a video button that can be closed, minimized or kept in the extension's menu.
- **File Explorer-style list**: multiple selection, drag files out, Del to remove, Shift+Del to send files to the Recycle Bin.
- **Clear completed** (Ctrl+Shift+Del): removes finished downloads from the list, files kept unless you tick the Recycle
  Bin; optionally by itself after N days.
- **After the download**: optional hash check and antivirus scan.
- **Duplicates**: warns before downloading the same file again, even one removed from the list (the history keeps no address, only a keyed hash).
- **Clipboard** (optional, off by default): offers to download a link you copy; the copied text is never stored.
- **Command line**: `batonctl` adds and controls downloads from scripts, see [docs/CLI.md](docs/CLI.md).
- **MCP server** (off by default): `batonctl mcp` lets AI agents such as Claude Code list and control downloads, with levels and fixed limits, see [docs/MCP.md](docs/MCP.md).
- **Local API** (off by default): a token-protected REST API on `127.0.0.1` for scripts and agents, never reachable from the network, see [docs/API.md](docs/API.md).
- **Rules**: the first matching rule (site, address, type, size, origin) picks folder, queue, name and more when a download is added; every application is in the activity log.
- **Signed updates** (ECDSA P-256) with automatic rollback; settings and rules export and import.

## Download & install

Requires Windows 10 (1809 or later) or Windows 11, x64. The .NET runtime is included and **no administrator rights** are
needed. Pick one:

| | How | Updates |
|---|---|---|
| **Installer** (recommended) | Download `Baton-Setup-<version>.exe` from **[Releases](https://github.com/AndreaAzzarello/baton/releases/latest)** and run it. It installs for your user only in `%LOCALAPPDATA%\Programs\Baton`, with a Start menu shortcut (Desktop optional) and an entry in **Settings › Apps › Installed apps** to uninstall. | in the app, or run a newer setup |
| **winget** (once the package is accepted) | `winget install AndreaAzzarello.Baton` | `winget upgrade AndreaAzzarello.Baton` |
| **Scoop** | `scoop bucket add baton https://github.com/AndreaAzzarello/scoop-baton`<br>`scoop install baton/baton` | `scoop update baton` |
| **Portable** | Extract `Baton-<version>-portable.zip` anywhere (also a USB stick) and run `Baton.exe`. | in the app |
| **Portable, lite** | Extract `Baton-<version>-portable-lite.zip` (17.42 MB, 17,416,069 bytes, against 75.32 MB, 75,316,627 bytes, for the full portable zip): the same program, but it needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) installed. Scoop: `scoop install baton/baton-lite`. | in the app (it stays lite) |

The **lite** build is for PCs that already have the .NET 10 Desktop Runtime: it is the same Baton in a much smaller download (unpacked, its `Baton.exe` is 34.57 MB, 34,572,876 bytes, against 165.87 MB, 165,868,156 bytes, for the full one; sizes of the released 1.5.0 files). Without
the runtime it does not start (Windows says which one is missing). Settings › Updates tells which build you have, and a lite build
only updates to a lite build (a release without one tells you instead of switching you to the full program). Get it from the zip, not
from the bare `Baton-lite-net10.exe` file in the release, which is what the updater downloads.

The **portable** version keeps everything in the `Data` folder next to `Baton.exe` and writes nothing to the registry: it
only asks whether to register itself for the browser extension, and writes the start-with-Windows entry only if you turn
it on (it then points to that folder: if you move it, turn the option off and on again). It shows completed downloads
in its notification-area icon instead of Windows notifications. Deleting `portable.flag` turns it into a normal
copy that uses `%LOCALAPPDATA%\Baton`.

**Uninstalling** (installer, winget) removes the program, its shortcuts and what it registered for browsers, `baton:`
links, notifications and start with Windows. It asks whether to keep your download list and settings (kept by default;
silent uninstalls always keep them); downloaded files are never deleted.

The installer finds earlier copies: data of a portable copy can be copied into the installed one, a copy that the browsers
or start with Windows pointed to is replaced in those registrations (and left on disk), and data of DownloadManager 1.1
is copied at the first start ([migration notes](README.it.md#da-downloadmanager-11-a-baton), Italian).

> [!NOTE]
> Until the releases are signed with a code-signing certificate, the files are signed only
> with the project's release key, so Windows SmartScreen may warn you. After [verifying the release](#verify-a-release),
> choose **More info › Run anyway**. See the [code signing policy](docs/SIGNING.md).

## Language

The interface is in **English** and **Italian**. By default it follows Windows (Italian for an Italian Windows, English
for any other language); change it in **Settings › General › Language**, it applies at once. Dates, numbers and sizes
follow the chosen language. The browser extension follows the browser's language.

## Browser extension

The extension is included in the installer, the portable zip and Scoop: no separate download. It sits next to
`Baton.exe` (`%LOCALAPPDATA%\Programs\Baton` once installed), and the first-run wizard and **Settings › General** show
its full path with **Open the extension folder** and **Copy the path**. Start Baton once first: it registers the native
messaging host the extension talks to.

- **Chrome, Edge, Opera, Brave**: open `chrome://extensions` (or `edge://`, `opera://`, `brave://`), turn on
  **Developer mode**, choose **Load unpacked** and select the `extension` folder next to `Baton.exe`.
- **Firefox** (128 or later): `baton-firefox.xpi` next to `Baton.exe` is not signed by Mozilla, so regular Firefox loads
  it only as a temporary add-on (`about:debugging#/runtime/this-firefox` › **Load Temporary Add-on**). For a permanent install, sign it
  with your own AMO keys ([how](README.it.md#firefox-permanente-firma-non-elencata-su-addonsmozillaorg)) or use Firefox
  Developer Edition or Nightly.

In the extension's popup, **Check connection** tells you whether the app answers. When the app updates itself (from
1.3.3), it also installs the signed extension of the same version in that folder, keeping the previous one for
**Restore previous version**, and Chromium browsers reload it on their own; if one keeps the old version, its popup
says to reload it from `chrome://extensions`.

## Verify a release

`Baton.exe`, the installer and the extension's package `baton-extension-<version>.zip` each carry a SHA-256 hash (`.sha256`) and an ECDSA P-256 signature (`.sig`) of
"version + file name + SHA-256", made with a private key that never leaves the author's PC. The public keys are in
[`release-keys.txt`](src/Baton.Core/Updates/release-keys.txt): `b80f666050fcbc7d` (main) and `cc691630b30bf7f1` (spare).
Releases carry no Authenticode signature: SignPath Foundation declined the application, so Windows SmartScreen may warn on
first run; integrity is checked with this signature and the SHA-256. From a clone of this repository:

```powershell
.\tools\verify-release.ps1 -Exe "$HOME\Downloads\Baton-Setup-1.3.6.exe"
# OK: Baton-Setup-1.4.0.exe 1.4.0, SHA-256 …, signed by b80f666050fcbc7d; no Authenticode signature.
```

`SHA256SUMS.txt` lists the hashes of every file of the release, also the portable zip and the extension packages.

Hash only, without cloning: `(Get-FileHash .\Baton.exe -Algorithm SHA256).Hash` must match the content of
`Baton.exe.sha256`. The hash proves the file is intact; the signature proves who made it. The app runs the same checks
before installing an update.

## Build from source

Requirements: .NET 10 SDK and Node.js (for the extension's tests).

```powershell
dotnet build Baton.slnx                                          # zero warnings expected
dotnet test Baton.slnx                                           # xUnit, WPF UI and extension tests
dotnet publish src\Baton.App -c Release -r win-x64 -o publish    # self-contained Baton.exe
dotnet publish src\Baton.Cli -c Release -r win-x64 --self-contained -o publish   # batonctl.exe
node tools/build-extension.mjs                                   # dist\chromium, dist\firefox and their packages
.\tools\build-packages.ps1                                       # installer (Inno Setup 6) and portable zip
```

The SDK version is pinned in `global.json`, so the same commit gives the same `Baton.exe` (`-p:ContinuousIntegrationBuild=true`).
Releases are built by [`release.yml`](.github/workflows/release.yml); the release process is in [docs/SIGNING.md](docs/SIGNING.md).

To contribute, read [CONTRIBUTING.md](CONTRIBUTING.md).

## Known issues

- No SFTP; the grabber reads static HTML/CSS only (no JavaScript); subtitles are WebVTT only.
- The Firefox extension must be signed by the user ([details](README.it.md#limiti-noti-known-issues), Italian).
- Installed with Scoop, update with `scoop update baton`: the in-app updater works too, but Scoop then keeps showing the
  older version.
- From 1.3.3 the in-app updater also replaces the extension next to `Baton.exe`. Chromium browsers reload it by
  themselves; Firefox keeps a temporary add-on as it was loaded, so load the new `baton-firefox.xpi` (its popup says so).
  Updates made by 1.3.2 or earlier replaced only `Baton.exe`: 1.3.3 fetches its own signed extension once it starts.
- Versions up to 1.4.2 install any program that the release signed under its own name when the update address is a custom one (not GitHub's): whoever controls such an address could offer them another signed file of the release (the installer, `batonctl.exe`, or the lite build), which would be installed as `Baton.exe`. It is never code of the attacker, and an app that does not start is rolled back after 90 seconds. 1.5 only takes the program by its exact name for its own build. The default address (the project's GitHub releases) is not affected.
- Duplicate check: a download whose size and ETag (without one, Last-Modified) equal those of a finished download is paused as a possible duplicate, even from another address. A multi-part archive with parts of the same size can meet this: the download waits for your choice ("Download anyway") and no data is lost.
- An internal security audit of 1.1.0 confirmed no vulnerabilities but left **8 leads to validate**, none reproduced yet.
  Reports are welcome through [SECURITY.md](SECURITY.md).

| # | Lead (unconfirmed) | Current mitigation |
|---|---|---|
| L1 | "Download all" forwards cookies of the chosen links' hosts (up to 50) | Needs a click and a confirmation; use it on sites you trust |
| L2 | "Update address" to another host could resend saved logins or form data | Credentials are bound to scheme, host and port; check the new address |
| L3 | A PAC script sees full https URLs and could leak them over DNS | Use trusted PAC files only (https or local) |
| L4 | Cross-site form POSTs under public suffixes missing from the built-in list skip the confirmation | Keep browser-download confirmation on |
| L5 | Shell file types (`.library-ms`, `.url`, `.scf`, `.lnk`, …) have no per-type policy | Files get the Internet mark (`Zone.Identifier`) |
| L6 | Offline copies may keep scripts in HTML saved with unusual extensions | Known scripts are removed; open copies in an up-to-date browser |
| L7 | A scheduled file grab may save server-chosen types (such as `.exe`) | Nothing is executed; check scheduled projects' folders |
| L8 | Imported settings with a relative category folder could target the Startup folder | Import only your own files; nothing is preselected |

## Roadmap

- **Now (1.4.2)**: MCP server for AI agents (`batonctl mcp`), after 1.4.1 (local API, automatic rules, activity log) and 1.4.0 (command line, duplicates, clipboard monitor, IDM-style save folders). No Authenticode signature: SignPath Foundation declined the application. Winget: not available yet.
- **Next, 1.5 "Speed and launch"**: a benchmark you can run yourself, measured engine optimizations, a lighter download for people who already have the .NET 10 Desktop Runtime, community translations.
- **Then, 1.6 "AI, optional and privacy-first"**: natural-language commands and smarter grabber filters, off by default, your own API key.
- **Exploring**: Metalink, archive extraction, browser stores, more languages, a cross-platform 2.x.

Details in [ROADMAP.md](ROADMAP.md); ideas and votes in [Discussions](https://github.com/AndreaAzzarello/baton/discussions/categories/ideas).

## Documentation

- **[Command line](docs/CLI.md)** · **[Full guide (Italian)](README.it.md)**: every feature, settings, data, performance, troubleshooting.
- [CHANGELOG.md](CHANGELOG.md) · [ROADMAP.md](ROADMAP.md) · [PRIVACY.md](PRIVACY.md) · [SECURITY.md](SECURITY.md) ·
  [CONTRIBUTING.md](CONTRIBUTING.md) · [Code of conduct](CODE_OF_CONDUCT.md)

**Translations welcome**: the texts of the app and of the extension are JSON files in [`locales/`](locales), one per
language, turned into resources by [`tools/make_resx.py`](tools/make_resx.py) and [`tools/make_locales.py`](tools/make_locales.py).
A new language is two files and no code; "Translating Baton" in [CONTRIBUTING](CONTRIBUTING.md#translating-baton) explains how.
The app is in English and Italian today.

## Brand and license

The code is released under the [MIT license](LICENSE) © 2026 Andrea Azzarello. Third-party components:
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). The Baton name, logo and icons ([`docs/brand/kit`](docs/brand/kit)) belong
to the project and **are not covered by the MIT license**: you may show them to refer to Baton, unmodified; derived
products should use a different name and logo. Baton is an independent project, not affiliated with any commercial product;
the extension's integration modes take only the idea, never the code, from "Download with…" (MPL 2.0).
