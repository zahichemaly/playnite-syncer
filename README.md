# Syncer

A [Playnite](https://playnite.link) add-on that keeps your game saves in sync across your PCs through your own Google Drive, OneDrive, Dropbox or MEGA account, or a folder they share, such as on a NAS.

> **Status: version 0.2.0.** Syncing on game start and exit works and has been tested on two PCs, including conflicts, offline play and Playnite closing mid-game. OneDrive, Dropbox, MEGA and shared folders are new in 0.2.0. See the [roadmap](#roadmap).

<p align="center">
  <img src="src/SaveSync/icon.png" alt="Syncer icon: an arcade joystick" width="128" height="128">
</p>

## How it works

- **Before a game starts,** Syncer downloads the newest saves from your cloud if another PC has played since.
- **After you quit,** it uploads your saves.
- **Nothing is overwritten silently.** Your local saves are backed up before every download. If both PCs changed the saves, you choose which to keep.
- **Your cloud, your data.** Saves go to a `PlayniteSaveSync` folder in your own Google Drive, OneDrive, Dropbox, MEGA account or shared folder, which keeps the last 10 versions of each game's saves.

## Install

1. Download `Syncer-<version>.pext` from the [latest release](https://github.com/zahichemaly/playnite-syncer/releases/latest).
2. Drag the `.pext` onto Playnite, or double-click it. Confirm the installation, then restart Playnite.
3. Open **Extensions → Syncer → Settings…**, choose **Google Drive**, **OneDrive**, **Dropbox** or **MEGA** and sign in, or choose **Shared folder** and pick the folder. **Use the same service and account, or the same shared folder, on every PC.**

Do this on every PC you play on.

## Using it

1. Right-click a game → **Syncer → Set up save sync…**, add the folder where it keeps its saves, and save.
2. Play. On your other PCs:
   - **Games from Steam, GOG and other libraries:** when you launch one, Syncer offers to sync it.
   - **Games you added by hand:** use **Set up save sync… → Pick from Google Drive…** (the button names the service you chose).

If something needs your attention, such as an upload that failed or a conflict you postponed, a Playnite notification tells you. Click it to retry. Each game's **Syncer** menu also has **Upload saves now**, **Download saves from …** and **Open local backups**.

**Switching services:** choose the other one in the settings and sign in. Syncer copies each game's setup to the new service, and each game's saves go there the next time you quit it. Nothing is deleted from the old service. Switch on every PC.

Not sure where a game keeps its saves? [PCGamingWiki](https://www.pcgamingwiki.com) lists it under "Save game data location" for most games.

## Requirements

- Windows with Playnite 10 (tested with 10.65)
- A Google account, a personal Microsoft account (for OneDrive), a Dropbox account, a MEGA account, or a folder all your PCs can reach (a NAS or other network share, or a folder another app keeps in sync)

## Privacy and safety

- Your sign-in is stored on your PC, encrypted for your Windows account.
- **Google Drive:** the plugin can only see files it created in your Drive (Google's `drive.file` permission), not the rest of your Drive.
- **OneDrive:** the plugin can only see its own folder, `Apps/Syncer` in your OneDrive (Microsoft's App folder permission). **Sign out** forgets the sign-in on this PC; to also remove Syncer's access from your Microsoft account, use account.live.com/consent/Manage.
- **Dropbox:** the plugin can only see its own folder, `Apps/Syncer for Playnite` in your Dropbox (Dropbox's App folder permission). **Sign out** forgets the sign-in on this PC and ends Syncer's access at Dropbox.
- **MEGA:** MEGA can't give an app access to just one folder, so Syncer's session could open your whole MEGA account. Syncer only reads and writes its own folder. Your password is used once to sign in and never stored, and **Sign out** ends the session at MEGA.
- **Shared folder:** your saves stay on your own devices and network; no online service is involved.
- Save folders with more than 10,000 files or 1 GB are refused. That's almost always a wrong path, such as the game's install folder.

## Limitations

- Only games launched from Playnite are synced.
- Don't turn it on for games that already sync their saves elsewhere (for example Steam Cloud).
- Games started through a separate launcher may look closed to Playnite too early. Use Playnite's tracking settings for that game, or **Upload now** after you quit.
- **OneDrive:** personal Microsoft accounts only, not work or school ones. Each request to OneDrive can take about a second, so even a small sync takes a few seconds.
- **MEGA:** transfers are slower than with Google Drive, often under 1 MB/s, so large saves take a while; the sync dialog shows the progress. MEGA also can't list a single folder, so every sync lists your whole MEGA account, and accounts with many thousands of files sync more slowly.
- **Shared folder:** each PC needs to reach it when you play. If it can't (the NAS is off, or you're away from home), Syncer waits up to 5 seconds, then asks before you play without syncing; your saves are uploaded the next time you quit with the folder reachable.

## Troubleshooting

- **"Google hasn't verified this app" when signing in:** the app isn't verified by Google yet. Choose **Advanced → Go to …** to continue.
- **Asked to sign in again:** click **Sign in now** in the message, or sign in from Syncer's settings. Google ends a sign-in if it goes unused for 6 months, or if you remove Syncer's access in your Google account. Microsoft ends it after 90 days without use, or if you remove Syncer's access in your Microsoft account. MEGA ends it if the session is closed from your MEGA account.
- **What did Syncer do?** It logs every sync to `%APPDATA%\Playnite\extensions.log`, in lines containing `SaveSync`.
- **Getting an older version back:**
  - **Before a download replaced them:** your local saves are in the game's **Syncer → Open local backups**.
  - **Any recent version:** your cloud keeps them in `PlayniteSaveSync/<game>/snapshots`.
  - **Restoring one:** each version is a zip. Close the game and unzip the files under `root0/` into the game's (first) save folder. A restore button is planned.
- **Developing on a PC:** if you load the plugin from the build folder (Playnite's **External extensions**), don't also install the `.pext` on that PC.

## Building from source

You need Windows and the [.NET SDK](https://dotnet.microsoft.com/download) 9.0.200 or newer (tested with 10.0). Visual Studio isn't required.

1. Clone the repository:
   ```powershell
   git clone https://github.com/zahichemaly/playnite-syncer.git
   ```
2. Create a Google OAuth client of type **Desktop app** ([steps in PLAN.md §6](PLAN.md#6-one-time-google-cloud-setup-done-by-the-user-needed-before-phase-0s-drive-check)). Download its JSON and save it as `google-client.json` in the repository root. It's git-ignored.
3. Build:
   ```powershell
   dotnet build SaveSync.slnx
   ```
4. To try it, open **Settings → For developers → External extensions** in Playnite, add `src\SaveSync\bin\Debug\net462`, and restart Playnite.
5. To make an installable package, run the script below. It builds in Release mode, checks that the package contains no local paths, and writes `artifacts\Syncer-<version>.pext` with its SHA-256 next to it. Playnite doesn't need to be installed.
   ```powershell
   .\scripts\pack.ps1
   ```

The version number lives in `Directory.Build.props` and `src\SaveSync\extension.yaml`. Change both together; the pack script checks that they match.

To run the tests:

```powershell
dotnet test tests/SaveSync.Core.Tests
```

```powershell
dotnet test tests/SaveSync.GoogleDrive.Tests
```

```powershell
dotnet test tests/SaveSync.OneDrive.Tests
```

```powershell
dotnet test tests/SaveSync.Dropbox.Tests
```

```powershell
dotnet test tests/SaveSync.Mega.Tests
```

The Google Drive and MEGA tests include live tests against your real account. They're skipped unless you set `SAVESYNC_DRIVE_TESTS=1` or `SAVESYNC_MEGA_TESTS=1` and have signed in through the plugin. They work in a temporary `PlayniteSaveSync-test-…` folder; Drive's is moved to the trash when they finish, and MEGA's is deleted.

| Path | Contents |
|---|---|
| `src/SaveSync` | The Playnite plugin |
| `src/SaveSync.Core` | The sync engine (no Playnite or cloud dependencies) |
| `src/SaveSync.GoogleDrive` | Google sign-in and the Google Drive storage |
| `src/SaveSync.OneDrive` | Microsoft sign-in and the OneDrive storage, over Microsoft Graph |
| `src/SaveSync.Dropbox` | Dropbox sign-in and the Dropbox storage, over the Dropbox HTTP API |
| `src/SaveSync.Mega` | MEGA sign-in and the MEGA storage, over [MegaApiClient](https://github.com/gpailler/MegaApiClient) |
| `tests/` | Tests, including simulations of several PCs |
| `scripts/pack.ps1` | Builds the installable `.pext` |
| `.github/workflows/release.yml` | Builds, tests and packs a release on GitHub |
| `notes/releases/` | Release notes, one file per version |
| `PLAN.md` | Design and implementation plan |

## Releasing

Releases are built on GitHub by the [release workflow](.github/workflows/release.yml), not on a PC.

**Once:** add the repository secret `GOOGLE_CLIENT_JSON` under **Settings → Secrets and variables → Actions**, with the contents of the Desktop app OAuth client JSON. The workflow writes it into the package, which is how users sign in. It never goes into the repository.

**For each release:**

1. Change the version in `Directory.Build.props` and `src/SaveSync/extension.yaml`.
2. Write the release notes in `notes/releases/<version>.md`.
3. Commit and push to `main`, then tag that commit and push the tag:
   ```powershell
   git tag v0.1.4
   ```
   ```powershell
   git push origin v0.1.4
   ```
4. The workflow checks the versions, runs the tests, packs `Syncer-<version>.pext`, and **publishes** the release with the notes and the package's SHA-256. It's public right away and becomes the latest release. If a check or test fails, nothing is published.

**Before tagging, try the build:** run **Actions → Release → Run workflow** on `main`. It does everything except publishing, and keeps the `.pext` on the run's page for 14 days, so you can install it and test it first.

## Roadmap

- [x] Phase 0: feasibility checks in Playnite and Google Drive
- [x] Phase 1: core sync engine
- [x] Phase 2: Google Drive storage
- [x] Phase 3: Playnite integration (sync on launch and exit, dialogs, set-up window)
- [x] Phase 4: installable package, testing on two PCs, and the first release
- [x] OneDrive, Dropbox, MEGA and shared folders as other places to keep saves (0.2.0)
- [ ] Phase 5: restoring older versions from Playnite, automatic save-folder suggestions

## License

[MIT](LICENSE). This project isn't affiliated with Playnite, Google, Microsoft, Dropbox or MEGA. It uses [MegaApiClient](https://github.com/gpailler/MegaApiClient) (MIT) for MEGA.
