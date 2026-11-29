# Dropbox spike: results

**Run on 2026-11-29.** The question: can Syncer keep saves in its Dropbox App folder through the Dropbox HTTP API, on Playnite's runtime, with a browser sign-in and no secret?

**Verdict: yes, and Dropbox is the best fit so far.** Everything OneDrive does well, Dropbox does too: paths, in-place replacement, conditional writes. On top of that, a file's contents and its revision come back in one request, a "create only" write exists, deleted files stop counting against storage at once, and transfers were the fastest of the four services.

## Setup

- **Program:** a throwaway console program (DropboxSpike), not kept in the repository.
- **Runtime:** .NET Framework 4.6.2, Newtonsoft.Json 10.0.3 and `HttpClient`. No Dropbox SDK: the API is plain HTTP.
- **App registration:** "Syncer for Playnite" in the Dropbox App Console. App key `fl5m81jwipovk5u` (not a secret; the app secret is never used). Scoped access, App folder (`Apps/Syncer for Playnite`: both "Syncer" as the app name and as the folder name were taken). Redirect URIs `http://localhost:53682`, `:53683`, `:53684`; public clients allowed. Scopes `account_info.read`, `files.metadata.read`, `files.content.read`, `files.content.write`. In development, with additional users enabled (up to 500).
- **Account:** a free Dropbox account, 2 GB, empty.
- **Two PCs:** two `HttpClient`s with their own connections.
- **Logs:** each request's route, path, status, time and size. No tokens, codes or file contents. The log is in `%LOCALAPPDATA%\SyncerDropboxSpike\spike.log`.

## Results

| Question | Result |
|---|---|
| Sign-in | Authorization code + PKCE with `token_access_type=offline`, no secret, redirect `http://localhost:53682` (the first free one of the three registered ports: Dropbox matches the port exactly). The token exchange took about 3 s. |
| A new app's user limit | Until **Enable additional users** was clicked, only the owner's account could link the app; any other account got "This app has reached its user limit". |
| Tokens | Access tokens last **4 hours** (14,400 s). Refreshing (0.4–0.5 s) returns **no new refresh token**: the one from the sign-in stays valid until it's revoked. |
| Writing by path | Uploading to `/folder/game/state.json` **creates the missing folders**. |
| Does another PC see a write at once? | **Yes**: new files, replaced contents, listings and deletes, on the very next request. |
| Replacing a file | `mode: overwrite` keeps the file's **ID**; its `rev` changes. |
| Conditional replace | `mode: update` with an **old rev → 409 `path/conflict/file/`**; with the current rev → 200. With the current rev and identical contents: 200, rev unchanged. |
| Create only | `mode: add` (no autorename) on an existing file → **409 `path/conflict/file/`**; on a new file → 200. So even the very first state write can refuse to overwrite another PC's. |
| Reading the state | `files/download` returns the contents and, in the `Dropbox-API-Result` header, the **rev**: one request gives both what to decide on and what to send back for the conditional write. |
| Deleting | `files/delete_v2` → 200; again → 409 `path_lookup/not_found/`. A missing file downloads as 409 `path/not_found/`; a missing folder lists as 409 `path/not_found/`. |
| Storage after deleting | 26.0 MB used with a 25 MB file, **1.0 MB three seconds after deleting it**: deleted files don't count against the storage, so there's no need for a permanent delete (which Dropbox only offers to teams). |
| Unicode names | Round-trip correctly, with non-ASCII escaped as `\uXXXX` in the `Dropbox-API-Arg` header. |
| Throttling | **None** in 63 requests. |
| Request latency | Listings about 0.3 s, downloads 0.5–0.9 s, uploads 0.8–1.6 s from this PC. |
| Upload speed | One request: 1 MB in 1.3 s, 5 MB in 2.7–3.4 s (1.5–1.9 MB/s). Upload session in 8 MiB chunks: **25 MB in 5.6 s (4.4 MB/s)**. |
| Download speed | 5 MB in 0.9–1.3 s (4–5.7 MB/s); 25 MB in 2.2 s (**11.3 MB/s**). Two 5 MB downloads at once: 8.75 MB/s together. |

### Simulated syncs

A 300 KB save, two PCs taking turns:

| Sync | Time | Requests |
|---|---|---|
| Launch (download the state with its rev, list the markers, at the same time) | 0.62–0.81 s | 2 |
| Quit (download the state, upload the snapshot, re-check, write the state with `update`) | 3.1–4.2 s | 4 |

For comparison: Google Drive 0.75–0.9 s and 4.0 s; OneDrive 1.2–2.0 s and 5.4 s in Playnite; MEGA 0.44 s and 2.2 s.

## What the Dropbox adapter needs

1. **The same paths as Google Drive and OneDrive,** under `PlayniteSaveSync/` in the app folder. Dropbox paths are case-insensitive; compare `path_lower`.
2. **The state with its rev in one request** (`files/download`, rev from `Dropbox-API-Result`), remembered per game. Write it with `mode: update` and that rev; a 409 `path/conflict` becomes `CloudStateChangedException`. If no state was seen, write with `mode: add`, so a first write can't overwrite another PC's either.
3. **Uploads over a few MB through upload sessions** in chunks that are a multiple of 4 MiB (8 MiB worked well), reporting progress per chunk; smaller files in one request.
4. **Sign-in on the first free registered port** (53682, 53683, 53684). If all three are busy, say so; Dropbox can also show a code to paste, which could be a fallback.
5. **One stored refresh token**; it isn't replaced on refresh. Access tokens can be kept for their 4 hours.
6. **Map errors:** 401 or `invalid_grant` means "sign in again"; `path/not_found` and `path_lookup/not_found` mean "not there" (fine for reads and deletes); `insufficient_space` means storage full; 429 means wait (`Retry-After`).
7. **The README and privacy page:** Syncer only sees `Apps/Syncer for Playnite`. Signing out can also revoke the token at Dropbox (`auth/token/revoke`), unlike Microsoft.

## Still open

- How a refresh token that was revoked (the user removed the app at dropbox.com/account/connected_apps) is reported: the docs don't say; expected `invalid_grant`.
- The production review, needed once 50 users have linked the app.

## Left behind

- **Dropbox:** the app folder `Apps/Syncer for Playnite`, now empty (the test folders were deleted, and deleted files don't count against the storage).
- **This PC:** the token was deleted (`logout`). `%LOCALAPPDATA%\SyncerDropboxSpike\spike.log` holds the request log, with no tokens or contents.
