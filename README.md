# Playnite Save Sync

Keep your game saves in sync across your PCs through your own Google Drive, right from [Playnite](https://playnite.link).

> **Status: in development.** The sync engine is built and tested, but it isn't connected to Playnite yet, so the plugin can't sync saves today. See the [roadmap](#roadmap).

## How it works

- **Before a game starts,** Save Sync downloads the newest saves from your Google Drive if another PC has played since.
- **After you quit,** it uploads your saves.
- **Nothing is overwritten silently.** Your local saves are backed up before every download. If both PCs changed the saves, you choose which to keep.
- **Your Drive, your data.** Saves go to a `PlayniteSaveSync` folder in your own Google Drive, and Drive keeps the last 10 versions of each game's saves.

## Using it (once released)

1. Install the plugin on every PC you play on, and sign in to Google once per PC.
2. Right-click a game → **Save Sync → Configure…** and pick its save folder.
3. Play. On your other PCs, games from Steam, GOG and other libraries are matched automatically. For games you added by hand, pick the game from the list of games already in your Drive.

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

## Building from source

You need Windows and the [.NET SDK](https://dotnet.microsoft.com/download) 9.0.200 or newer (tested with 10.0). Visual Studio isn't required.

1. Clone the repository:
   ```powershell
   git clone https://github.com/zahichemaly/playnite-sync.git
   ```
2. Create a Google OAuth client of type **Desktop app** ([steps in PLAN.md §6](PLAN.md#6-one-time-google-cloud-setup-done-by-the-user-needed-before-phase-0s-drive-check)). Download its JSON and save it as `google-client.json` in the repository root. It's git-ignored.
3. Build:
   ```powershell
   dotnet build SaveSync.slnx
   ```
4. In Playnite, open **Settings → For developers → External extensions**, add `src\SaveSync\bin\Debug\net462`, and restart Playnite.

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
| `PLAN.md` | Design and implementation plan |

## Roadmap

- [x] Phase 0: feasibility checks in Playnite and Google Drive
- [x] Phase 1: core sync engine
- [x] Phase 2: Google Drive storage
- [ ] Phase 3: Playnite integration (sync on launch and exit, dialogs, configure window)
- [ ] Phase 4: release package (`.pext`) and two-PC testing
- [ ] Phase 5: automatic save-folder suggestions

## License

[MIT](LICENSE). This project isn't affiliated with Playnite or Google.
