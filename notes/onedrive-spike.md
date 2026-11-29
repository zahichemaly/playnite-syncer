# OneDrive spike: results

**Run on 2026-11-29.** The question: can Syncer keep saves in OneDrive's App folder through Microsoft Graph, on Playnite's runtime, with a browser sign-in and no client secret?

**Verdict: yes, and OneDrive fits Syncer better than Google Drive or MEGA in two ways.** A file can be replaced in place, and the replace can be made conditional. The weakness is latency: from this PC each Graph request takes about 0.5–1.5 s, so a small sync takes longer than on Drive or MEGA.

## Setup

- **Program:** [`spikes/OneDriveSpike`](../spikes/OneDriveSpike/Program.cs), a throwaway console program. It isn't part of `SaveSync.slnx`, the tests or the package.
- **Runtime:** .NET Framework 4.6.2, Newtonsoft.Json 10.0.3 and `HttpClient`. No Microsoft SDK: Graph is plain REST, like Google Drive.
- **App registration:** "Syncer" in the developer's Entra directory, client ID `5227d84c-8f75-4f7b-8969-a89fd33ac857` (not a secret). Personal accounts only, platform "Mobile and desktop applications" with redirect `http://localhost`, public client flows on. Delegated permissions `Files.ReadWrite.AppFolder`, `offline_access`, `User.Read`.
- **Account:** a personal Microsoft account whose OneDrive had never been used (0 KB of 5 GB).
- **Two PCs:** two `HttpClient`s with their own connections.
- **Logs:** each request's method, path, status, time and size. No tokens, codes or file contents. The log is in `%LOCALAPPDATA%\SyncerOneDriveSpike\spike.log`.

## Results

| Question | Result |
|---|---|
| Sign-in | Authorization code + PKCE against `login.microsoftonline.com/consumers`, with a loopback redirect `http://localhost:<random port>`: **accepted**, although only `http://localhost` is registered. The browser came back in 38 s (a person signing in). Granted scopes: `Files.ReadWrite.AppFolder User.Read`, plus a refresh token for `offline_access`. |
| Tokens | Access tokens last an hour. **Every refresh returns a new refresh token** (seen on all 6 refreshes), so the stored one must be replaced each time. Refreshing took 0.45–0.77 s. Microsoft has no revoke call for personal accounts: signing out deletes the token, and the user can remove the app at account.live.com/consent/Manage. |
| A brand-new OneDrive | The very first Graph call answered **503 `serviceNotAvailable` / `itemDisabledDueToPendingProvisioning`** ("User is pending provisioning") after 21 s. The same call worked 30 s later. |
| The App folder | `GET /me/drive/special/approot` created **`Apps/Syncer`** on first use. Syncer sees nothing outside it. |
| Writing by path | `PUT approot:/<path>:/content` **creates the missing folders** on the way (201). No "find or create folder" step, and no duplicate folders when two PCs race. |
| Does another PC see a write at once? | **Yes**: new files, replaced contents, listings and deletes, on the very next request. |
| Replacing a file | `PUT` on an existing path answers 200 and **keeps the item ID**. The eTag counts up: `"{GUID},1"`, `,2`, `,3`. |
| Conditional replace | `If-Match` with an **old eTag → 412**; with the current one → 200. So the state can be written only if nobody changed it since it was read. `If-Match: *` did **not** stop creating a file that didn't exist (201). |
| Deleting | 204, and **404 the second time** (treat as done). `POST /items/{id}/permanentDelete` **works on personal OneDrive** (204), so replaced snapshots needn't fill the recycle bin. |
| Unicode names | Round-trip correctly. |
| Throttling | **None** in 82 requests. |
| Request latency | **About 0.5–1.5 s per request**, up to 3 s for the first ones. This dominates small syncs. |
| Upload speed | Simple `PUT`: 1 MB in 3.1 s, 5 MB in 3.9–5.2 s (about 1–1.3 MB/s). Upload session (3.2 MB chunks): 25 MB in 18.5 s (1.35 MB/s), chunks 1.1–4.6 s each. This line can do 8.2 MB/s up. |
| Download speed | 5 MB in 2.1–4.7 s (1–2.4 MB/s), 25 MB in 3.2 s (**7.9 MB/s**). Two 5 MB downloads at once: 4.2 MB/s together. Downloads go through a redirect to a storage URL that needs no token. |

### Simulated syncs

These used a 300 KB save and two PCs taking turns, with the requests a straightforward store would make:

| Sync | Time | Requests |
|---|---|---|
| Launch (state metadata, state contents, the "playing now" listing) | 1.9–2.9 s | 3 |
| Quit (read the state, upload the snapshot, re-check, write the state with `If-Match`) | 4.8–7.5 s | 5 |

For comparison: Google Drive 0.75–0.9 s to launch and 4.0 s to quit; MEGA 0.44 s and 2.2 s.

## What the OneDrive adapter needs

1. **Plain paths and in-place replacement.** `<folder>/<SyncId>/game.json`, `state.json`, `snapshots/`, `sessions/` under `Apps/Syncer`, the same layout as Google Drive and the shared folder. No numbered files (MEGA) and no ID cache (Google Drive).
2. **Write the state with `If-Match`.** Remember the eTag the last state read returned and send it with the write. A 412 means another PC uploaded since: report it as "the cloud changed", the same as the engine's own re-check. This closes the gap between the re-check and the write that Drive and MEGA leave open.
3. **Fewer requests per sync.** Latency, not bandwidth, is the cost:
   - Launch: read the state and list the markers **at the same time** (about 1–1.4 s instead of 2–3 s).
   - Read the state in one request if the content download returns its eTag; otherwise metadata (with `$select`) plus content. To check in the adapter.
   - Keep one `HttpClient` so connections are reused.
4. **Big snapshots through upload sessions** above about 4 MB, in chunks that are a multiple of 320 KiB (5 MiB is a good size), without the `Authorization` header on chunk uploads. Report progress per chunk.
5. **Delete replaced snapshots for good** with `permanentDelete`, so they don't fill the recycle bin, which counts against the 5 GB.
6. **Retry a 503 "pending provisioning"** for a short while on a new OneDrive, and say "OneDrive is being set up for this account" if it lasts.
7. **Store the new refresh token after every refresh**, encrypted for the Windows account like Google's.
8. **Map errors:** 401/`invalid_grant` means "sign in again", 507 means storage full, 429/503 mean wait (use `Retry-After`).

## Still open

- Whether a content download returns the eTag, which would save a request per state read.
- Work and school accounts: the registration is "Personal accounts only", so they can't sign in.
- Behaviour over long runs: a 90-day refresh token that's replaced on every use should never expire for an active user. Not observable in a spike.

## Left behind

- **OneDrive:** an empty `Apps/Syncer` folder, and the spike's two test folders (about 60 MB) in the **recycle bin**.
- **This PC:** the token was deleted (`logout`). `%LOCALAPPDATA%\SyncerOneDriveSpike\spike.log` holds the request log, with no tokens or contents.

## Running it again

```powershell
dotnet build spikes/OneDriveSpike/OneDriveSpike.csproj
```

Then run `spikes\OneDriveSpike\bin\Debug\net462\OneDriveSpike.exe` with `login` (opens the browser), `probe`, `speed` or `logout`.
