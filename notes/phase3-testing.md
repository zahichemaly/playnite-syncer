# Phase 3: testing the plugin in Playnite

Phase 3 connects the sync engine to Playnite. Everything below happens in Playnite with a real game. Syncer writes what it does to Playnite's `extensions.log` (lines like `before launch → Downloaded`), so Claude can check each step afterwards.

Pick a game whose save folder you know, ideally one with **local** saves (not cloud-only like most online games). If you're unsure where a game saves, [PCGamingWiki](https://www.pcgamingwiki.com) lists it under "Save game data location".

## 1. Settings

Open the main menu → **Add-ons…** → **Extensions settings** → **Generic** → **Syncer**. You can also use **Extensions → Syncer → Settings…**.

- [ ] It says **Signed in as** your account, and **Google client: loaded from google-client.json**.
- [ ] The options show: Google Drive folder, this PC's name, versions to keep, local backups, wait after closing.

## 2. Set up a game

Right-click the game → **Syncer → Set up save sync…**

- [ ] The sync ID is filled in. For a Steam game it's `steam-<app id>`; for a game you added yourself, it's `custom-<name>`.
- [ ] **Add folder…**: pick the save folder. The path turns into a placeholder form, e.g. `%APPDATA%\…` or `{InstallDir}\…`.
- [ ] **Check files** lists the save files and their total size.
- [ ] **Save** closes the window. In Google Drive, `PlayniteSaveSync/<sync ID>/game.json` appears.
- [ ] Right-click the game again. The Syncer menu now shows: Upload saves now, Download saves…, Change save folders…, Open local backups, Stop syncing.

## 3. Play

- [ ] Launch the game. A short "getting the latest saves" progress appears, then the game starts.
- [ ] Play, save in-game, quit. After about 3 s an "uploading the saves" progress appears.
- [ ] In Google Drive, `PlayniteSaveSync/<sync ID>/` now has `state.json` and `snapshots/r000001_….zip`.
- [ ] Launch again without playing elsewhere. It starts right away: nothing to download.

## 4. Menu actions

- [ ] **Upload saves now**: "Nothing to upload: Google Drive already has these saves."
- [ ] **Download saves from Google Drive…**: asks first, then "This PC already has the latest saves."
- [ ] **Open local backups**: opens the game's backup folder. It's empty until saves are replaced.

## 5. Offline

- [ ] Turn off the internet (or Wi-Fi) and launch the game. You get "couldn't check Google Drive … Play without syncing?". Choose **Play without syncing**.
- [ ] Save in-game and quit. You get a red notification: "the latest saves … aren't in Google Drive yet".
- [ ] Turn the internet back on and click the notification. The upload runs and the notification goes away.

## 6. Playnite closed mid-game

- [ ] Launch the game. While it runs, close Playnite from Task Manager (**End task** on Playnite).
- [ ] Save in-game, quit the game, and start Playnite again. The same red notification appears ("Playnite closed before they were uploaded"). Click it to upload.

## 7. Conflicts (needs a second PC)

Conflicts happen when two PCs change the saves. Do this when the second PC is set up, or ask Claude to play the second PC: it can upload a changed version of the game's saves as "TEST-PC".

