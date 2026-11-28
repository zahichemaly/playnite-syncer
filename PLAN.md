# Playnite Save Sync: feasibility and implementation plan

> **Renamed on 2026-11-28:** the plugin's display name is now **Syncer**; this plan keeps its original wording. The rename covers the add-on list, menus, dialogs and docs. These stay the same, so existing settings and synced saves keep working: the plugin ID, the `SaveSync.*` projects and DLLs, and the `PlayniteSaveSync` Drive folder.

## 1. Goal

A Playnite plugin installed on two (or more) PCs that keeps a game's save files in sync through Google Drive:

- **Before launch:** pull the newest saves from Drive, if the cloud has something newer.
- **After exit:** push the local saves to Drive.
- Each game has a **sync ID** that links it across PCs.

## 2. Decisions taken

| Topic | Decision |
|---|---|
| Drive access | Google Drive REST API v3, called directly by the plugin (OAuth desktop flow) |
| Save locations | Paths entered by hand per game, stored with placeholders. Ludusavi/PCGamingWiki suggestions come in a later phase |
| Cloud format | Zip snapshots with history, plus a small JSON state file that marks the current one |
| Game identity | Automatic ID for library games (e.g. `steam-1245620`). Custom games are linked by hand from a list of the games already in Drive |
| Google client | The app's Desktop-app OAuth client JSON (`google-client.json`) ships next to the DLL, unencrypted: Google treats a desktop app's secret as not confidential. Each user signs in with their own Google account. **Service accounts are ruled out:** Google's docs say they have no Drive storage and can't own files, and the shared drives they'd need require Google Workspace |

## 3. Feasibility: **feasible**, with the risks below

### Verified facts

