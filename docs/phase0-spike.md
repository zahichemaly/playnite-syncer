# Phase 0 spike: test steps

The Phase 0 build is a throwaway probe. It doesn't sync anything. It answers the four open questions from [PLAN.md](../PLAN.md):

| # | Question | How the probe answers it |
|---|---|---|
| 1 | Does a plugin built with only the .NET SDK load in Playnite? | It shows up under *Extensions → Save Sync (Phase 0)* |
| 2 | Does a long `OnGameStarting` handler delay the launch, and does `CancelStartup` stop it? | A dialog at every launch: delay 10 s / cancel / launch now |
| 3 | When does `OnGameStopped` fire, and do progress dialogs work there? | It logs the time and shows a 3-second "Simulating save upload" dialog |
| 4 | Can a second sign-in (or PC) see files the first one created with the `drive.file` scope? | Main-menu actions: upload a probe file, list and read probe files |

Every event is logged with millisecond timestamps and the thread it ran on, to:

`%APPDATA%\Playnite\ExtensionsData\809b45c2-c7c2-4b23-8b7f-12302106fcda\phase0.log`

You can open it from *Extensions → Save Sync (Phase 0) → Open the Phase 0 log*. When you're done, tell Claude, which reads the log directly.

---

## A. Load the plugin (this PC)

1. Build it if needed: `dotnet build SaveSync.slnx` from the repo root.
2. In Playnite, open the main menu (☰) → **Settings** → **For developers**.
3. Under **External extensions**, add this folder and save:
   `C:\Users\ZC-PC\Documents\Repos\playnite-sync\src\SaveSync\bin\Debug\net462`
4. **Restart Playnite.** Plugins only load at startup.
5. Check: the main menu has **Extensions → Save Sync (Phase 0)**.

After a rebuild, restart Playnite to pick up the new DLL. Playnite locks the DLL while it runs, so close Playnite before you rebuild.

## B. Launch and exit (questions 2 and 3)

Use an installed game that starts quickly, ideally a Steam game. Each launch shows the probe dialog.

1. Choose **Delay 10 s, then launch** and let the countdown finish.
   *Expected:* the game starts only after the progress dialog closes.
2. Choose **Delay 10 s, then launch**, then press **Cancel** in the progress dialog.
   *Expected:* the game doesn't start.
3. Choose **Cancel the launch**.
   *Expected:* the game doesn't start.
4. Choose **Launch now**. Play for about a minute and quit the game normally.
   *Expected:* a 3-second "Simulating save upload…" dialog appears right after the game closes.
5. *Optional:* if you own a game that starts through a separate launcher (Ubisoft Connect, EA app, Battle.net…), repeat step 4 with it. Note whether the upload dialog appears while the game is still running. That would mean `OnGameStopped` fires too early for that game.

You can turn either probe off in the plugin settings: main menu → **Add-ons…** → **Extensions settings** → **Generic** → **Save Sync**.

## C. Google Cloud setup (once, before step D)

Follow section 6 of [PLAN.md](../PLAN.md). In short:

1. Create a Google Cloud project and enable the **Google Drive API**.
2. On the OAuth consent screen, choose External, add the `.../auth/drive.file` scope, and add your Google account as a test user.
3. Create an OAuth client ID of type **Desktop app**.
4. Publish the app (**In production**). Otherwise the sign-in expires after 7 days. That's fine for this spike, but not for real use.
5. Paste the client ID and secret into the **Save Sync** settings page (path in step B) and save.

## D. Google sign-in and Drive visibility (question 4)

All of these are under **Extensions → Save Sync (Phase 0)**.

1. **Sign in to Google…** A browser tab opens. Approve the access; a "Google hasn't verified this app" screen may appear first, so continue via *Advanced*.
   *Expected:* a message shows your account and `drive.file` among the granted scopes.
2. **Upload a probe file.**
   *Expected:* drive.google.com shows `PlayniteSaveSync/_phase0/phase0_<PC name>_<time>.txt`.
3. **Sign out (revoke access)**, then **Sign in to Google…** again.
   This new sign-in is what a second PC gets.
4. **List and read probe files.**
   *Expected:* exactly **1** `PlayniteSaveSync` folder, and the file from step 2 is listed with its content.

**On the second PC** (needed before Phase 2; it can wait):

1. Copy the `bin\Debug\net462` folder over and add it as an external extension (step A).
2. Enter the **same** client ID and secret, then sign in.
3. Run **List and read probe files**.
   *Expected:* it shows the first PC's file and "Files from other PCs … : 1".
4. Run **Upload a probe file** on the second PC, then run **List** on the first PC.
   *Expected:* the first PC sees the second PC's file.

---

## Results

| Check | Expected | Result |
|---|---|---|
| A. Plugin loads | Menu appears | ✅ 2026-11-28 02:25. Playnite logged "Loaded plugin: Save Sync, version 0.0.1". `OnApplicationStarted` ran on the UI thread (T1, STA) |
| B1. Delay holds the launch | `OnGameStarted` ≥ 10 000 ms after `OnGameStarting` | ✅ in effect, though the 10-second dialog itself wasn't run. In the B3 run the probe dialog kept the handler busy for 9.4 s and the game didn't start. In the B4 run Playnite started the game process (02:27:45.250) in the same millisecond the handler returned |
| B2. Cancel in the progress dialog | `CancelStartup=True`, `OnGameStartupCancelled` logged, no `OnGameStarted` | ⏳ not run yet |
| B3. Direct cancel | Same as B2 | ✅ `CancelStartup=True`. Playnite logged "Game startup cancelled by an extension", `OnGameStartupCancelled` fired, and no process started |
| B4. Exit dialog | `OnGameStopped` logged right after the game closed; progress returned `Canceled=False` | ✅ Playnite logged the stop at 02:27:53.785 and `OnGameStopped` ran 1.0 s later (`ElapsedSeconds=8`, `ManuallyStopped=False`). The 3-second progress dialog returned `Canceled=False` with no error |
| B5. Launcher game (optional) | `OnGameStopped` doesn't fire while the game still runs | ⏳ not run |
| Thread of `OnGameStarting` / `OnGameStopped` | Recorded from the log (UI or background) | **UI thread** (T1, STA) for `OnGameStarting`, `OnGameStarted`, `OnGameStartupCancelled` and `OnGameStopped`. `ActivateGlobalProgress` runs its action on a background thread (T7, MTA) and returns on the UI thread. So all network work must go inside `ActivateGlobalProgress`, never directly in a handler |
| D1. Sign-in | Account and `drive.file` scope shown | |
| D2. Upload | File visible in Drive | |
| D3–D4. Fresh sign-in sees the earlier file | 1 root folder, file listed and read | |
| Second PC | Each PC sees the other's file | |

### Notes from the runs

- The test game was a custom (manually added) game, Meikei no Lupercalia. It has `PluginId` = all zeros and `GameId` = a random GUID (`fbf6e2f9…`). This confirms that custom games can't get an automatic sync ID: they go through the manual "link" step, as planned in PLAN.md §4.4.