- [ ] Launch the game after the other PC uploaded, while this PC also has unsynced changes. A dialog explains both sides and offers **Use the Google Drive saves / Keep this PC's saves / Cancel launch**.
- [ ] Whichever you choose, the replaced saves land in **Open local backups** (or in Google Drive's history).

## 8. Second PC

1. Copy `artifacts\SaveSync_809b45c2-c7c2-4b23-8b7f-12302106fcda_0_1_0.pext` to the second PC, for example on a USB stick or through Google Drive. It's built by `scripts\pack.ps1`.
2. On the second PC, drag it onto Playnite (or double-click it), confirm, and restart Playnite.
3. Go to **Extensions → Syncer → Settings…** and sign in with **the same Google account** as on the first PC.
4. Then check:
   - [ ] **A Steam game set up on the first PC:** just launch it. Syncer offers "Google Drive has saves for … Sync this game on this PC too?" Choose **Sync it**, and the saves are downloaded before the game starts.
   - [ ] **A game you added yourself:** right-click → **Set up save sync…** → **Pick from Google Drive…** → choose it → **Save**.
   - [ ] **Alternate:** play on one PC, quit, play on the other. Each launch gets the other PC's progress.

## 9. Stop syncing

- [ ] **Stop syncing this game…** → the menu goes back to "Set up save sync…". Nothing is deleted, locally or in Drive.

---

## Results

| Step | Result |
|---|---|
| 1. Settings | Not in the logs (the settings page doesn't log) |
| 2. Set up a game | ✅ 2026-11-28 13:21, Meikei no Lupercalia. The picked folder became `{InstallDir}\savedata`, the sync ID was set to `meikei-no-lupercalia`, and `game.json` is in Drive |
| 3. Play | ✅ The launch check took 3.9 s (nothing in the cloud yet, first Drive call since startup). The exit upload finished 11 s after the game closed, including the 3 s wait. Drive has revision 1: 55 files, 4.1 MB, zipped to 2.5 MB, matching the local folder exactly. `snapshotRef` is recorded, no session marker is left, and the local state says synced with nothing pending |
| 4. Menu actions | ✅ 2026-11-28, 0.1.1, confirmed by you. *Upload saves now* logged `NoChanges` ("Nothing to upload"); *Download saves…* and *Open local backups* behaved as described |
| 5. Offline | ✅ works, but slow. 2026-11-28, 0.1.1. The launch while offline gave `PlayingOffline`, and the game started. Quitting gave `CloudUnavailable`, with the notification shown. Back online, clicking the notification gave **Uploaded (revision 10)** at 14:50: 59 files, 4,418,494 bytes, matching the local folder exactly, with no "playing now" marker left and nothing pending. **Problem:** each offline attempt sat in the progress dialog for about a minute (exit: 14:35:23 → 14:36:29; launch: 79 s including your answer), because network failures were retried with the same long backoff as Google's rate limits. **Re-checked with 0.1.2 at 15:52:** the launch ended in 2.1 s (*Cancel launch*) and 2.5 s (*Play without syncing*), both including your click on the dialog. The quit gave up 3.0 s after the game closed, which is just the settle delay. Before the fix these took about 79 s and 66 s |
| 6. Playnite closed mid-game | ✅ 2026-11-28, 0.1.1. Launched at 14:26 (`UpToDate`), Playnite was ended from Task Manager, and an in-game save was made at 14:28:56. Playnite never logged the game stopping. After the restart (14:29:04), clicking the notification gave **Uploaded (revision 9)** at 14:29:21. Revision 9 has 59 files, 4,418,182 bytes, exactly matching the local folder including the save made while Playnite was closed. The "playing now" marker the killed session left in Drive was removed, and the local state says synced, no open session, nothing pending |
| 7. Conflicts | ✅ 2026-11-28, with Claude playing a pretend second PC ("TEST-PC") against the real Drive, adding a `SaveSync-TEST-PC.txt` to the saves. (1) Launch while TEST-PC was "playing": the **warning** appeared, then TEST-PC's revision 2 was **downloaded without asking**, and the old saves were backed up (`…_before-download.zip`). (2) TEST-PC uploaded revision 3 while you played. On quit, the **exit conflict** dialog showed both sides (56 files, TEST-PC, 1:29 PM vs 57 files on this PC), and *Decide later* gave **Deferred**. (3) The next launch showed the **launch conflict**; *Keep this PC's saves* gave **KeptLocal**, and the quit **uploaded revision 4**. Afterwards: synced to revision 4, nothing pending, nobody playing. TEST-PC then removed its test file (revision 5), which the next launch here downloads |
| 8. Second PC | ✅ 2026-11-28 with the real second PC, **ZC-LT** (a laptop), running Syncer installed from the `.pext`. It signed in with the same Google account and linked the game with *Pick from Google Drive…*; it named its setup "Rupekari", and the sync ID and path were the same. It downloaded this PC's saves, and the PCs then alternated: revision 6 (ZC-LT), 7 (ZC-LT), 8 (ZC-PC, built on 7). Afterwards: both PCs synced, nothing pending, nobody playing, 8 versions kept. The download also removed TEST-PC's leftover file from this PC's save folder, so deleting files the cloud copy doesn't have works |
| 9. Stop syncing | ✅ 2026-11-28, 0.1.2. After *Stop syncing this game…* the menu went back to *Set up save sync…*. A launch while unlinked (15:48:25) started in 0.3 s with no Syncer step; the game wrote some save files. Re-linking with *Pick from Google Drive…* (15:48:41–48) asked nothing, because the PC still remembered revision 10. The next launch saw the unsynced changes as this PC's own (`LocalNewer`), and quitting **uploaded revision 11**. Nothing was lost locally or in Drive |

**Found during testing:**
- On the second PC, the set-up window's plain text was black on Playnite's dark theme. Windows created by plugins don't apply the theme's text style by themselves. Fixed in 0.1.1: the window now takes its text color, font and size from the theme.
- Offline, each launch or quit waited about a minute before giving up, because "no answer at all" was retried like a rate limit (5 retries with growing waits). Fixed in 0.1.2:
  - With no answer at all, Syncer retries once after 1 s and then gives up.
  - If Windows reports no network connection, it gives up immediately.
  - Rate limits, Google server errors and uploads cut off midway keep their longer retries.
  - Covered by two new tests. Not yet re-checked offline in Playnite.