| Fact | Source | Consequence |
|---|---|---|
| Playnite **10.65** is installed at `D:\Playnite`. The plugin SDK is **PlayniteSDK 6.19.0** and targets **.NET Framework 4.6.2** | Local registry, nuget.org, Playnite docs | The plugin is a C# `GenericPlugin` targeting net462 |
| `OnGameStarting` is called **synchronously**. Playnite waits for every plugin's handler to return before it starts the game process. `args.CancelStartup = true` aborts the launch | Playnite source: `GamesEditor.PlayGame`, `ExtensionFactory.Controllers_Starting` | The download can run before launch, and the launch can be cancelled on a conflict or error |
| `OnGameStopped` is also called synchronously, with `ElapsedSeconds` and `ManuallyStopped` | `ExtensionFactory.InvokeOnGameStopped` | The upload runs after exit, inside a progress dialog |
| `Dialogs.ActivateGlobalProgress(...)` shows a blocking progress dialog that can be cancelled and runs the work in the background | SDK docs | Every network call is wrapped in it, so Playnite doesn't freeze |
| `Game.Id` is `Guid.NewGuid()`, so it **differs on each PC**. `PluginId` + `GameId` (for example the Steam app ID) stay the same for library games | `DatabaseObject.cs`, `Game.cs` | We need our own sync ID. It can be derived automatically for library games |
| Playnite ships **Newtonsoft.Json 10.0.3**, and it doesn't support loading two versions of one assembly. Google's .NET client libraries need Newtonsoft 13 | `Playnite.csproj`, SDK docs | **Don't use the `Google.Apis.*` NuGet packages.** Call the Drive REST API with `HttpClient`. Compile against Newtonsoft.Json 10.0.3 but don't bundle it; Playnite supplies it at runtime |
| `Playnite.SDK.Data.Serialization` has no JSON implementation of its own (the SDK DLL doesn't reference Newtonsoft); Playnite injects it at runtime | Reflection on `Playnite.SDK.dll` 6.19.0 | Use Newtonsoft directly in sync code, so unit tests can run outside Playnite |
| Google treats desktop apps as public clients: the client secret is not confidential, and PKCE plus a loopback redirect is the recommended flow. `drive.file` is a *non-sensitive* scope | Google OAuth docs | The OAuth flow needs no backend server |
| An External OAuth app in **"Testing"** status gets refresh tokens that **expire after 7 days** | Google OAuth docs | The Google Cloud project must be set to **"In production"** |
| .NET SDK 10.0.404 is installed. Visual Studio is not | Local check | **Confirmed in Phase 0:** `dotnet build` compiles the plugin (including WPF XAML) from an SDK-style csproj plus `Microsoft.NETFramework.ReferenceAssemblies`. Playnite's own Toolbox template is SDK-style too |

### Existing alternative (looked at, doesn't fully fit)

Ludusavi + the ludusavi-playnite plugin + rclone backs up saves on exit and can upload them to Google Drive. Its restore-before-play does **not** pull from the cloud first, though; cloud download is manual, and conflicts are resolved by hand. That doesn't meet the "sync before launch" requirement, so building our own plugin is justified. Its save-location manifest is still useful later (Phase 5).

### Risks and limitations

1. **Early `OnGameStopped`.** Playnite raises it when its tracking decides the game has exited. Games started through a launcher that exits right away can trigger it too early, so the upload would run before the game has written its save. *Mitigation:* use Playnite's per-action tracking settings for those games, add a manual "Upload now" menu item, and keep a configurable settle delay.
2. **Thread of `OnGameStarting`** wasn't confirmed (probably the UI thread). `ActivateGlobalProgress` copes with either. *Check it in Phase 0.*
3. **`drive.file` visibility across PCs.** Access is granted per OAuth client, so both PCs **must use the same client** (the shipped `google-client.json`). **Phase 0 confirmed it:** after revoking access and signing in again, the new grant saw and read the files the old one created. The physical two-PC check is still to do.
4. **Games launched outside Playnite** (for example straight from Steam) are not synced.
5. **Crash, power loss, or Playnite closed mid-session.** `OnGameStopped` never fires. *Mitigation:* write a local "session open" marker at launch. On the next Playnite start, raise a notification that offers to upload.
6. **Games that already use Steam Cloud.** Syncing them twice can trigger Steam's own conflict prompts. Don't enable this plugin for them (the README will say so).
7. **Clock differences between PCs.** Sync decisions use content hashes and revision numbers, never timestamps. Timestamps are only shown to the user.

## 4. Design

### 4.1 Google Drive layout (under *My Drive*)

```
PlayniteSaveSync/
  <SyncId>/                          e.g. steam-1245620, custom-hollow-knight
    game.json                        shared config: display name, save roots (with placeholders), include/exclude globs
    state.json                       commit point: { revision, snapshot, snapshotRef (Drive file ID), contentHash, fileCount, totalBytes, uploadedUtc, machine }
    snapshots/
      r000012_20261128-201503Z_GAMING-PC.zip
      r000011_...zip                 last N kept (default 10, plus always the current one), older ones deleted
    sessions/
      GAMING-PC.json                 "playing now" marker; each PC writes only its own file
```

- **The "current" save is whatever `state.json` points to.** A new snapshot is uploaded first. `state.json` is updated **last**, so an interrupted upload never leaves a half-written current save.
- Inside a zip, each save root gets its own prefix (`root0/…`, `root1/…`), so a game can have several save folders. A `savesync-manifest.json` entry lists every file with its size and SHA-256, so a download is verified before anything local is touched.
- "Playing now" markers are separate per-PC files rather than a lock inside `state.json`, so two PCs never write the same file just to start a game.
- Drive v3 has no conditional writes. Before writing `state.json`, the uploader re-reads it and checks that the revision hasn't moved since its decision. If it has, its snapshot is deleted and the decision is made again, which normally becomes a conflict. That leaves only a sub-second race window, which is acceptable for one person switching PCs.
- `game.json` lives in Drive. The second PC only links the game; the paths come down with it.

### 4.2 Path placeholders

| Placeholder | Resolves to |
|---|---|
| `%USERPROFILE%`, `%APPDATA%`, `%LOCALAPPDATA%`, `%PUBLIC%` | Environment variables |
| `{Documents}` | Known folder (handles redirection to OneDrive) |
| `{SavedGames}` | `FOLDERID_SavedGames` |
| `{LocalLow}` | `FOLDERID_LocalAppDataLow` (common for Unity games) |
| `{InstallDir}` | `Game.InstallDirectory` on that PC, via `PlayniteApi.ExpandGameVariables(game, path)` |

The "Browse…" button turns an absolute path back into placeholder form automatically. For example, `C:\Users\Me\AppData\Roaming\Foo` becomes `%APPDATA%\Foo`. This lets paths work across different Windows user names and install drives.

### 4.3 Local state (`GetPluginUserDataPath()`)

- **Settings:** Drive root folder name, number of snapshots to keep, number of local backups to keep, machine name, settle delay. (The OAuth client comes from `google-client.json` in the plugin folder, not from settings.)
- `google-token.bin`: the refresh token, encrypted with DPAPI `ProtectedData` (CurrentUser scope).
- `links.json`: maps the Playnite `Game.Id` to a `SyncId`.
- `state/<SyncId>.json`: `baseRevision`, `baseHash` (the last state this PC synced to), `sessionOpen`, `pendingUpload`.
- `backups/<SyncId>/*.zip`: a local safety copy, taken **before every overwrite of local files**. The last 5 are kept.

### 4.4 Sync ID

- **Library game** (`PluginId != Guid.Empty`): `<source-slug>-<GameId>`, e.g. `steam-1245620`. The second PC matches it automatically.
- **Custom or emulated game:** the configure dialog lists the existing `PlayniteSaveSync/*` entries (searchable), or you type a new name, which is slugified into `custom-<name>`.
- You can always override the ID.

### 4.5 Sync algorithm (three-way: Local, Base, Remote)

`L` = hash of the local save files, `B` = this PC's last-synced hash and revision, `R` = remote `state.json`.

**Before launch (`OnGameStarting`), for linked games only:**

| Situation | Action |
|---|---|
| No remote entry yet | Launch. The first upload happens on exit |
| `L == R.hash` | Already up to date. Record it as the base and launch |
| `L == B`, `R != B` (only the cloud changed) | Back up local, then **download and extract** the snapshot. Files inside the roots are made to match it |
| `L != B`, `R == B` (only local changed, e.g. a failed upload) | Launch. The upload happens on exit |
| No local save files at all (e.g. first launch on the second PC) | Download without asking. There's nothing local to lose |
| `L != B`, `R != B`, or no base yet and they differ | **Conflict dialog:** *Use cloud (local is backed up)* / *Keep local* / *Cancel launch*. It shows each side's PC name and time. *Keep local* adopts the cloud's revision as the base, so the local saves are uploaded over it on exit |
| Another PC's `sessions/<pc>.json` is less than 12 h old | Warning: "Being played on OTHER-PC since 20:15". The user can continue or cancel. Older markers are ignored, since that PC probably crashed |
| Drive unreachable or not signed in | Dialog: *Play offline* (sets `pendingUpload`) / *Cancel launch* |

Then the plugin writes `sessionOpen` locally and this PC's session marker. The marker is best-effort.

**After exit (`OnGameStopped`):**

1. Wait for the settle delay, then compute `L`. If `L == B`, or `L == R.hash`, nothing changed: remove the marker and stop.
2. If the save folders are now **empty** but the cloud has saves, never upload automatically. It's probably a wrong path, so ask.
3. Read `R`. If `R.revision != B.revision`, someone else uploaded in the meantime, so show the **conflict dialog**: *Upload mine as newest* / *Take cloud (local is backed up)* / *Decide later*.
4. Zip, upload to `snapshots/`, re-check `R`, update `state.json` (revision + 1), then delete snapshots beyond N.
5. Update the base, clear `sessionOpen` and `pendingUpload`, and remove the marker.

**Safety limits:** if a game's save folders hold more than 10,000 files or 1 GB, nothing is scanned or uploaded, and the user is told to check the path. That's almost always a whole install folder.

**On Playnite start (`OnApplicationStarted`):** for any game with `sessionOpen` or `pendingUpload`, add a Playnite notification. Clicking it runs the upload.

### 4.6 User interface

- **Game context menu → "Save Sync":** Configure… · Download now · Upload now · Restore snapshot… · Show files · Unlink.
- **Configure window (WPF):**
  - Sync ID: auto-filled, or picked from Drive.
  - Save roots: add a folder with Browse…, which converts the path to placeholders.
  - Include and exclude globs.
  - "Preview files" lists the files that would be synced, with their total size.
- **Settings page:**
  - **Sign in to Google** and **Sign out** buttons, the signed-in account, and whether `google-client.json` was found.
  - Root folder name, snapshots to keep, local backups to keep, settle delay, machine name.
- **Main menu:** "Save Sync status" lists every linked game with its local and cloud revision.

### 4.7 Project structure

```
playnite-syncer/
  PLAN.md, README.md (includes the Google Cloud setup guide)
  src/SaveSync/                  the Playnite plugin (references Playnite.SDK, SaveSync.Core, SaveSync.GoogleDrive)
    SaveSync.csproj              SDK-style, net462, UseWPF, PlayniteSDK 6.19.0
    extension.yaml
    SaveSyncPlugin.cs            GenericPlugin: event hooks and menus only, logic lives elsewhere
    Settings/                    SaveSyncSettings, SettingsViewModel, SettingsView.xaml
    UI/                          ConfigureGameWindow, ConflictDialog, StatusWindow
  src/SaveSync.Core/             the sync engine: no Playnite or Google references (net462)
    Paths/                       PathContext, PathTokens, PathFilter (globs)
    Snapshots/                   SaveScanner, SaveManifest, SnapshotArchive (zip/verify/restore), BackupStore
    Cloud/                       ICloudStore, LocalFolderStore
    Sync/                        SyncDecisions (pure decision table), SyncEngine, ISyncPrompts
    Model/                       GameSyncConfig, CloudState, SessionInfo, LocalSyncState(+Store)
  src/SaveSync.GoogleDrive/      Google sign-in and Drive: no Playnite references (net462)
                                 GoogleAuth (loopback + PKCE + DPAPI), GoogleClientConfig, GoogleHttp,
                                 DriveClient (REST v3, retries, resumable upload, checksums), GoogleDriveStore (ICloudStore)
  tests/SaveSync.Core.Tests/     xUnit, net462: decision table, two-PC simulation, paths, globs, snapshots, store contract
  tests/SaveSync.GoogleDrive.Tests/  Drive client against a fake HTTP server; live tests against real Drive (opt-in)
  scripts/pack.ps1               dotnet build -c Release, then Toolbox.exe pack, producing a .pext
```

`LocalFolderStore` uses the same `ICloudStore` interface as the Drive backend, backed by a plain folder. It lets the whole engine, including two simulated PCs, be tested without Google or a second computer.

## 5. Phases

### Phase 0: Spike (about half a day). Settle the unknowns before building

Probe build and test steps: [notes/phase0-spike.md](notes/phase0-spike.md).

**Status: passed on 2026-11-28.** Results are in the doc above. Two items are still open but don't block Phase 1: a launcher-based game, and the physical second-PC check.

- Scaffold the plugin, build it with `dotnet build` (no Visual Studio), and load it through Playnite → Settings → For developers → External extensions.
- Confirm that a 10-second `ActivateGlobalProgress` inside `OnGameStarting` delays the launch, and that `CancelStartup` aborts it. Log which thread it runs on.
- Log when `OnGameStopped` fires for a real Steam game.
- Do the OAuth loopback sign-in and upload a test file with `drive.file`. **List it from the second PC with the same client ID.**
- **Exit criteria:** all four confirmed, or the plan adjusted.

### Phase 1: Core engine (no UI, no Google)
- `PathTokens`, `Snapshot` (deterministic SHA-256 over sorted paths and content, zip/extract, safety backup), `SyncEngine` decision table, `LocalState`, `ICloudStore`, `LocalFolderStore`.
- Unit tests for every row of the table in 4.5, plus a two-machine simulation of: alternating play, offline play, a conflict, and an interrupted upload.

**Status: done on 2026-11-28** (branch `phase1-sync-engine`). `dotnet test tests/SaveSync.Core.Tests` runs 105 tests, all passing:
- Decision table: 19 rows, before launch and after exit.
- Two-PC simulation: 16 stories. They cover alternating play, offline play and recovery, all six conflict choices, the other-PC warning (including stale markers), an interrupted upload, another PC committing mid-upload, empty save folders, a second PC with its own saves, history pruning, and the `game.json` round trip.
- Paths, globs, sync IDs and snapshots: unicode names, timestamps, filters, corrupt or unsafe zips, and backups.

As a sanity check, removing the commit re-check from the engine makes the mid-upload test fail.

### Phase 2: Google Drive backend
- `GoogleAuth`: PKCE, a TCP listener on a random loopback port, the system browser, a DPAPI-protected refresh token, and automatic refresh.
- `GoogleDriveStore`: find or create folders by name and parent, list, download (`alt=media`), multipart upload (resumable above 5 MB), update `state.json`, delete old snapshots, and retry with exponential backoff on 429 and 5xx.
- An opt-in integration test against real Drive.

**Status: done on 2026-11-28** (branch `phase2-google-drive`). The Google code moved from the plugin into its own library, `SaveSync.GoogleDrive`.
- **Retries:** rate limits (429, 403 `rateLimitExceeded`), 5xx and network failures are retried with exponential backoff and jitter, honoring `Retry-After`. A 401 refreshes the token once.
- **Uploads:** above 5 MB they are resumable, in 8 MiB chunks. After a failure the client asks Google how much it has (the `Range` header of a 308) and continues from there. Every upload is checked against the size and MD5 that Drive reports back.
- **Downloads:** an interrupted download starts over cleanly.
- **Drive's name search lags behind new files** (measured at 1.6 s for a new game to show up to another PC). So the store caches the IDs it finds or creates, and the engine records the snapshot's **file ID in `state.json`** (`snapshotRef`). Another PC then fetches a brand-new snapshot directly, without searching. Only a brand-new game's first discovery depends on search.
- **Tests:** a shared `ICloudStore` contract (7 checks) runs on the folder store and on real Drive. There are 15 Drive-client tests against a fake HTTP server (retries, token refresh, chunking, resume after a dropped connection, checksum mismatch, interrupted download). There are 9 live tests, run with `SAVESYNC_DRIVE_TESTS=1`, and all pass against real Drive. They include three PCs, one of them switching in with an empty cache the moment another finished uploading. Live tests work in a `PlayniteSaveSync-test-…` folder that's moved to the trash afterwards.
- **Note for Phase 3:** each sync makes several Drive calls (roughly 0.2–0.5 s each), so the first check after Playnite starts can take a few seconds. Show it in the progress dialog. If it's too slow, persist the folder IDs between sessions.

### Phase 3: Playnite integration
- Event hooks wired to the engine inside progress dialogs. Conflict, offline and lock dialogs. Game menu, Configure window, settings page, status window. Startup recovery notifications.

**Status: built on 2026-11-28 (branch `phase3-playnite-integration`); testing in Playnite is still to do.** The steps are in [notes/phase3-testing.md](notes/phase3-testing.md).
- **Launch and exit:** `OnGameStarting` and `OnGameStopped` run the engine in Playnite's progress dialog. The exit sync waits the settle delay first. Cancelling during the launch sync cancels the launch. "Download now" can't be cancelled, because stopping halfway through replacing files is worse than waiting.
- **Dialogs:** the engine's questions (offline, playing on another PC, conflicts at launch and at exit) are Playnite dialogs that explain both sides and say that replaced saves are kept.
- **Game menu** (Save Sync): *Set up save sync…*, or, once a game is linked: *Upload saves now · Download saves from Google Drive… · Change save folders… · Open local backups · Stop syncing this game…*.
- **Set-up window:** the sync ID is filled in, and *Pick from Google Drive…* lists the synced games. Folders picked with *Add folder…* are turned into placeholders automatically. Include and exclude patterns are optional. *Check files* previews what would sync. Saving writes `game.json` to Drive and links the game on this PC.
- **On a second PC:** when an unlinked library game is launched and Drive already has its saves, Save Sync offers *Sync it / Never for this game / Not now*. This uses a list of Drive's games fetched once at startup, so unrelated launches don't wait on Drive.
- **Recovery:** at startup, any game whose last upload didn't finish gets a notification. So does a failed, cancelled or postponed upload. Clicking the notification uploads.
- **Settings:** sign in or out with the account shown; Drive folder name; this PC's name; versions to keep; local backups to keep; wait after closing.
- **Changed from the plan:** the status window is left out; the notifications and the per-game menu cover it. The snapshot browser stays in Phase 5. The Phase 0 probes are removed. The link between a Playnite game and its sync ID, with a local copy of its setup, lives in `links.json` (`LinkStore` in Core, tested).
- **Engine additions:** `DownloadLatestAsync` for "Download now". The restore step no longer honors cancellation once it starts writing into save folders.

### Phase 4: Packaging and two-PC rollout
- A README with a step-by-step Google Cloud setup and a "games not to enable" note (Steam Cloud). `pack.ps1` produces a `.pext`. Install on both PCs.
- Manual test matrix:
  - First upload from PC A; link on PC B and pull.
  - Alternating sessions.
  - Offline play, then reconnect.
  - Play on both PCs without syncing, which should produce a conflict.
  - Kill Playnite mid-game, which should trigger recovery.
  - Revoked token, which should prompt a new sign-in.
  - A game with several save roots.
  - Different Windows user names on the two PCs.

**Status (2026-11-28): the package is done, the two-PC test passed, and every step of `notes/phase3-testing.md` passed in Playnite** (settings, set-up, play, menu actions, offline, Playnite closed mid-game, conflicts, second PC, stop syncing). Offline play was re-checked with 0.1.2: launch and quit now give up in a few seconds instead of about a minute. Both PCs run 0.1.2. A desktop and a laptop, the laptop running the installed `.pext`, alternated on the same game through Drive up to revision 8. Details are in `notes/phase3-testing.md`, step 8. Fixed along the way in 0.1.1: unreadable black text in the set-up window on dark themes.
- `scripts\pack.ps1` checks that `google-client.json` is present, finds Playnite's `Toolbox.exe`, builds in Release, and stages only what the plugin needs (no `Playnite.SDK.dll`, no Newtonsoft). It refuses to pack if the DLL versions and `extension.yaml` disagree, then packs `artifacts\SaveSync_<id>_0_1_0.pext` (9 files, about 140 KB).
- One version for all projects, in `Directory.Build.props`.
- The README has install steps (drag the `.pext` onto Playnite, sign in with the same Google account on every PC), troubleshooting (unverified-app screen, 7-day sign-ins while in Testing, logs, getting old versions back by hand), and how to pack.
- Already covered in Phase 3 testing: the first upload, the other-PC warning, a download with backup, and both conflict dialogs, with a pretend second PC. Still open from the matrix: the real second PC, alternating sessions, offline play, killing Playnite mid-game, a revoked token, several save roots, and different Windows user names.
- **Google app published (2026-11-28):** the *Branding* is finished and the Google Cloud app is **In production** (section 6, step 6), so new sign-ins no longer expire after 7 days. Still to decide: where to publish releases (e.g. GitHub Releases).
- **Sign-in prompts (0.1.3, 2026-11-28):** when Syncer isn't signed in, or Google ends the sign-in (`invalid_grant`, which also deletes the stored token), it offers **Sign in now**: at launch (then it syncs and starts the game), after quitting (then it uploads), in *Download saves…* and the set-up window, and as a red notification at startup. Tested in Playnite on the desktop after signing out: the launch, quit and startup cases all worked. The expired or revoked case is covered by unit tests (`GoogleAuthTests`).
- **Faster syncs (0.1.4, 2026-11-28):** Syncer first got timing logs. `extensions.log` has one debug line per Google request (name, status, time, new connection or not) and one line per sync with each step's time. They showed the wait was Google requests sent one after another, each about 0.3–0.8 s and about 1.5 s to create or replace a file. Changes:
  - **Launch:** this PC's "playing now" marker is written after the game starts. The cloud state and the other PCs' markers are read at the same time. The IDs a sync needs (game folder, `state.json`, `sessions`, `snapshots`) are looked up when Playnite starts and after signing in; IDs seen in a folder listing are kept apart from the cache, so a deleted folder still drops out of the next listing.
  - **Quit:** deleting old versions and removing the marker run after the upload dialog closes.
  - **Ordering:** a game's background writes run in order (`BackgroundWrites`), so a quick relaunch keeps its new marker. The next quit sync waits for them (up to 30 s), and closing Playnite waits up to 5 s.
  - **Measured on the desktop with Meikei no Lupercalia:** clicking Play to the game starting went from 4.3 s to 1.1 s (Syncer's part from 4.0 s to 0.75 s). Closing the game to upload done went from 11.5 s to 8.2 s (the dialog from 7.5 s to 4.2 s). What's left is the `state.json` download at launch; at quit, the 3 s settle delay, the upload, the safety re-check and writing `state.json`.
  - Cloud formats are unchanged, so 0.1.4 works alongside 0.1.2 and 0.1.3. The laptop still needs the 0.1.4 `.pext`.
- **Releases (0.1.4, 2026-11-28):** releases are built on GitHub by `.github/workflows/release.yml`, not on a PC.
  - Pushing a tag `vX.Y.Z` runs a Windows job. It checks that the tag matches both version files, that the commit is on `main`, and that `notes/releases/X.Y.Z.md` exists. It then writes `google-client.json` from the repository secret `GOOGLE_CLIENT_JSON`, runs both test suites, and packs.
  - A second job, with write access but no secret, **publishes** the release with the notes, the `.pext` and its SHA-256, and marks it as the latest. It's public as soon as the workflow finishes. Nothing is published if a check or test fails.
  - Running the workflow by hand is a dry run: the `.pext` is kept on the run page for 14 days, and no release is made.
  - `scripts/pack.ps1` no longer needs Playnite's Toolbox. A `.pext` is a zip of the plugin files, so the script zips them into `artifacts\Syncer-<version>.pext` and writes a `.sha256` beside it.
  - Release builds are reproducible (`ContinuousIntegrationBuild` in `Directory.Build.props`). Source paths, including the PDBs' Source Link map, become `/_/…`, so the build machine's paths and Windows user name stay out of the package. The pack script refuses a package that contains either.
  - The OAuth client ships only inside the released `.pext`. It stays out of git: forks must bring their own client, and git history keeps nothing.

### Phase 5: Later
- Path suggestions from the Ludusavi manifest (PCGamingWiki data).
- A nicer snapshot browser and restore UI.
- Optionally, a periodic upload while a game is running.

## 6. One-time Google Cloud setup (done by the user; needed before Phase 0's Drive check)

Status: all steps done on 2026-11-28 (project `avid-renderer-354814`). The app is **In production**. Brand verification, which is optional and shows the name "Syncer" and the logo on Google's sign-in screen, is waiting for a retry: see step 6.

1. Go to console.cloud.google.com and create a project.
2. Under *APIs & Services → Library*, enable the **Google Drive API**.
3. In **Google Auth Platform** (formerly *OAuth consent screen*): set user type to External, add your Google account(s) as test users, and under *Data Access* add **only** `.../auth/drive.file`. A restricted scope such as full `.../auth/drive` would force a paid security review before publishing.
4. Under *Clients*, create a client of type **Desktop app** and click **Download JSON** in the creation dialog. The secret may not be shown again later.
5. Save the file as `google-client.json` in the repo root. It's git-ignored, and the build copies it next to `SaveSync.dll`.
6. **Before other people use the plugin:** finish *Branding* (home page, privacy policy, authorized domain) and **publish the app** ("In production"). While it's in Testing, only listed test users can sign in and refresh tokens expire every 7 days. What was done on 2026-11-28:
   - **Branding links:** home page, privacy policy and terms of service are on GitHub Pages, from this repo's `docs/` folder: `https://zahichemaly.github.io/playnite-syncer/` plus `privacy.html` and `terms.html`. The authorized domain is `zahichemaly.github.io`.
   - **Published:** with only `drive.file`, Google's Verification Center confirms data-access verification isn't required. Sign-ins made after publishing don't expire after 7 days. Each PC had to sign in once more, since sign-ins from the Testing period keep their 7-day limit.
   - **Brand verification:** it's optional, and it's triggered because a logo was uploaded. Google Search Console verified ownership of `https://zahichemaly.github.io/` with a URL-prefix property and the HTML file `google587f908eff544c1f.html`, which lives in the separate `zahichemaly.github.io` repository and **must stay there**. The first branding check failed ("home page … is not registered to you") because it ran before Google had caught up with the ownership. Retry after 24 hours: *Branding → ⓘ → View issues → I have fixed the issues → Proceed*. Until it's approved, the sign-in screen shows the site address instead of the name and logo.

## 7. Defaults chosen (change any of them)

- Sync is opt-in per game. Only configured games sync.
- When the only change is in the cloud, the download happens without asking. Conflicts always ask.
- Snapshots kept in Drive: 10. Local safety backups: 5. Settle delay after exit: 3 seconds.
- If Drive can't be reached at launch, ask *Play offline / Cancel*. Never block silently.
