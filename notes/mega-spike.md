# MEGA spike: results

**Run on 2026-11-28.** The question: can Syncer store saves in MEGA through [MegaApiClient](https://github.com/gpailler/MegaApiClient), on Playnite's runtime, fast enough for a launch and quit sync?

**Verdict: yes, with three design changes and one known weakness.** Everything Syncer's store needs works, and a sync of a small save is about as fast as on Google Drive. The weakness is transfer speed. MEGA's storage servers send about 0.4–1 MB/s per connection, and some are much slower, so big saves are slow. The design changes are below.

## Setup

- **Program:** [`spikes/MegaSpike`](../spikes/MegaSpike/Program.cs), a throwaway console program. It isn't part of `SaveSync.slnx`, the tests or the package.
- **Runtime:** .NET Framework 4.6.2 with Newtonsoft.Json **10.0.3**, the version Playnite ships, and MegaApiClient **1.10.5** (September 2025, MIT licence).
- **Account:** a real account with 64 items (36 GB used of 50 GB). Two-factor sign-in isn't turned on for it.
- **Two PCs:** two clients with their own connections stood in for two PCs. Client B always fetched fresh from MEGA.
- **Logs:** every request was logged with its command name, time and response size. Bodies, query strings, the password and the session were not logged. The log is in `%LOCALAPPDATA%\SyncerMegaSpike\spike.log`.
- **This PC's connection,** against Cloudflare's speed test at the same time: 8.2 MB/s up and 33 MB/s down.

## Results

| Question | Result |
|---|---|
| Does it run on Playnite's runtime? | **Yes.** MegaApiClient references Newtonsoft.Json 10.0.0.0, the same assembly identity as Playnite's copy. TLS 1.2 and 1.3 are on by default. *Not yet loaded inside Playnite itself; do that first in the adapter phase.* |
| Sign-in | Email and password, entered in our own window: MEGA has no browser sign-in for other apps. The pre-login and password derivation take 0.66 s and the sign-in 0.19 s. |
| Two-factor sign-in | **Not tested:** the account doesn't use it. The library supports it. The spike handles MEGA's "code needed" error (-26) and adds the code without deriving the password again. Test it with a test account. |
| Does Syncer have to keep the password? | **No.** A sign-in returns a session (session ID and master key), stored here encrypted for the Windows account. Resuming it **makes no request** (≤ 5 ms). |
| Sign-out and ended sessions | Signing out (`sml`) ends the session on MEGA's side in 0.45 s. The old session then gets **`BadSessionId` (-15)** on its first call, and the library doesn't retry it. That's Syncer's "sign in again" signal. Since resuming makes no request, an ended session only shows up at the first real call. |
| Listing | MEGA has no "list one folder" call. One `f` request returns the **whole account**: 64 items = 17.6 KB, in 0.19–0.65 s. `GetNodes(folder)` fetches everything again. At about 0.28 KB per item, 10,000 items would be about 2.8 MB and 100,000 about 28 MB. **That's an estimate; a large account wasn't measured.** |
| Does another PC see a write immediately? | **Yes**, for every new folder, new file and delete, on the very next fetch. There's nothing like Drive's search lag. |
| Replacing `state.json` | MEGA can't overwrite a file. Uploading the new one takes 3 requests and 0.55–0.75 s (one took 3.4 s). Deleting the old one takes 0.15–0.36 s. **In between, other PCs see two `state.json` files.** |
| Can "newest wins" pick between them? | **No.** Creation times only have one-second resolution. r1 and r2 got the same time, and "newest by creation time" picked **r1**, the old one. |
| Unicode names | Round-trip correctly. |
| Throttling | **None** in 243 requests over about 10 minutes. The only retries were timeouts on one slow storage server. |
| Upload speed | **0.06–0.7 MB/s per connection, depending on the storage server MEGA assigns** (this line can do 8.2 MB/s). 300 KB took 0.6–0.7 s, 1 MB took 1.4 s, 5 MB took 8.9–101 s, and 25 MB took 287 s. Sending a file in one request instead of 1 MB per request barely helped. On the slowest server (`gfs270n478`), 1.9 MB requests hit the 30 s timeout twice. Each time the library restarted the whole upload, on a different server. |
| Download speed | **About 1 MB/s per connection** (this line can do 33 MB/s). 25 MB took 26.7 s. Two downloads at once reached 1.8 MB/s together, so parallel connections help. |
| App key | The library's built-in app key (`axhQiYyQ`) worked. Whether MEGA wants Syncer to register its own is still open. |
| Retries | The library's default is 17 attempts with waits growing from 100 ms by 1.5× each time, about **3.3 minutes** before giving up. That's far too long for an offline launch. The spike limited it to 6 attempts. `ApiRequestFailed` also fires for errors that aren't retried, such as -15. |

### Simulated syncs

These used a 300 KB save, the 64-item account, and two PCs taking turns, with the same store calls Syncer's engine makes:

| Sync | Time | Requests |
|---|---|---|
| Launch (read `state.json` and the "playing now" markers) | 0.65–0.75 s | 4 (one fetch could be saved: about 0.45 s and 3 requests) |
| Quit (read, upload the snapshot, re-check, write `state.json`) | 2.3–2.4 s | 13 |
| Deleting the old `state.json` after the quit (can run in the background) | 0.15 s | 1 |

For comparison, Syncer's part of a launch on Google Drive is 0.75 s (0.1.4).

## What the MEGA adapter needs

1. **Put the revision in the state file's name,** for example `state.r000012.json`. Readers take the highest number, writers upload the new file and then delete the older ones. This avoids the creation-time tie, and readers don't have to download both files to choose. Files that are replaced without a revision (`game.json`, the markers) need a sequence number in their names too. `ICloudStore` and the engine don't change.
2. **One fetch per sync, not per store call.** Reuse a tree fetched moments ago, and drop it after every write from this PC. The re-check just before writing `state.json` must always fetch fresh. `PrepareAsync` can only warm the tree up; it goes stale.
3. **Bounded retries and timeouts.** API calls should give up within about 10 s, so offline behaves like Google (a few seconds). Upload timeouts should grow with the request size instead of a flat 30 s.
4. **Delete replaced files permanently.** Otherwise the rubbish bin fills with old versions, and it counts against the user's storage.
5. **Map errors to messages:**
   - -15 (`BadSessionId`) means "sign in again".
   - -17 (`QuotaExceeded`), -16 (blocked) and the transfer quota each get a clear message.
6. **Show transfer progress** in the quit dialog (the library reports it). Uploads of a few MB can take tens of seconds.
7. **Say plainly in the README and the privacy page:**
   - The stored session can open the whole MEGA account, unlike Google's `drive.file`.
   - Every sync lists the whole account, so accounts with many files sync more slowly.

**Possible later:** upload and download chunks in parallel, as MEGA's own apps do. Downloads roughly doubled with two connections. The library doesn't do this, so it would mean forking its transfer code. Only worth it if big saves turn out to matter.

## Still open

- Two-factor sign-in, which needs an account with it turned on.
- Loading MegaApiClient inside Playnite (the first step of the adapter phase).
- The listing cost for an account with tens of thousands of files, which needs a test account filled for it.
- Whether MEGA wants a registered app key.

## Left behind

- **Your MEGA rubbish bin:** the two test folders (`PlayniteSaveSync-spike-…` and `PlayniteSaveSync-speed-…`, about 51 MB) are there; empty it whenever you like.
- **Session:** ended on MEGA's side, and the session file was deleted.
- **This PC:** `%LOCALAPPDATA%\SyncerMegaSpike\spike.log` holds the full request log. It contains no credentials.

## Running it again

```powershell
dotnet build spikes/MegaSpike/MegaSpike.csproj
```

Then run `spikes\MegaSpike\bin\Debug\net462\MegaSpike.exe` with one of these commands:

- `login` signs in. Run it in a terminal; it asks for the email, password and two-factor code.
- `nodes` times the full fetch.
- `probe` runs the store operations.
- `speed` runs the transfer tests.
- `logout` ends the session.
