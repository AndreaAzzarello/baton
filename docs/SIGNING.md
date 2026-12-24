# Code signing policy

**Status (2026-11-16): releases carry no Authenticode signature.** SignPath Foundation declined the application, so there is no
code-signing certificate and nothing is signed by SignPath. Releases carry only the release-key signature (ECDSA) and the SHA-256
described below, and Windows SmartScreen may warn on first run. The SignPath parts of this page and of the workflow are kept
disabled for the case a certificate becomes available; none of them applies today.

## What is signed

| File | Signature | By |
| --- | --- | --- |
| `Baton.exe`, `batonctl.exe` (the command line, from 1.4) | Authenticode | SignPath Foundation, through SignPath.io |
| `Baton-Setup-<version>.exe` (installer) | Authenticode | SignPath Foundation, through SignPath.io |
| `Baton.exe`, `batonctl.exe`, `Baton-Setup-<version>.exe`, `baton-extension-<version>.zip` | release key (ECDSA P-256), files `.sha256` and `.sig` | the author, on the author's own PC |

- Only binaries built from this repository, [github.com/AndreaAzzarello/baton](https://github.com/AndreaAzzarello/baton),
  are signed: Baton's own code, built by [`.github/workflows/release.yml`](../.github/workflows/release.yml) on GitHub-hosted
  runners from a version tag (`v*`) on the `main` branch. Nothing built elsewhere and no third-party program is signed.
- The installer is made with [Inno Setup](https://jrsoftware.org/isinfo.php) (its compiler is downloaded by the workflow
  and checked against a fixed SHA-256); it contains the signed `Baton.exe` and Inno Setup's uninstaller.
- The portable zip contains the same signed `Baton.exe` and `batonctl.exe`; the extension's package for the updater also carries the signed `batonctl.exe`, so it follows the program's updates. The browser extension packages are not Windows binaries and are
  not part of this signing (the Firefox package is signed by Mozilla's add-on service).
- The product name in the files' metadata is always *Baton*, and the product version is the version of the tag.

## Team and roles

| Role | Members |
| --- | --- |
| Committers and reviewers | [Andrea Azzarello](https://github.com/AndreaAzzarello) |
| Approvers | [Andrea Azzarello](https://github.com/AndreaAzzarello) |

- Committers may change the source without further review; changes from anyone else arrive as pull requests and are
  reviewed by a reviewer before they are merged.
- Every signing request is approved by hand by an approver in SignPath, after checking that it comes from the release
  workflow of a version tag.
- Every team member uses multi-factor authentication for GitHub and for SignPath.

## Privacy

Baton does not transfer any information to other networked systems unless specifically requested by the user or the
person installing or operating it. It connects to the servers of the downloads, pages and sites the user asks for, and,
only when the user turns on "Check for updates at startup" (off by default), to the update address shown in the settings
(the project's GitHub releases by default). The browser extension talks only to the Baton app on the same computer.

## How a release is made

1. **CI builds.** A tag `v<version>` starts the release workflow: build with zero warnings, all tests, then `Baton.exe`
   (reproducible: SDK pinned in `global.json`, LF line endings, `ContinuousIntegrationBuild`: the same commit gives the
   same `Baton.exe` byte for byte on a PC and on GitHub Actions; the installer and the zip differ between machines).
2. **SignPath signs** `Baton.exe` and `batonctl.exe` with Authenticode (artifact configuration `baton-exe`, which must list both files); the installer and the portable
   zip are built from the signed program, then the installer is signed too (`baton-setup`). Each request waits for the
   approver. The workflow uploads everything as the artifact `baton-<version>-release`, with `SHA256SUMS.txt`.
3. **The author downloads** that artifact.
4. **Checks the Authenticode signatures** (`Get-AuthenticodeSignature`, status *Valid*, signer SignPath Foundation), then
   signs the **already signed** files with the release key: `tools\sign-release.ps1 -Exe <file> -Version <version>` for
   `Baton.exe`, `batonctl.exe`, for the installer and for the extension's package `baton-extension-<version>.zip` (from 1.3.3 the app's
   updater installs it next to `Baton.exe` only with a valid signature). The order matters: Authenticode changes the file,
   and the release key signs its final SHA-256 (the one the app's updater checks).
5. **Publishes** the GitHub release with those files, in this order (see "The lite build" below).

The private release key never leaves the author's PC and never reaches CI (it is encrypted with Windows DPAPI in
`%LOCALAPPDATA%`); the public keys are built into the app (`src/Baton.Core/Updates/release-keys.txt`).

Today step 2 is always skipped (no SignPath variables; the application was declined): the workflow produces the
same files without Authenticode, and steps 3–5 are the same.

## The lite build

Besides the full `Baton.exe` (which carries its own .NET, about 166 MB) a release has a lite build: a framework-dependent single file
(about 33 MB) that needs the .NET Desktop Runtime of its major version. On disk it is always called `Baton.exe`; **in a release it is
`Baton-lite-net<major>.exe`** (for 1.5: `Baton-lite-net10.exe`), and it is signed under that name. Its zip, `Baton-<version>-portable-lite.zip`,
holds it as `Baton.exe` next to the same self-contained `batonctl.exe` as the full zip (the updater puts that one next to either build).
The lite build is the one to get from the zip; the bare `Baton-lite-net10.exe` asset is the file the updater downloads.

Rules that keep the builds apart (the signature covers the file name, and old versions cannot be changed):

- A lite program is **never** signed or published as `Baton.exe`: `sign-release.ps1` and `verify-release.ps1` refuse a name that does not
  match the build (the lite build says "Baton lite" in its file description), and `build-packages.ps1` refuses a lite program as `Baton.exe`.
  The CI publishes it straight to its release name, in a folder of its own, and signs it with its own SignPath configuration
  (`baton-exe-lite`, whose file name must follow the .NET major).
- The manifest `latest.json` (for an update address that is not GitHub) is written by `tools\make-feed.ps1` from the signed files:
  the top level is the full build, as every version since 1.1 reads it; the lite build is `variants.lite`. `sign-release.ps1 -Url` is for
  `Baton.exe` only.
- **Upload order and what a client sees.** `Baton.exe` (with its `.sha256` and `.sig`) goes up first and alone (a draft with those three
  files), then the others one at a time, in the order `tools\release-assets.ps1 -Dir <folder>` prints; never re-upload an `.exe` over an
  existing asset (`--clobber`): delete it and upload it again. But GitHub's API lists the assets **by name**, not in the order they were
  uploaded (checked on the draft of 1.5.0 and on the published 1.4.2), so the upload order does not decide what a client reads.
  **Known limit:** version 1.1 and older take the *first* `.exe` of that list: with the names of 1.5.0 that is `Baton-lite-net10.exe`
  (it was `Baton-Setup-1.4.2.exe` already for 1.4.2). Versions 1.2 and later choose by exact name (`Baton.exe`, or `Baton-lite-net<N>.exe`
  for a lite build), wherever it is in the list; a 1.1 that takes the lite build installs it only if the PC has the .NET 10 Desktop Runtime.
- **Check.** `tools\release-assets.ps1 -Dir <folder> -Check <assets.json>` fails unless every file of the folder is an asset of the release and
  nothing else is (exact names), `Baton.exe` with its `.sha256` and `.sig` are there, and the `digest` (sha256) the API reports for each
  asset is the hash of the signed file in the folder. A draft is not returned by `releases/tags/<tag>`: read it by id
  (`gh api repos/AndreaAzzarello/baton/releases/<id>`, the id from `gh release view <tag> --json databaseId`). Check again after publishing,
  from `releases/latest` (the address the app reads). Every `gh` command is run by the maintainer, never by CI.

**A known limit of older versions.** Versions 1.1 to 1.4.2 read the program's name from a manifest's address and accept any file the release signed under that name, so with a custom update address (not GitHub's) someone who controls it can offer them another signed file of the release (the installer, `batonctl.exe`, the lite build) as `Baton.exe`; only genuine, signed code, and an app that does not start is rolled back. Nothing can be done for the versions already out. For GitHub releases, versions 1.2 and later take `Baton.exe` by its exact name, and `release-assets.ps1 -Check` (exact names and hashes) is a required step before publishing; in a manifest, never put a file other than `Baton.exe` at the top level. A signature format that carries the file's role (a statement "2") would close it for future versions.

## Verifying a download

```powershell
.\tools\verify-release.ps1 -Exe "$HOME\Downloads\Baton-Setup-1.3.3.exe"   # .sha256 and .sig next to it
```

It checks the SHA-256, the release-key signature (version + file name + hash) and, when the file carries one, the
Authenticode signature (`-RequireAuthenticode` to insist on it). Windows shows the Authenticode signer in the file's
Properties › Digital signatures.

## Setting up SignPath (maintainer notes)

- SignPath project `baton` with the GitHub trusted build system, origin verification on, signing policy
  `release-signing` with manual approval.
- Artifact configurations `baton-exe` and `baton-setup`: copies in [`.signpath/artifact-configurations`](../.signpath/artifact-configurations).
- In the GitHub repository: secret `SIGNPATH_API_TOKEN` (CI user's token), variables `SIGNPATH_ORGANIZATION_ID`,
  `SIGNPATH_PROJECT_SLUG` (`baton`), `SIGNPATH_SIGNING_POLICY_SLUG` (`release-signing`). With
  `SIGNPATH_ORGANIZATION_ID` empty the workflow builds without signing.
- `main` protected against force pushes and deletion; tags `v*` created only by the maintainer.
