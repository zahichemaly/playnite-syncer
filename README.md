# Syncer

A [Playnite](https://playnite.link) add-on that keeps your game saves in sync across your PCs through your own Google Drive.

> **Status: test version 0.1.0.** Syncing on game start and exit works and has been tested on one PC, including conflicts. Testing on two real PCs is in progress, and there's no public release yet. See the [roadmap](#roadmap).

<p align="center">
  <img src="src/SaveSync/icon.png" alt="Syncer icon: an arcade joystick" width="128" height="128">
</p>

## How it works

- **Before a game starts,** Syncer downloads the newest saves from your Google Drive if another PC has played since.
- **After you quit,** it uploads your saves.
- **Nothing is overwritten silently.** Your local saves are backed up before every download. If both PCs changed the saves, you choose which to keep.
- **Your Drive, your data.** Saves go to a `PlayniteSaveSync` folder in your own Google Drive, and Drive keeps the last 10 versions of each game's saves.

## Install

1. Get the package, `SaveSync_…_0_1_0.pext`. Until there's a public release, build it yourself with `scripts\pack.ps1` (see [Building from source](#building-from-source)).
2. Drag the `.pext` onto Playnite, or double-click it. Confirm the installation, then restart Playnite.
3. Open **Extensions → Syncer → Settings…** and click **Sign in to Google**. **Use the same Google account on every PC.**

Do this on every PC you play on.

## Using it

1. Right-click a game → **Syncer → Set up save sync…**, add the folder where it keeps its saves, and save.
2. Play. On your other PCs:
   - **Games from Steam, GOG and other libraries:** when you launch one, Syncer offers to sync it.
   - **Games you added by hand:** use **Set up save sync… → Pick from Google Drive…**.

If something needs your attention, such as an upload that failed or a conflict you postponed, a Playnite notification tells you. Click it to retry. Each game's **Syncer** menu also has **Upload saves now**, **Download saves from Google Drive…** and **Open local backups**.

Not sure where a game keeps its saves? [PCGamingWiki](https://www.pcgamingwiki.com) lists it under "Save game data location" for most games.

## Requirements

- Windows with Playnite 10 (tested with 10.65)
- A Google account

## Privacy and safety

- The plugin can only see files it created in your Drive (Google's `drive.file` permission), not the rest of your Drive.
- Your Google sign-in is stored on your PC, encrypted for your Windows account.
- Save folders with more than 10,000 files or 1 GB are refused. That's almost always a wrong path, such as the game's install folder.

## Limitations

- Only games launched from Playnite are synced.
- Don't turn it on for games that already sync their saves elsewhere (for example Steam Cloud).
- Games started through a separate launcher may look closed to Playnite too early. Use Playnite's tracking settings for that game, or **Upload now** after you quit.

## Troubleshooting

- **"Google hasn't verified this app" when signing in:** the app isn't verified by Google yet. Choose **Advanced → Go to …** to continue.
- **Asked to sign in again:** click **Sign in now** in the message, or sign in from Syncer's settings. Google ends a sign-in if it goes unused for 6 months, or if you remove Syncer's access in your Google account.
- **What did Syncer do?** It logs every sync to `%APPDATA%\Playnite\extensions.log`, in lines containing `SaveSync`.
- **Getting an older version back:**
  - **Before a download replaced them:** your local saves are in the game's **Syncer → Open local backups**.
  - **Any recent version:** Drive keeps them in `PlayniteSaveSync/<game>/snapshots`.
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
5. To make an installable package, run the script below. It needs Playnite installed, because it uses Playnite's Toolbox. The package lands in `artifacts\`.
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

The Google Drive tests include live tests against your real Drive. They're skipped unless you set `SAVESYNC_DRIVE_TESTS=1` and have signed in through the plugin. They work in a temporary `PlayniteSaveSync-test-…` folder and move it to the Drive trash when they finish.

| Path | Contents |
|---|---|
| `src/SaveSync` | The Playnite plugin |
| `src/SaveSync.Core` | The sync engine (no Playnite or Google dependencies) |
| `src/SaveSync.GoogleDrive` | Google sign-in and the Google Drive storage |
| `tests/` | Tests, including simulations of several PCs |
| `scripts/pack.ps1` | Builds the installable `.pext` |
| `PLAN.md` | Design and implementation plan |

## Roadmap

- [x] Phase 0: feasibility checks in Playnite and Google Drive
- [x] Phase 1: core sync engine
- [x] Phase 2: Google Drive storage
- [x] Phase 3: Playnite integration (sync on launch and exit, dialogs, set-up window)
- [ ] Phase 4: installable package (done) and testing on two PCs (in progress)
- [ ] Phase 5: restoring older versions from Playnite, automatic save-folder suggestions

## License

[MIT](LICENSE). This project isn't affiliated with Playnite or Google.
