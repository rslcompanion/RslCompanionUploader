# RslCompanionUploader — Claude Code scope

> **Shared agent docs (imported below, read them first):** the rules every agent follows and the
> maintainer handbook. Gemini and other agents read the same files through `GEMINI.md` / `AGENTS.md`.

@./AGENTS.md
@./docs/HANDBOOK.md

## What this app is

A signed-in Windows (WinForms, .NET 10) companion for **rslcompanion.com** ("RSL Companion
Account Data Extractor"). It authenticates against the site's Firebase project
(`raid-account-manager`), lists the accounts linked to the signed-in user, and sends
Raid: Shadow Legends account data to the RSL Companion API.

The app's job is to read the live Raid process memory via the **private extraction engine** (git
submodule at `extraction/`, repo `RslCompanionExtraction`) and POST what it finds. The payload is
self-identifying (it carries the in-game `accountId`); the server routes by that id. Extraction
runs off the UI thread; engine console output is redirected into the activity log.

There is **one export**:

| Action | Payload | Endpoint | Cost |
| --- | --- | --- | --- |
| **Update user data** | consolidated profile (resources, champions, guardians, the whole artifact vault, relics, gemstones, `clanId` + `clanName`) | `/api/sync/consolidated/raw` | reading the game: ~1 s (0.7–1.2 s measured since 1.50.2); then the server's import |

**There used to be a second one — "Export clan" → `/api/sync/clan/raw` — and it is gone. Do not
bring it back.** It posted the clan record plus a roster of every clanmate's id and display name,
read out of the exporting player's client. RSL Companion stopped ingesting rosters: those people
never installed this app and never agreed to anything, so clan membership is now built from each
member importing their *own* account, and the server endpoint no longer exists. **The engine side
went with it on 2026-09-03**: `ExtractClanAsync`, `ClanExtractor.Extract` and the
`ClanProfile`/`ClanInfo`/`ClanMember` models are deleted, so nothing here can read a roster even
by accident. What the engine still reads is the account's own `clanId` + `clanName`, below.

**The clan's id *and name* both ride on the consolidated payload, and both are free** (schema 14).
The id is two pointers off `UserGameData`; the name is a pointer walk from `AppModel` — see
`ClanExtractor.TryReadClanName` in the engine. **The roster is reachable by that same walk and is
still not emitted.** That is the whole point: the reason was never cost, and now that cost is
measurably zero, the consent reason stands on its own. Don't let a future "but it's cheap now"
reopen it.

**The artifact vault no longer costs a memory scan (1.50.2).** It is not reachable from the account
object, and until 1.50.2 it was found by hunting the game's heap for it: 2–12 s, and not once per game
session as this note used to say — the cached address went stale mid-session, so 14 of 25 exports in
October 2026 paid it again. The engine now reaches it by a pointer walk from `AppModel` in ~10–30 ms,
checked against the live account so a reconnect cannot pair it with a dead one, and the vault phase is
~0.5 s of decoding ~6,000 records. The hunt survives only as the fallback for a build whose AppModel
class is not yet known. The route and its checks are documented in the engine's `CLAUDE.md`. The vault
stays on the consolidated path because it is the account's own data. Gear and accessories are kept
apart in the *payload* (`artifacts[]` / `accessories[]`) rather than in separate uploads, so one call
still snapshots the account while a consumer can load either alone.

**Where an update's time goes is logged, at the detail level.** The engine writes a per-phase timing
summary, and `ExportAccountAsync` ends every update with one "Update timing" line: read, serialize,
upload (gzip + POST + the server's import) and reload accounts. The upload's own diagnostic line says
how long gzip took and how long the server took to answer. Since 1.50.2 the server's import is the
larger share (11–12 s on dev after RaidTools' parallel-write fix), so read that line before assuming a
slow update is the engine's. The first export on a new Raid build can still pay one ~3–4 s class
search (`read-clan`), once: the AppModel class RVA it learns is saved to the local catalog.

## UI: native shell + WebView2 page

The **entire UI is one full-window WebView2 page** ([Forms/AppShell.cs](Forms/AppShell.cs)), styled to
match rslcompanion.com. [Forms/MainForm.cs](Forms/MainForm.cs) is a thin native shell: the title bar
and `AppShell` docked fill, nothing else. `MainForm` stays the backend — it runs the
status poll, extraction and API calls, and **pushes a single view-state** into the shell (signed-in
flag, user, connection status, update banner, accounts, busy + which action is busy, frontend URL,
Actions menu).
The page posts back thirteen actions: `export`, `signIn`, `signOut`, `refresh`, `openUrl`,
`installUpdate`, `logDetail`, `copyLog`, `feedback`, `menu`, `removeAccount`, `window`, `chrome`. There is no uncovered-build bridge action
or banner: covering an uncovered build is triggered automatically from `MainForm`, not from anything
the page posts back.

**The Help menu is drawn by the page and owned by the native items (1.41).** The `MenuStrip` that
used to sit above the page is still built (`BuildMenu`) but hidden. Its `ToolStripMenuItem`s are
the one record of each item's state: `_serverItem.Visible`, `_sessionSecurityItem.Enabled`,
`_autoUpdateItem.Checked`. Every change to one re-pushes the page's copy (`PushHelpMenu`, hooked to
each item's `EnabledChanged`, `AvailableChanged` and `CheckedChanged`). A click in the page posts
`menu` with the item's `Name`, and `MainForm` calls `PerformClick` on it, deferred with `BeginInvoke`
because several items open modal dialogs. **To add a menu item, add a `ToolStripMenuItem` to
`BuildMenu`; the page needs no change.** The strip becomes visible again only when WebView2 fails to
start (`AppShell.WebViewUnavailable`), because that also takes the page's menu. "Open
rslcompanion.com" was dropped with the move: the page's own "Open RSL Companion" button does it.

**It is labelled "Actions", not "Help" (1.46), and drawn as a dropdown trigger** (label + chevron,
"Uploader actions" header) rather than a plain button: most of its rows *do* something (check for
updates, set up this Raid version, session security, server), and "Help" hid them. Every user-facing
path says `Actions → …` / `Actions ▸ …`, including the native strip's fallback (`&Actions`); a message
that names a menu path must name this one. Internal names (`#help`, `PushHelpMenu`, `_helpMenu`) were
left as they were.

**Themes: System, Light, Black, Blue (Actions ▸ Theme).** Every colour on the page is a CSS token
on `:root`; a named theme overrides the tokens under `:root[data-theme=…]`, and System (no attribute)
keeps the Windows light/dark split. The four choices are ordinary native items tagged `"Theme"`, which
`PushHelpMenu` sends as `MenuEntry.Group` and the page draws as one row of chips. The choice persists as
`theme` in `settings.json` and is baked into the markup before the first navigation, so the page never
flashes the system colours first. New colours go in as tokens, never as literals, or a theme misses them.

**There is no native title bar (1.62); the page's top bar is the caption.** `MainForm.WndProc` cuts
only the caption out of the non-client area in `WM_NCCALCSIZE`, so the frame stays: side/bottom resize,
Aero Snap, Windows 11's rounded corners and shadow all still work. The top bar is `app-region: drag`
(WebView2's `IsNonClientRegionSupportEnabled`), which gives drag-to-move, double-click maximize and the
right-click system menu for free; every button and the dropdown menus opt out with `no-drag`. The page
draws minimize / maximize / close and posts `window` with the op; `SetMaximized` swaps the middle icon.
The top edge has no frame left, so a 4 px client strip above the page answers `HTTOP` (corners
`HTTOPLEFT`/`HTTOPRIGHT`), painted in the top bar's colour, which the page reports through `chrome`
whenever a theme applies. **Read maximized state with `IsZoomed` inside `WndProc`, never
`WindowState`**: WinForms updates it on `WM_SIZE`, after `WM_NCCALCSIZE`, so mid-restore it still says
Maximized and the maximized inset (the frame width) stuck to the restored window as a 13 px band. The
native caption returns while `SignInPanel` covers the page and for good when WebView2 fails to start,
because in both cases nothing else would offer close or move. `Form.Text` is still set: the taskbar
and Alt+Tab show it, so the version and the DEV label stay there, and the page shows the version beside
the brand. Lost: the snap-layouts flyout on hovering maximize (Win+Z still opens it).

**The installer brings the WebView2 runtime when a machine lacks it (1.41).** CI downloads
Microsoft's Evergreen bootstrapper into `installer/redist/` and refuses it unless Microsoft signed it.
`setup.iss` extracts and runs it (`/silent /install`, per-user, no elevation) only when `NeedsWebView2`
finds no runtime at the three documented registry locations. A failure doesn't fail setup.

**The update banner downloads the update; it does not open GitHub, and it never closes the app.**
Clicking it fetches the release's Inno installer ([UpdateInstaller.cs](UpdateInstaller.cs)) and checks
it against the `.sha256` published beside it in the same release. The release page it used to open
handed the user six assets and asked them to pick; "a new version is available" means they already
decided. The banner carries the percentage while the download runs and stops accepting clicks, so a
second click can't start a second download. `UpdateChecker` picks the version-stamped
`…-Setup-<v>.exe` — the name the checksum file and the release notes refer to — and never the
`.msix`, which is self-signed and cannot install onto a machine that hasn't already trusted the
certificate.

**Neither dead end opens a browser — both report into the banner and offer a link, and that link is
always `UpdateChecker.DownloadPageUrl`.** A packaged (MSIX/Store) build must never overwrite itself
with an Inno install, and a release with no installer asset has nothing to run; those say so and link
get.rslcompanion.com. **Never the GitHub release page** — it hands a player six assets and asks them
to pick, one of which is a self-signed `.msix` that cannot install on a machine which has not already
trusted the certificate. `UpdateInfo.ReleaseUrl` still exists for diagnostics and is not surfaced. A failed download says *why*
(`DescribeDownloadFailure` names the likely cause — antivirus holding the finished file is the one
seen in the wild), **stays clickable as its own retry**, and puts `UpdateChecker.DownloadPageUrl`
(get.rslcompanion.com, the unversioned installer) beside it as the manual way out. Launching a
browser instead was worse on both counts: it threw away the retry, and it answered a failure the user
was never told about by opening a tab — which is indistinguishable from the banner just being a link
to GitHub, and got reported as exactly that. The link is a child of the banner and stops the click
propagating, so taking it doesn't also start the retry underneath. **A cancellation is only silent
when the form's token actually cancelled it** — `HttpClient` reports its own 15-minute timeout as
`TaskCanceledException` too, and swallowing that froze the banner mid-percentage with `_updating`
stuck true, which no later click could clear.

**Nothing is replaced until the user restarts, and both ways of restarting work.** A verified
download is staged, and the banner says so while staying clickable; the click runs the installer
`/SILENT /relaunch=1` and closes the app so the new build comes back up (`installer/setup.iss` has a
silent-mode `[Run]` entry gated on that parameter). Quitting applies it too —
`ApplyStagedUpdateOnExit` runs the same installer from `FormClosed`, deliberately **without**
`relaunch`, because reopening a window someone just closed is not what they asked for. Both paths are
guarded by `_installerLaunched` so a restart-click followed by the exit hook cannot start two
installers. **Do not restore the old behaviour of installing the moment the download finishes**: it
closed the app under a user who might be mid-export, and the restart is free to wait.

**The installer is staged in `%LocalAppData%\RslCompanionUploader\update`, never `%TEMP%`.** An
unsigned app downloading an `.exe` into temp and running it silently is the downloader/dropper shape
antivirus heuristics score hardest. Temp got cleaned by Windows; this folder does not, so
`UpdateInstaller.ClearStaleDownloads` empties it at startup (after the single-instance check, so a
second launch can't delete what the running one just staged), and the uninstaller removes the folder.

**Version info is part of looking legitimate, on every binary we ship.** The exe, Setup.exe and the
native engine DLL all carry Company "RSL Companion" (the project; it is not a legal entity and nothing
checks that it is), the product name, a description, and "Copyright © 2026 RSL Companion". **Never the
owner's personal name** in anything that ships (version info, installer, UI): the owner keeps it out of
public view unless really needed (2026-12-05); `LICENSE` is where ownership is stated. The engine's values live in `extraction/Native/RslCompanion.Engine.Native.csproj`; its version
comes from this build via `-p:Version` in `BuildNativeEngine`. Before that the DLL read
"RslCompanionEngine" in every field, version 1.0.0, no copyright.

**Automatic checks are opt-in, asked once, and revocable.** `AskAutoUpdateIfUnanswered` puts the
question on the first run that finds `autoUpdateChecksChosen` false — same shape as the stay-signed-in
question, and for the same reason: off is the default, so silence would decide by omission. Saying yes
starts `PollUpdatesAsync` — once now, then hourly — and Actions ▸ Check for updates automatically toggles
it later (toggling counts as answering, so nobody is asked about something they already set). Saying
no leaves Actions ▸ Check for updates working, so it costs discovery, not the ability to update.
**The check does not require a session.** It used to run from `EnterSignedInAsync`, which meant anyone
who never signed in was never told a release existed — including the release covering the Raid build
about to block them.

**The first check of a session says what it found; the hourly ones after it only speak up when
something changed.** "Silent" used to mean a background check left no trace at all — so a startup
that was up to date, one that couldn't reach GitHub, and one that never ran looked identical, and
"it never told me about a new version" is what that gets reported as by someone who was already on
the newest build. Now the first check logs its outcome at the user level, later ones log at the
detail level, and an update is announced once per release rather than once per hour (the banner is
what keeps saying it). **A failed check is a missing answer, not an answer**: it retries after 5
minutes, up to three times, before dropping back to the hourly cadence — the check most likely to
fail is the first, seconds after launch with the network still coming up, and waiting an hour for
the next one is how a whole session never learns a release exists. `UpdateChecker`'s HTTP timeout is
10 s for the same reason; 5 s was inside the range a cold DNS + TLS handshake can take on its own.

**A run of rejected uploads triggers a check by itself.** `POST /api/sync/consolidated/raw` failing
once is a moment and the message says to try again; failing twice in a row is usually an uploader the
server has moved on from, so `ExportAccountAsync` counts consecutive rejections (`_uploadRejections`,
reset by the first accepted upload) and the second one runs a non-silent `CheckForUpdateAsync`. That
either lights the banner or logs "you're on the latest version", which rules the theory out instead of
leaving the user to guess. Both rejection messages in `RslCompanionApiClient` name Actions → Check for
updates for the same reason — including the 404 one, which otherwise reads as purely server-side.

The app opens its main window **before authenticating** (like Postman). [Program.cs](Program.cs) now
does *no* authentication at all — it hands `MainForm` the launch code (if any) and starts the message
loop. `MainForm.RestoreSessionAsync` runs on Load: redeem the launch code, else restore the saved
session. **That work moved off the startup path deliberately** — both legs make a network call, and
the Windows Hello option prompts the user, so doing it before the first paint gives them a hang with
nothing on screen to explain it. The window opens signed-out and fills in when the session arrives;
the game-status pill works throughout. Clicking Sign In opens [SignInPanel](Forms/SignInPanel.cs) and,
on success, `MainForm.EnterSignedInAsync` loads accounts and enables export. Sign out drops back to
the signed-out state in place (no process restart).

The page is a top bar (brand + connection pill + Sign In button / identity), an optional update
banner, the accounts grid, an "Open RSL Companion" bar (opens `MainForm.SiteUrl()` via `openUrl`), and
a collapsible activity console.

**The window sizes itself in `ApplyStartupBounds` (on handle creation), never in the constructor.** A
`Form` only rescales assigned bounds when `AutoScaleDimensions` is set, which it is not — so
`Width = 1210` was applied as *device* pixels and the window opened at 605×374 logical on a 200%
display, with the WebView2 page (which is DPI-aware) getting a ~605 px CSS viewport and a scrollbar
across the accounts pane. The design numbers are 96-DPI units, scaled by `DeviceDpi` and clamped to the
monitor's work area. Don't move them back into the constructor: `DeviceDpi` isn't known there.

**Tiles carry the last-sync *instant*, not a "14 min ago" label.** `AppShell.Tile.LastSyncIso` is
ISO-8601 and the page renders the wording (`syncLabel`), re-texting it every 30 s (`tickSyncLabels`,
which retexts nodes rather than rebuilding the grid — a rebuild would throw away the button under the
user's cursor). Formatting it in C# froze the age at render time, so a window left open showed the gap
between the last sync and the last tile rebuild — reading hours fresher than the truth.
`MainForm.PollAccountsAsync` additionally re-reads the accounts every 5 minutes via
`LoadAccountsAsync(silent: true)`, which skips the busy flag and the narration: counts, clan and
last-sync are server-side facts that change without this app doing anything.

**The activity console has two levels, and the default is the one a player can read.** `MainForm.Log`
takes `detail:` — false (the default) for lines written for the user, true for diagnostics. The
engine's `Console` output is *all* diagnostic: `LogEngineLine` sends every line at the detail level and,
from the phase markers alone, emits a plain-language progress line ("Reading your champions…") via the
`PhaseProgress` map. Phase names there are stable identifiers in `ExtractionService`; an unrecognised
one produces no plain line rather than leaking the raw name. API results carry the same split —
`UploadResult` has a user `Message` and a diagnostic `Detail` (status code + body) instead of one
string with the raw response in it.

**Diagnostics are for RSL Companion admins only** — the ID token's `role: "admin"` claim
(`AuthSession.IsAdmin`, the same claim the API's `AdminOnly` policy reads). For anyone else
`MainForm.Log` drops a detail line outright rather than hiding it, the Details toggle is not shown,
and the engine's `logs/extract_*.log` is not written (`ExtractLog.WriteToDisk`, set by
`ApplyAdminState`). Detail lines logged before the session is known wait in a capped buffer that is
handed to an admin or discarded; signing out purges every detail line from the page and the record.
The claim gates visibility only, never access.

**"Copy log" and "Send feedback" read the same record.** `MainForm` keeps the session's lines and
where the last run (an export or a version setup, `BeginRun`) began; Copy log — a button inside the
feedback dialog, not on the console, because handing the log to someone about a problem is its only
use — puts that run on the clipboard with a version header. Feedback posts to the website's existing `POST /api/feedback`
(`Endpoints.Feedback`, signed-in only, 5–2000 chars, `bug`/`feature`/`general`), with `pageUrl` set
to `uploader v<version>` so it can be told apart there. **The log rides in its own `log` field**
(server cap 400k, keeps the end), not appended to the message — before 1.26 it was, trimmed to fit
the 2000-char message cap, which left 5–20 lines. **A `context` object always goes with it**
(`MainForm.FeedbackContext`): uploader/Raid versions, the game account being played, game status,
OS, locale, time zone, install kind — so a report traces back to a player and a build. The server
adds the sender's linked accounts itself. The dialog says in plain words that all of this is sent;
keep that text in step with the object.

**Error reports are opt-in, asked once on the first failure, and carry no account data (1.70).**
[ErrorReports.cs](ErrorReports.cs) and [Forms/MainForm.ErrorReports.cs](Forms/MainForm.ErrorReports.cs).
When reading the game, the memory map (certification lookup, applying it, calibration), an upload or
the website handoff fails, the app may `POST /api/extractor/errors` (`Endpoints.ErrorReports`) to the
session's own API with its bearer. The body is RaidTools' contract
(`RaidTools/docs/extractor-error-reports-brief.md`): `uploaderVersion`, `gameVersion`, the first 16 hex
of the GameAssembly hash, `stage` (`read`/`map`/`upload`/`handoff`/`other`), `errorCode`, `message`
≤500, `stack` ≤4000, `os`, `occurredAt`. The server writes one log line kept 30 days, no database row.

- **Consent is legal, not taste** (ePrivacy/PECR: it is sent from the user's PC). Off by default, and
  the default is not an answer (`errorReports` + `errorReportsChosen` in `settings.json`, the
  auto-update pattern). The first failure of a session asks *Always / Just this once / No*. "Just this
  once" stores nothing and sends only that failure, and closing the dialog sends nothing. Actions ▸
  Send error reports automatically changes it, and toggling counts as answering. **Nothing is sent
  before an answer.** The question is deferred with `BeginInvoke` and the send is fire-and-forget, so
  a report never blocks or slows the work that failed. That one question is the only UI it has.
- **No account data, enforced by scrubbing every free-text field** (`ErrorReports.Scrub`). The profile
  path and any `X:\Users\<name>` become `%USERPROFILE%`, the bare Windows user name `%USERNAME%`.
  Emails, JWTs, `Bearer …`, `code=`/`token=` values, every `0x…` literal (addresses and offsets), any
  run of 6+ digits (account ids, values read from memory) and 20+ character letter-and-digit ids go.
  The session's own game account id and name, email, display name and uid are replaced wherever they
  appear. An upload failure sends **only its HTTP status**, because the server's body can name the account.
- **Not reported**: the game simply not being there (Raid closed, or signed out on another device),
  the status poll's probe (Raid still loading), and the server's deliberate refusals of an upload (403,
  409, the daily cap, the rate limiter).
- **Limits**: one report per stage + `errorCode` per session, at most 10 a session. `errorCode` is
  `<stage>.<kind>.<8 hex of a hash of the scrubbed message with digits blanked>`, so failures that
  differ only by an address group as one. Uploads use `upload.http-<status>`.
- **Responses**: `404` means the endpoint is not live on that API yet (RaidTools ships it only with the
  version-1 legal text): nothing more goes to that API this session, and nothing is shown. `400`,
  `401`, `413`, `429` and network failures are dropped quietly. The outcome is a detail-level log line.
- Signed out (mostly a failed handoff), an agreed report waits in memory and goes at the next sign-in
  of the same run. A "No" given meanwhile cancels it. Nothing is written to disk.

**For an admin, detail lines are hidden, never dropped.** The page keeps every line and filters on render, so the
console's "Details" toggle explains the export that already ran instead of requiring the user to
reproduce it — which is the whole point, since the person who wants the trace is reporting a problem
that already happened. The choice persists (`activityLogDetail` in `settings.json`), and the collapsed
header always summarises with a plain line so Details-off never shows an address there.

`SiteUrl()` is `AppConfig.FrontendUrl` plus **`?account=<in-game id>`** whenever the running game is
on an account the profile has already imported, so the site opens on the account being played rather
than on whatever that browser last selected. The id needs no translation: `GET /api/accounts` reports
the in-game id as both `id` and `userId`. The site consumes it in `ActiveAccountService` (RaidTools
frontend), which reads the param at *module load* — the auth guards redirect without preserving query
params, so anything later is too late — writes it to its `raidtools.activeAccountId` storage, and
strips it from the address bar. Clearing the stored sync method alongside it is deliberate: it makes
the navbar re-pin the preferred (Extractor) snapshot for that account. "Raid not running" is stated once, by the top-bar pill — the accounts
grid never repeats it as a tile. A running-but-unimported account shows a "new game account"
tile, and the profile matching the running game turns green (all others keep a black border).

**Tiles are status and cannot be selected — except the one tile the running game is on, which carries
the game-reading action.** Its target is never chosen by the user: it reads the live process, so the
only account it could ever act on is the one being played. A new (unimported) account's tile offers
"Add this game account"; a matched existing one offers "Update user data". Both post the same
`export` action — the server create-or-updates by the in-game id in the payload. When no game is
reachable, no tile carries buttons at all.

**Every tile carries a Shared / Not shared switch (1.52), and it is a link, not a toggle.** The state
comes from `GET /api/shared-accounts/settings`. "Not shared" is drawn too, because the switch is also
how an owner *starts* sharing. Clicking it in either state opens
`<site>/dashboard?account=<id>&sharing=<id>`, and RaidTools opens that account's sharing panel there
(`dashboard-page.component.ts`). **The uploader never changes sharing itself**: who may see an
account is the site's decision, made on the site. The switch is hidden only when the settings could
not be read, so it never shows a "Not shared" that might be wrong. The accounts header's Refresh
button re-reads the accounts on demand, because sharing, counts and clan change on the site.

**Every tile carries a quiet Remove / Unlink link, and which one depends on who owns the account
(1.62).** `GET /api/accounts` lists accounts other people shared with the user beside their own
(`shared: true`), so a tile can be either. Both post `removeAccount` with the in-game id;
`MainForm.RemoveAccountAsync` accepts only an id among the loaded tiles and confirms with a native
TaskDialog (Cancel is the default).

- **Shared with me → Unlink.** `DELETE /api/shared-accounts/{id}` drops the user's pin and nothing
  else. The dialog says so: the owner's data, plans and sharing stay. Before 1.62 a shared tile went
  to the owner-only delete, got 404 under the caller's uid, and was reported as removed while the pin
  stayed.
- **Owned → Delete permanently.** `DELETE /api/accounts/{id}?syncMethod=ConsolidatedJson`, the site
  dashboard's own delete, scoped to this uploader's import. The dialog says it takes effect
  immediately and what goes with it (shares, clan list). A 404 counts as done. Deleting the account
  being played turns its tile back into "new game account".

**One record per game account (RaidTools, 2026-11-21), and moving one is the user's decision.**
Before uploading an account this profile does not own (`match` null or shared),
`ExportAccountAsync` asks the server who holds it (`GetHolderAsync`, `GET /api/accounts/{id}/holder`).
If another profile holds it and it can move, `AskMoveAccount` asks: **Move it to my profile**,
**Just update it** (the default button), or Cancel (nothing is uploaded). Move sends
`?move=true`; the previous owner then has 7 days to reclaim it, and the new owner cannot delete it
until then. Just update sends no flag, and the server updates the other profile's copy, which stays
theirs. **Never send `move=true` without that yes**: a mistaken upload must not take anyone's account.
A failed or refused holder lookup skips the question and uploads without moving, which is always safe.
No share is needed for either; the read is the evidence (fresh, names the account, and holds at least
half the other profile's champions by instance id *and* type). The response carries
`migration.deletableFrom` after a move and `updatedAnotherProfile` after an update elsewhere, and
`UploadConsolidatedAsync` says which happened.

**Taking an account back is an upload from this app, and nothing else (RaidTools, 2026-12-02).** The
site's Reclaim button is gone: it let a profile that can no longer sign in to the game (an account
handed over or sold) take it from the person who plays it. When the holder lookup says `canReclaim`
(the account was moved out of this profile and is in its 7 days), `AskReclaimAccount` asks **Take it
back** or Cancel, **Cancel the default**, since taking it back deletes the other profile's copy. Take
it back sends `?move=true`, and the response says `reclaimed: true`.

**Whoever can sign in to the game account can claim it, and history decides nothing (owner's call,
2026-12-03).** A profile an account was taken back from can move it again: it used to be refused for
good (`409 reclaimed`), which locked the person playing the account out whenever someone else had taken
it back. And a profile an account was moved out of loses it on the website at once, not after the 7
days: its copy is kept for the take-back, but grants no access to it or to anyone it was shared with.
So the game login is the only key, which is why both dialogs carry a footnote to change the password
the player signs in to Raid with if anyone else knows it. **Do not add a reclaim that skips the game
read, or a bar based on who held the account before**, here or on the site. **A 409 on
upload is that rule refusing** (the export doesn't match the other profile's copy, it was moved out of
this profile and the upload didn't ask to take it back, or it is mid-move): it shows the server's sentence and is marked `Forbidden`, so it
never counts towards `_uploadRejections`. Server side: RaidTools `docs/account-migration.md`; the
brief it grew from: [docs/raidtools-account-migration.md](docs/raidtools-account-migration.md).

`SetBusy` takes a *kind* (`"export"`, or null for background work like an account reload) so the page
can show progress on the button that is running rather than only greying everything out, with the
engine's own phase lines in the activity log alongside.

Because the whole UI is WebView2, the runtime (preinstalled on Win11) is load-bearing; if it's
missing, `AppShell` shows a plain fallback label instead of the page. Sign-in does **not** depend on
it — that flow is the user's own browser plus a native panel, so it still works on a machine where
the runtime is absent.

**An uncovered game build resolves itself, automatically, with no button to click.** When Raid updates
ahead of a release, `MainForm.UpdateReportPrompt` fires the moment the status poll notices a build
`CoveredByShippedCatalog` doesn't know: it asks RSL Companion for a published memory map
(`Endpoints.BuildCertification`; served by RaidTools since 2026-10-09, before which it always answered
404, and published by an admin with Actions → Publish memory map for this Raid version) and installs it into the user's own `calibrated-offsets.json`, and
only falls back to the ~35–50 s local calibration scan when the server has none. The server lookup is
still **opt-in** — a TaskDialog with a "Check automatically from now on" verification box, one offer
per build per session, the tick persisted to `settings.json` — but nothing here waits for the user to
notice or click a banner first. Both the certify check and the calibration own a
once-per-build-per-session guard, so re-running this on every poll tick is safe. It stops re-triggering
once *any* local map exists, certified or self-calibrated — `CoveredByShippedCatalog` alone would keep
firing for a user who already fixed it.

**The "don't scan while an update is waiting" rule lives in `TrySelfCalibrateAsync`, not at the call
sites.** `UpdateReportPrompt` had it and the status poll's own `NeedsCalibration` branch did not, so
the poll routed straight around it and an out-of-date uploader still paid ~35–50 s deriving a map the
release in its own banner may already ship. **The two read `_isLatestUploader` differently on purpose,
and it is a three-valued field.** The prompt starts the flow only on `true` — unknown means the check
hasn't landed, and it re-runs when it does. The scan declines only on `false`: by then a poll has
already found the build uncovered, and GitHub rate-limits by IP, so treating "couldn't ask GitHub" as
"don't calibrate" would make reading the local game process depend on a service it has nothing to do
with. A deferral logs one line per build (`_calibrationDeferred`, deliberately not
`_calibrationAttempted` — a deferral is not an attempt and must not consume the one attempt the build
gets) pointing at the banner and at Actions → Set up this Raid version, which passes `force` and
overrides all of this. The cheap certify lookup is never gated: it is a GET, and its
`NeedsNewerUploader` answer is itself a reason to update.

**A calibration result is only trusted if it looks like a real account.** `ExtractionService.CalibrateAsync`
extracts without throwing even when the offsets are wrong — a bad scan can read zeroed or garbage
fields just as easily as it can crash. Since `KnownOffsets.Export` writes into a catalog that
`TryResolve` treats as ground truth forever afterwards (a known hash is never recalibrated), the result
is validated (a parseable positive account id, a non-empty name) before it is allowed to touch that
file. A result that fails validation returns `Success: false` and nothing is written, leaving whatever
was already in the catalog — a prior good calibration, or nothing — untouched.

**A second failed setup of the same build in a session says a new app version is needed**
(`NoteCalibrationFailure`). One failure is usually Raid still loading, and the log says to retry. Two
(the automatic try, then Actions → Set up this Raid version) mean the game changed in a way this engine
cannot read, which only a release can fix. The notice banner and the log then say, in one sentence, that
this version can't set the Raid version up by itself and a new version has to be downloaded, and a
non-silent update check runs at once, so the banner offers the release if one is out. Once per build per
session.

**Both `TryCertifyBuildAsync` and `TrySelfCalibrateAsync` hold `SetBusy(true)` for their duration**,
same as export — the accounts grid's action buttons disable while either is in flight, since a click
landing mid-scan or mid-apply would race the process attach the scan already owns.

**`ExportAccountAsync` validates before uploading, not just on the calibration path.** Every
extracted profile must carry a parseable account id before it is sent to RSL Companion. A failing
check logs and returns without calling `UploadConsolidatedAsync`. **The name is not part of that check
(schema 51)**, and must not go back in. A new player has no nickname until they pick one: the game
stores a null and draws "Player <id>" instead. Requiring a name refused every brand-new account
(2026-11-30). The engine now sends that same "Player <id>" label (`AccountInfo.NameIsDefault`). The
misreads that matter are still refused by the engine: an empty roster or an all-zero inventory.
**Calibration does not need a name either, but it does need the name *slot*.** A catalog entry is
trusted forever, so a map saved without the slot would read no name for that build even after the
player picks one. The slot is found by its declared field (`UserGameSettings.Name`, through
`Il2CppRuntime.DeclaredFieldOffset`), not by searching for a name-shaped string, which found nothing on
a nameless account. Calibration fails only when the slot is not located. Every export also re-resolves
the slot by that field name, so an older map that lacks it heals on read.

File-based JSON import (`resources` / `champions`) used to live here but was moved to the
rslcompanion.com metadata tooling — do not reintroduce it in this app.

## Public repo / private engine split

This repo is **public**; the extraction engine is **private** and optional at build time:

- With the submodule present (`git submodule update --init`, needs access to the private repo),
  the build defines `EXTRACTION` and the "Update user data" button works.
- Without it, the project still builds and runs — extraction code paths are `#if EXTRACTION`
  and the button is hidden. With no engine there is nothing left to do but sign in and view the
  (empty) accounts pane.
- Engine internals, data files (`offsets_cache.json`, `exports/champion_index.json`,
  `resource-allowlist.json`), limitations, and vendoring rules are documented **in the
  private repo's CLAUDE.md** — do not re-document them here.

**The engine ships as a native DLL, never as managed assemblies (1.48).** The app does not reference
the engine projects. The `BuildNativeEngine` target in the csproj publishes `extraction/Native` with
NativeAOT into `obj/native-engine/out` (~25 s, skipped when no engine file changed), and
`IncludeNativeEngine` copies `RslCompanionEngine.dll` plus the engine's data files beside the exe, for
build and publish alike. **Never its `.pdb`**: native symbols name every method. [Engine.cs](Engine.cs)
is the app's only contact with it: a few `LibraryImport`s over a C API that answers in JSON (the
engine's `Native/Exports.cs` is the source of truth; the ABI version is checked on first use). The
engine's exception messages come back as `Engine.EngineException`, so `DescribeExtractionFailure` keeps
matching on the same text. Its console lines reach `LogEngineLine` through a callback the DLL calls
during an export, which replaced the app redirecting its own `Console`.

- **Why:** a managed engine decompiles to near-source in seconds with ILSpy, which handed every
  memory-reading technique to anyone. Native code needs a disassembler and real effort. That is a cost,
  not secrecy. The offsets still ship as plain JSON, and the LICENSE is what covers them.
- **The payload bytes did not change.** The engine serializes the profile with source-generated JSON
  (`ExportJson`), and the app adds `uploaderVersion` / `gameVersion` to that JSON. Checked on a live
  6.3 MB export (2026-10-09): reflection and source generation are byte-identical
  (`tools/EventProbe --jsonparity`), and the native DLL's export equals the managed engine's except
  `timestamp`.
- **Building needs the MSVC x64 build tools and a Windows SDK** (README). The target puts the VS
  Installer folder on PATH because `vcvarsall` calls `vswhere` through it.
- **The installer deletes the old managed engine on upgrade** (`[InstallDelete]` in `setup.iss`).
  Otherwise an upgrade from ≤1.47 would leave the decompilable copies in `{app}` for good.
- **The tests reference MemoryCore directly** (only when the submodule is present) for
  `LearnedRvaTests`. `AtomicFile` is the app's copy of `KnownOffsets.WriteAtomically`, since both
  write the local catalog. Keep the two in step.

## Sign-in: the real browser, always

Clicking Sign In shows [SignInPanel](Forms/SignInPanel.cs), and **the panel opens on an invitation —
it does not launch anything.** It explains that sign-in finishes in the browser, carries the
stay-signed-in checkbox, and offers an "Open my browser to sign in" button; the user's **real default
browser** goes to `/connect-extractor` only on that click. That page mints a one-time handoff code
and launches `rslcompanion-extractor://sync?code=…`; Windows routes it to this app, `SingleInstance`
forwards it to the waiting panel, and [Auth/ExtractorHandoff.cs](Auth/ExtractorHandoff.cs) redeems it
for a Firebase **custom token**.

**Do not put the browser launch back on `Sign In` itself.** Pressing a button in a desktop app and
having a different program take the foreground — before anything on screen has said why — reads as
the app acting on its own. The invitation state also puts the stay-signed-in choice in front of the
user *before* they leave, instead of behind the window that just covered this one. Once the browser
has been opened the panel switches to the waiting state (spinner, "Open my browser again"); a launch
that throws drops back to the invitation rather than stranding the user waiting for a browser that
never opened.

**Hosting that page in an embedded WebView2 was built, tested and abandoned. Do not rebuild it.** It
looks obviously better — one window, no browser bounce, and the handoff code never touches a command
line — and it does not work, for reasons no amount of layout work fixes:

- **Google and Microsoft will not complete a consent flow in an embedded browser.** They screen the
  surface, and `signInWithPopup` opens a chromeless second WebView2 with no address bar. The user
  reaches a real provider page that then goes nowhere.
- **The popup has no opener to answer.** Suppress the popup window and `window.open()` returns null;
  host it and the flow still has to postMessage back. Navigating the main view to the popup's URL —
  the obvious fix — destroys the handshake outright and presents as the app hanging with no error.
- **`signInWithRedirect` in-window works around the popup but not the surface check**, and it drags a
  `connect` redirect-intent through the site's auth service purely for the app's benefit.
- **Stale script fails silently.** The WebView2 profile outlives releases, so a cached bundle quietly
  runs an older sign-in flow against a site that has moved on.

The real browser already has the user's session, password manager and 2FA, and is the surface the
providers actually support. The site keeps its `?embed=1` mode from that attempt (unused, harmless —
it only activates on the parameter, which this app no longer sends).

**The app still gets its own session, and that is the point.** It is not a copy of the browser's.
`/connect-extractor` hands over a code, not credentials, and `signInWithCustomToken` mints tokens that
belong to this install — so a token on this disk is never worth a browser session, and the two are
independently revocable. **Do not "simplify" this into reading the browser's session** (Chrome
app-bound-encrypts its store, and it is an infostealer pattern) or into an in-app password form (it
would lock out every Google and Microsoft user and put a password back into a desktop process).

**`SignInPanel` earns its place with the checkbox, not the status.** The browser signs the *user* in,
but only the app can be asked whether the *app* should stay signed in, because only the app writes to
this disk — so the question is asked while the browser works and read when the code comes back.

**A launch that arrives while the app is already open is handled by `MainForm`, never dropped
(1.40).** Before 1.40 the only listener on [SingleInstance.cs](SingleInstance.cs) was the sign-in
panel, so a signed-in window received "Update Data" from the site, raised an event nobody heard, and
the code expired unredeemed. The site now confirms a launch by asking the server whether the code was
redeemed, so that showed up as "the Extractor didn't respond". The rules now:

- **One receiver.** `SingleInstance.SetHandler` is set by `MainForm` on Load. Launches arriving
  before that are queued, not raised into the void. `MainForm.HandleForwardedLaunchAsync` routes to an
  open `SignInPanel.AcceptLaunch` or handles the launch itself. Never let a second component subscribe:
  two listeners would both redeem one single-use code.
- **Same rules as a fresh launch.** It uses the same allow-list (`RefuseLaunch`) and the same exchange.
  The session switches to whatever the link signed in, another account or server included, and is
  saved per the standing protection choice (`KeepSessionPerChoiceAsync`).
- **Redeem now, switch when idle.** The code lives ~60 s and the site watches for its redemption, so
  the exchange never waits. Only the session swap waits for `_busy` (export, calibration) and
  `_sessionGate` (the startup restore), and it says so in the log.
- **Every launch, `ping` included, brings the window forward.** The forwarding process calls
  `AllowSetForegroundWindow` for the primary's PID (`GetNamedPipeServerProcessId`) before it
  writes. It was started by the browser on a click, so it holds the foreground right that the primary
  lacks.
- **Forwarded means acknowledged.** [LaunchChannel](SingleInstance.cs) waits for a one-byte ack. A
  sender that gets none waits up to 5 s for a closing primary to release the mutex and takes over.
  Failing that, it shows a message box rather than exiting silently with the code. Both pipe ends are
  `CurrentUserOnly`, because the pipe name is machine-wide and guessable.
- Exchange failures go to the notice banner as well as the log (`ReportHandoffFailure`).

**A website button's launch runs the export too (1.41), and only a website button's.** "Update Data"
and "Sync New Account" used to sign the app in and stop there. The user then had to find the window
and press Update user data, the step the button's name promised. A launch that asks for it is recorded
by `MainForm.RequestSiteUpdate` in a [SiteUpdateRequest](SiteUpdateRequest.cs).

**Only a launch that says so asks (1.48.1): `&intent=update`, or an `account` id**
(`HandoffLaunch.RequestsUpdate`). The site's two upload buttons send `intent=update` (RaidTools
`b3a44c6`), and "Update Data" has sent `account` since 1.42. `/connect-extractor` sends neither, and
its launch is a sign-in and nothing more. **Do not go back to inferring the intent from where a launch
lands.** 1.41–1.48 did: a launch that didn't reach a waiting `SignInPanel` counted as a button press.
But `/connect-extractor` launches by itself once the user is signed in on the site, without the app
waiting for anything, so signing in on the website started an upload nobody asked for (reported
2026-10-09). Until the site change reaches prod, its "Launch Account Data Extractor" button signs the
app in without uploading; "Update Data" still uploads, through its `account` id.

- **It runs when it can, once.** That means signed in, not busy or calibrating, and the game
  `Connected`. It is re-tried when the account becomes readable and whenever `SetBusy(false)` ends a
  task. Until then the log says what it waits on: start Raid, Reconnect, the version setup.
- **It gives up after 10 minutes** and says so, so an update nobody is waiting for doesn't fire later.
- **No double upload.** If an export was already running when the button was pressed, that export
  answers it.
- **Sign-out drops it.** It was asked for on behalf of the session that ended.
- **It updates the account open in Raid**, the only one this app can read. The server files the
  upload by the in-game id.
- **A mismatch is reported, never blocked (1.42).** The site may name the card that was clicked
  (`&account=<in-game id>`, the id the app's own "Open RSL Companion" link uses). When Raid is on a
  different account, the update still runs. The notice banner and the log say which account was
  asked for and which is being synced, in one sentence, and nothing more
  (`SiteUpdateRequest.MismatchNotice`). The owner's call (2026-10-04): blocking would leave nothing
  synced and the same switch still to make, and the notice only informs. It doesn't tell the user
  what to do next (1.42.1 dropped a second sentence that did). The id
  is a label, never a target. A missing or malformed value is ignored and never costs the sign-in.
  RaidTools side: [docs/raidtools-update-data-account.md](docs/raidtools-update-data-account.md).
- **Don't route `/connect-extractor` launches here.** Signing in from the app is not a request to upload.

**Store copy and installer copy on one PC: the installer copy wins (1.70.1).** Both claim the scheme (HKCU
for the exe, the manifest for the MSIX), and with two handlers Windows picks one or asks, remembering the
answer in a hash-protected UserChoice no app may write. So the decision is made at launch instead:
`InstalledCopy.DeferToInstallerCopy`, first thing in `Main`, makes a packaged process that finds the Inno
install (its uninstall key's `InstallLocation`, HKCU then HKLM, exe present) start that exe with the same
arguments and exit. Every launch, website links included, ends in the exe, with its own session and
settings. It starts the exe with `PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_OVERRIDE` so the exe can't
inherit the package's file/registry redirection and write into the Store copy's private folder. A failed
relay runs the Store copy instead, so no launch is lost. Known gap: a Store copy *already running* when
the exe gets installed keeps the single-instance slot until it closes. The Store copy's data stays apart
on its own: Windows redirects a packaged app's AppData writes to the package's private folder.

The app registers `rslcompanion-extractor://` under HKCU on every startup
([ProtocolHandler.cs](ProtocolHandler.cs)); the installer also registers it at install time. A code
arriving on the launch URI at startup (site-initiated: dashboard → "Sync New Account") is redeemed by
`MainForm.RestoreSessionAsync`.

**It used to be `?rt=<firebase refresh token>`, and that is a protocol break, not a refactor.** Windows
hands a protocol URI to its handler as *process arguments* — readable by any local process and
routinely logged by EDR agents, Sysmon and crash reporters — so a refresh token there was a
credential that mints ID tokens indefinitely, sitting on a command line. The code is worth one
sign-in for ~60 s, is single-use, and only the SHA-256 of it is stored server-side. `rt` is
deliberately **not** still accepted: the site no longer sends it, and reading it would keep the old
credential path alive on the one surface it was removed from. Server contract:
`docs/extractor-handoff.md` in the RaidTools repo. **An uploader older than this cannot sign in from
the website at all** — the launch URI carries a parameter it does not read.

**The launch URI may name its API (`&api=<origin>`, 1.32+), and a session belongs to that API for
life.** RaidTools runs prod (`api.rslcompanion.com`) and dev (`api-dev.rslcompanion.com`) with
separate databases **and separate Firebase projects**, so an environment is three things that cannot
be mixed — API, site, Firebase key — and [ApiTarget.cs](ApiTarget.cs) holds them together.
`AuthSession.Target` carries it: the exchange, `signInWithCustomToken`, every refresh, every API call
(`RslCompanionApiClient.BuildRequestAsync` takes server-relative paths only, so a Bearer never leaves
its API), "Open RSL Companion" and the saved session (`SavedCredentials.ApiBaseUrl`, omitted for
prod so a prod file is byte-for-byte what 1.31 wrote) all read it off the session. There is no
"current environment" global and there should not be one.

- **The allow-list is the security boundary, not a convenience.** Any web page can open
  `rslcompanion-extractor://`; without it, a page names its own host and receives the account export.
  `ApiTarget.TryResolve` parses the value and compares scheme + host + port exactly, and refuses
  user-info, paths beyond one trailing `/`, query, fragment, case or whitespace variants. **Never
  replace it with a prefix/contains check** — `https://api.rslcompanion.com.evil.example` and
  `https://api.rslcompanion.com@evil.example` are the tests' first cases for that reason. localhost
  is compiled into Debug builds only, and the release workflow runs the tests in Release.
- **Refused means refused.** A present-but-disallowed (or repeated, or empty) `api` shows a warning
  and sends nothing; it never falls back to the built-in API. The code was minted elsewhere and would
  only fail at prod, and switching quietly hides a hostile link.
- **Absent means the built-in API**, because every site build before 2026-09-30 sends none, and every
  release from 1.8.0 to 1.31.0 ignores the parameter (so the site could ship it first).
- **A non-prod session is labelled everywhere it could be mistaken for prod**: the page's DEV badge,
  the title bar (taskbar, Alt+Tab), a log line, Actions ▸ About.

**Actions ▸ Server… is visibility, not permission (1.34).** It stores `serverApiBaseUrl` in
`settings.json`, re-resolved through the allow-list on every read (`ApiTarget.Preferred`), and it
decides only which site the in-app Sign In opens. Website launches still name their own server. It is
shown when the session's server reports the `extractor-dev-server` feature on
(`GET /api/features/effective`), when the session is an admin, or when the session or the stored
choice is already off prod. The last rule exists so nobody is stranded on dev. **The permission lives
in RaidTools, per environment** (`ExtractorAccessService`, `docs/extractor-handoff.md` there): prod
is open, and dev requires admin or that same feature, **checked live** at mint, at exchange and on
every upload, answering 403. Dev and prod have separate databases, so the owner grants the group on
each. Do not move the decision into this app. A client-side gate is a UI nicety, and a 403 from the
server is the only thing that stops an upload. A 403 upload is `UploadResult.Forbidden` and does not
count towards `_uploadRejections`, because a refusal is not a sign of an out-of-date uploader.

**RSL Companion caps uploads per game account per UTC day (429), and that is not a rejection either.**
The cap is RaidTools' (`UploadLimitSettings`, 5 by default, overridable per group and per user in
its admin pages); this app only reports it. A 429 is `UploadResult.LimitReached`, shows the server's
own message (which says when it opens again), and does not count towards `_uploadRejections`. Failed
uploads give their slot back server-side, so a retry after an error costs nothing. **Only a 429 whose
body says `code: "upload-limit"` is that cap.** A bare 429 (empty body) is the API's request-rate
limiter — 120 a minute per signed-in user, shared with the website in every open tab — which clears
within a minute and never takes a daily slot (it refuses before the controller runs). That is
`UploadResult.Throttled`, said as such, and also kept out of `_uploadRejections`. **A throttled
upload is sent again once, by itself, after 65 s** (`ThrottleRetryDelay`): the same payload, no
re-read, holding the busy flag through the wait, and dropped if the window closes or the session
changes meanwhile. A second throttle is reported and left to the user. Before this split a
website reloading a dozen times made the app tell a player they were locked out until midnight
(2026-11-24). Every failed upload also goes to the notice banner, since the console is collapsed by
default; the next good upload takes that notice down.

## Staying signed in

Once signed in, the app never needs the website again: it holds a Firebase **refresh token**, and
Firebase refresh tokens do not expire on their own. [Auth/SessionManager.cs](Auth/SessionManager.cs)
owns restore/persist/forget; [Auth/CredentialStore.cs](Auth/CredentialStore.cs) owns the file at
`%LOCALAPPDATA%\RslCompanionUploader\creds.dat`.

**Persistence is opt-in, and the opt-in is total.** [Auth/SessionProtection.cs](Auth/SessionProtection.cs)
is the single stored value (`sessionProtection` in `settings.json`), chosen on the sign-in window and
changeable later from Actions ▸ Session security without signing out:

| Level | What is stored | What it stops |
| --- | --- | --- |
| `None` (default) | **nothing** — no token, no email, no display name | n/a; session ends with the process |
| `WindowsAccount` | refresh token, DPAPI CurrentUser | another Windows user, disk theft |
| `WindowsHello` | the above, additionally AES-GCM under a TPM-held key | **code running as the signed-in user** |

At `None` the file does not exist. Identity fields used to be saved regardless "for convenience" —
they are identity, the choice is the only mandate for keeping any of it, and a file that exists only
when consent was given is a file whose presence answers "did I agree to this?".

**`sessionProtectionChosen` is separate from the level, and the difference matters.** A launch from
the website signs the app in with no sign-in screen, so there is no checkbox to read — and treating
the `None` default as an answer would mean silently never remembering anyone who arrives that way.
`MainForm.AskProtectionIfUnansweredAsync` asks **once ever** on that path, after the UI is up. The
sign-in panel and Actions ▸ Session security also set the flag; nothing asks twice.

Hello does not hand out key material, it signs, so the blob carries a random challenge and the AES key
is SHA-256 of the Hello signature over it ([Auth/HelloProtector.cs](Auth/HelloProtector.cs)). This
relies on Hello signing with **RSASSA-PKCS1-v1_5, which is deterministic**. Which factor is offered —
face, fingerprint, PIN — is Windows' decision, not ours. If the credential is lost (Hello reset, TPM
cleared) the saved session is simply unreadable and the user signs in again; every caller treats a
Hello failure as "no saved session" rather than an error to surface. **If Hello was chosen and then
declined, nothing is written and the preference resets** — silently storing it unprotected would be
the opposite of the request.

The DPAPI entropy constant is a public constant in a public repo and therefore **adds no secrecy**. It
is retained only so files written by earlier versions stay readable; the protection comes from DPAPI's
CurrentUser scope and, optionally, Hello. Don't churn it thinking it does something.

**A failed refresh only clears the saved session when Firebase actually rejected it**
(`TOKEN_EXPIRED`, `USER_DISABLED`, `INVALID_REFRESH_TOKEN`, …). Anything else — no network yet, DNS
not up, a 503 — leaves the file alone. It used to clear on *any* exception, so launching before the
network was ready silently discarded a good session and sent the user back to the website. Guessing
wrong in this direction costs one sign-in; in the other it throws away a valid session because Wi-Fi
was slow.

**A session the server ended mid-run signs the app out (2026-12-04).** Signing out on the website
revokes every session of that user (Firebase revokes per user), this app's included, and the app only
finds out at its next refresh. Before this the window kept the old identity and every click failed with
the *handoff's* "Sign-in was rejected by Firebase. Launch the Extractor…" text. Now the same codes
(`FirebaseAuthClient.IsSessionEnded`, shared with the startup restore) make `ValidSessionAsync` raise
`SessionEnded` and throw `SessionEndedException`. `MainForm.OnSessionEnded` signs out, keeping the
stay-signed-in choice because the user did not sign out, and says so in one sentence. An update that was cut off is
queued as a resume on `SiteUpdateRequest` (same 10-minute window) and re-reads the game after the next
sign-in, so the new profile's holder check still asks before anything uploads. Transient failures
still change nothing.

**Sign-out asks which kind it is**, because they are different actions. Plain sign-out forgets this
PC. "Sign out everywhere" also calls `POST /api/auth/logout` (which already existed — it blacklists
the presented ID token and calls Admin `RevokeRefreshTokens`) and clears the shared WebView2 profile.
**Firebase revokes per user, not per device**, so "everywhere" genuinely signs the browser out too;
that is stated on the button rather than in a follow-up confirmation, because it is the surprising
part and afterwards is too late to read it.

## Export payload contract — keep the pair in sync

One doc pair, prose + JSON Schema 2020-12:

- [docs/export-schema.md](docs/export-schema.md) / [.json](docs/export-schema.json) — what
  `POST /api/sync/consolidated/raw` receives. Read by RaidTools' `ConsolidatedJsonSyncAdapter`.

`docs/clan-export-schema.md` / `.json` are **deleted** (schema 13), with the clan export they
described. Old links to them in the changelog rows are left unlinked on purpose.

**The Great Hall is two tables on the wire, and they are account data (schema 18).**
`affinityBonuses[]` (per affinity) and `areaBonuses[]` (per location, internally the Observatory) are
the building's two tabs, and they are not one table keyed differently: the area table adds Speed and
Ignore Defence to the affinity table's six stats, its per-level curve is linear where the affinity
one steps unevenly. **The whole declared grid rides on the wire** — 4 affinities × 6 tracks and 13
locations × 8 tracks — with unbought tracks at `level: 0`, so a consumer draws the screen without
hardcoding axes that a new location would invalidate; an absent pair means the game has no such
track. Both carry `level` beside `value` because neither derives the other without the static
per-level table, which stays in the client. **Every location offers the same eight tracks** — the
per-location variation visible on any real account is what that player *bought*, and reading it as
structure is the mistake this note exists to prevent. **`isAbsolute` is not constant inside either table** — HP/ATK/DEF/C.DMG/IGN.DEF are
fractions of the Basic Stat, RES/ACC/SPD are flat amounts — and reading the whole table as
percentages computes `baseResistance × 80` where the game adds 80. **`areaBonuses[]` will never join
`statBreakdownSources`**: the game applies it for one location the player picks from a dropdown, so
there is no per-champion number; account level is the only place it is well defined.

Alongside them, two **static game metadata** files — not payloads, since every account sees the same
tables, but they ship here because the payload's ids are opaque without them:
[docs/role-names.json](docs/role-names.json) for `champions[].roleId`, and
[docs/artifact-enums.json](docs/artifact-enums.json) for the artifact `kindId` (slot), `statKindId`,
`rankId`, `rarityId` and `setKindId`, and [docs/inbox-types.json](docs/inbox-types.json) for
`inbox.items[].typeId`, and [docs/event-actions.json](docs/event-actions.json) for
`soloEvents[]` / `tournaments[]` `scoring[].actionId` (schema 43). **That last one binds each id by its own
rules and its event, never by the enum's declaration order**: the `GlobalEventAction` values could not be
read from the client, and an id not in it is unknown, not guessed. Same rule applies: if one of those enums gains a member, that
file and the schema pair change together. Each table in the artifact file states how it was
corroborated, and the weaker ones say so — two of them replaced tables that were wrong for years.

**The roster array is `champions[]`, and since schema 17 that is the only name — `heroes[]` was
emitted alongside it byte for byte in schema 16 and is now gone.** Every other surface already said champion — the game's UI, this app's log
lines, RaidTools' `playable_champions`, and the consumer's own `ParserChampion` element type read out
of a field called `Heroes`. "Hero" is the game's *internal* class name, which is why the engine's C#
types keep it: they mirror the IL2CPP metadata so memory-layout work stays diffable against a type
dump. **The two-step was not optional** — emitting `champions` alone at the rename would have left
RaidTools' `data.Heroes` null on every import, which is an empty roster rather than an error, and
that is the silent wipe the never-empty invariant exists to prevent. So 16 emitted both, the consumer
moved, and 17 dropped the alias. Consumers read `payload.champions ?? payload.heroes`. **Only the
producer's half has happened: the consumer's fallback outlives it by a long way**, because installs
update opt-in and pre-1.14 ones keep sending `heroes` alone; retiring it there is gated on refusing
those uploaders, a separate decision. The `*HeroId` join keys
(`equippedByHeroId`, `heroTypeId`, `heroBaseTypeId`, `first`/`secondHeroInstanceId`) deliberately keep
their names: they name the game's own fields and join onto `instanceId`, not the roster.

**`champions[].baseStats` (schema 15) is the one field that is *computed*, and it is deliberately
computed here rather than left to consumers.** It is the game's own **Basic Stats** column — the
numbers before any gear, Great Hall, arena, mastery, guardian, empowerment, blessing, relic or area
bonus — keyed by the same `statKindId` the artifact bonuses use. It exists because an artifact bonus
with `isAbsolute: false` carries a *fraction* (0.18 = +18%), so without a base stat there is nothing
to take 18% of and every percentage roll has to be dropped from a displayed total.

**Unlike `roleId`, it is not champion-constant**, which is the whole argument for resolving it at
export: the stored value depends on the copy's *ascension*, the displayed one additionally on its
*rank* and *level*. A consumer cannot recover it from a catalog keyed on `baseTypeId`, so this is not
plain denormalization and consumers should prefer it over their own catalog for champions a player
owns. They still need the catalog for champions the player does *not* own — the two are
complementary, not alternatives.

The engine side is `HeroBaseStatsCatalog` (extraction submodule), reading the bundled
`exports/hero_base_stats.json`. **Every coefficient comes out of that file — the growth multipliers,
the level caps, the health ×15, even which stat kinds scale — and none is hardcoded**, because a
Plarium rebalance changes them and the swappable file is the point. Two things it must keep getting
right: the key is `baseTypeId + ascension` (base stats differ per ascension on 1,021 of 1,040
champions, so a `baseTypeId` lookup reads unascended numbers for every ascended copy), and the level
term is **exponential**, not linear — both forms agree at level 1 and at the cap, and the linear one
is wrong by 3–5% in between.

**The payload says which catalog produced the numbers** — top-level `baseStatsCatalog`
`{generatedAt, gameVersion}`, absent exactly when no hero carries base stats. **This is not the
top-level `gameVersion`**: that is the build the export *ran against*, this is the build the numbers
were *computed from*, and they come apart in the ordinary case — a user who updates Raid before a
refreshed catalog ships sends the new `gameVersion` with stats from the old catalog. A computed stat
is a snapshot, so without this a stale block is indistinguishable from a fresh one, and a rebalance
invalidates every stored block until each user re-exports. The consumer rule stated in the schema doc
is that a trailing catalog build makes a block **suspect, not wrong** — flag it for re-sync, never
discard it. Logging which catalog loaded answers whoever is debugging the run; this answers the
consumer holding the block months later, which is where the question actually gets asked.

**Absent is not zero, anywhere in that block.** The property is omitted when the copy's level or star
rank could not be read — `Stars` silently falls back to 5, which is fine for a star count but would
feed the growth multiplier — when the level exceeds its rank's cap, and when the catalog predates the
champion. A `0` that *is* present is a real zero: base Accuracy is genuinely 0 on 6,806 of the 7,166
variants.

**The catalog updates without a rebuild**, on the `KnownOffsets` pattern: a copy downloaded to
`%LOCALAPPDATA%\RslCompanion\hero_base_stats.json` beats the one beside the exe when its
`generatedAt` is newer. **One file wins whole; the two are never blended** — unlike offset entries,
which describe one build and merge per field, two base-stat catalogs can be cut from different game
builds, and mixing one's champion stats with the other's growth table yields plausible wrong numbers.
[HeroBaseStatsUpdate.cs](HeroBaseStatsUpdate.cs) validates a served catalog by parsing it with the
same code that would have to read it, and **every failure degrades to the bundled copy silently** —
an export without base stats is an export missing one optional property, never a failed export.
**`Endpoints.HeroBaseStats` is `/api/hero-base-stats/catalog`, and the suffix is load-bearing.** The
bare route serves nothing: RaidTools' `HeroBaseStatsController` answers *per champion* (`/resolve`,
`/meta`) precisely so a browser never fetches 2.2 MB or re-implements the growth rounding. **This app
is the documented exception** — it computes a whole roster on the user's desktop against a live game
process, and writes the file so a later export needs no network at all, so per-champion resolution is
~900 round trips it may not be able to make. `/catalog` exists for exactly this caller.

**The response must keep the producer's top-level keys** (`growth`, `champions`, `statKinds`,
`generatedAt`), because `HeroBaseStatsCatalog.Parse` validates them and the body is then written to
disk verbatim. Extra sibling fields are fine; wrapping the catalog in an envelope the way `/meta` does
breaks this **silently** — the client rejects it, falls back to the bundled copy, and the symptom is
indistinguishable from "the endpoint isn't deployed". A test in RaidTools
(`HeroBaseStatsTests.The_catalog_response_keeps_the_producers_top_level_shape`) pins that shape from
the other side.

A third pair runs the **other way** — it is what the uploader *receives*:
[docs/build-certification-schema.md](docs/build-certification-schema.md) / [.json](docs/build-certification-schema.json)
is the response to `GET /api/extractor/offsets/{gameAssemblyHash}`, the memory map for a game build
this release predates. Same maintenance rule.

[docs/raidtools-schema10-migration.md](docs/raidtools-schema10-migration.md) is the consumer-side
migration guide for the schema 9 + 10 artifact changes, written to be handed straight to an agent
working on RaidTools. It is a **summary of the contract, not part of it** — if it ever disagrees with
the schema pair, the schema pair wins and the guide is what needs fixing.

**Since schema 20 every skill carries `formIndex`, and the producer is the right place for it.** A
transforming champion carries *both* forms' whole skill blocks on every copy, which is why `skills[]`
can hold 10–12 entries for a champion that visibly has five, and nothing else in the payload said
which block was which. Recovering it consumer-side means a catalog join that also honours the
per-skill **ascension span** — ascension *replaces* skills on 336 of the 1,044 playable champions, and
both halves of a swapped pair sit in the same form's list, so a plain membership test credits an
un-ascended copy with a skill it does not have. **The producer never meets that question**: a copy's
`Hero._type` *is* its own ascension variant, so `HeroType.Forms[].SkillTypeIds` read off the live
process is already that copy's kit. Copies whose shared `HeroType` the client never hydrated — the
same ~19% gap that leaves `roleId` null — fall back to the bundled catalog at the copy's own
`ascensionLevel`. **Absent, never 0**, when neither source knows it: 0 is the base form.

[docs/raidtools-skill-attribution.md](docs/raidtools-skill-attribution.md) is a second note of that
kind: how a consumer attributes an owned copy's `skills[].typeId` to a form **at that copy's own
ascension**. Same standing — a summary, never the contract. **Schema 20 supersedes it for current
payloads and does not retire it**, for the reason `heroes[]` outlived its own removal: installs update
opt-in, so pre-20 uploaders keep sending skills with no `formIndex` for a long time, and the consumer
shape is `formIndex ?? <the catalog join>`. It exists because ascension does not only
add skills, it also replaces them (336 of the 1,044 playable champions hold a skill below max
ascension that is gone by max; 374 counts the 38 bosses in too, which is the figure older notes
quote), so a `champions{}.forms[]` holding only the max-ascension kit attributed 97.4% of
owned skills and structurally could not do better. Each skill now carries the ascension span it is
active for, which closes it from the champion's own row.

[docs/raidtools-skill-form-index.md](docs/raidtools-skill-form-index.md) is the schema-20 companion to
it, and the same kind of thing: the prompt for moving RaidTools from deriving the form split to
reading `formIndex`, keeping the derivation as the pre-20 fallback. It names the four touch points on
that side and the trap the field carries — `0` is the base form and is falsy in JavaScript.

[docs/raidtools-mode-progress.md](docs/raidtools-mode-progress.md) is the same kind of prompt for
schemas 25–26: storing and serving the six mode-progress blocks (`classicArena`, `liveArena`,
`doomTower`, `cursedCity`, `grimForest`, `siege`). The part most likely to be missed is the
consumer's partial-feed path, which must not blank a stored block. It also carries the provisional
end-date table until the metadata catalog ships it. Same standing: a summary, never the contract.

[docs/raidtools-arena-leagues.md](docs/raidtools-arena-leagues.md) is the prompt for rendering
`classicArena.leagueId` as the in-game tier ("Gold V") with its badge and a "to next tier" line. It
reads RaidTools' `GET /api/arena-league-index` (metadata type `ArenaLeagueIndex`, uploaded from
`RslCompanionMetadata/exports/arena_league_index.json`) and `assets.rslcompanion.com/arena-leagues/`.
No payload change. Its main trap: the next tier comes from `nextLeagueId`, never from points, because
the game moves players between tiers weekly. Same standing.

[docs/raidtools-grim-forest-map-progress.md](docs/raidtools-grim-forest-map-progress.md) is the prompt
for schema 31's `grimForest.difficulties[].completedSlotIds`. **The owner's decision (2026-09-28): the
Grim Forest tile shows stages completed vs remaining, where every map node counts as a stage.** That is
`completedSlotIds` against the catalog map's node count (403), and never "won / 211". 211 is the game's
whole stage pool, and a fully cleared Hard map is 135 battles on 403/403 nodes. Same standing: a
summary, never the contract.

[docs/raidtools-events.md](docs/raidtools-events.md) is the prompt for schema 33's `soloEvents[]`,
`tournaments[]` and `battlePass`. **These are the one place the payload carries reward *contents*,
deliberately**: event and tournament tables are sent by the server per event and exist in no static
file, so the payload is the only source a consumer will ever have. The Forge Pass's level table *is*
static data and stays out, the same split as Mode progress. **The pass block is `battlePass`, the
game's internal name, and never `forge…`**, because that word already means the forge materials in
`resources[]`. **Schema 38 adds `battlePasses[]`**, one entry per `kindId` (2 = Forge Pass, 3 = Champion
Pass, which the game calls `hero-pass`), each with `startsAt` / `endsAt`. `battlePass` is deprecated and
goes in the first schema released on or after 2027-01-05. The level tables are static data, in
RslCompanionMetadata `battle_pass_index.json`. **Tournaments carry the account's own rank only.** Leaderboards are reachable and are
not read, for the clan-roster reason. The prompt's trap is the partial-feed rule: a present `[]`
means the events ended and must replace what is stored. Same standing: a summary, never the contract.
[docs/raidtools-events-display.md](docs/raidtools-events-display.md) is its frontend step. It puts
the events inside the existing Events & progress tiles, maps `eventPrize` onto the metadata `Prize` so
`prizeChips` draws it, and uses tier **ids** (not thresholds) for claims.
[docs/raidtools-frontier-event.md](docs/raidtools-frontier-event.md) is the prompt for schema 39's
**Frontier Event** (the game's `ConquestEvent`, `soloTypeId` 8). Its map is server-sent per event, so
it rides on the event's `soloEvents[]` entry as `frontier`: outposts, rarity unlock thresholds, reward
slots on the Basic and Explorer tracks, and per-outpost progress. Its traps: an unrevealed outpost has
quest ids but `quests: []`, and quest prototype ids repeat across outposts. Same standing: a summary,
never the contract.
[docs/raidtools-titan-event.md](docs/raidtools-titan-event.md) is the prompt for schema 41's **Titan
Event** (internally a "universal" event, `soloTypeId` 4). Its milestone table is server-sent
(`UniversalEventRewards`, keyed by the in-game "Milestone N" tab) and now rides on `rewards[]` with
`milestone`. **Titan Points are item 10600**, paid as tier prizes by the labelled events and tournaments,
so "where to earn them" is already on the wire and needs no field of its own. The same schema decodes
`prize.randomGemstones`. Same standing: a summary, never the contract.
[docs/raidtools-event-types.md](docs/raidtools-event-types.md) holds the whole `soloTypeId` table
(the game's `GlobalEventSoloTypeId`, 1–8; 5 and 6 are two different summon pools, champion and soul).
**The owner's decision (2026-10-10): RaidTools draws tiles only for types 1 (points), 2 (board) and
4 (Titan)**, using an allow-list so a new type stays hidden. Every type is still stored. Same
standing.

[docs/raidtools-inbox.md](docs/raidtools-inbox.md) is the prompt for schema 40's `inbox`: the
account's in-game Inbox, every reward waiting to be collected, shown per account in RaidTools. The
prize is the events' `eventPrize` shape, and an overflowed artifact also arrives as a full
`artifacts[]` record. **That record is not in the vault** (0 of 62 were), so a consumer must never add
it to the artifact counts. The whole Inbox ships each time: `items: []` is empty, absent is unread.
**`typeId` → title goes through two files.** [docs/inbox-types.json](docs/inbox-types.json) maps it
to a localization key. The game keeps that mapping as a switch in code, not data, so it was read out of
GameAssembly (`extraction/tools/inbox_titles.py`) and checked against the open Inbox. The key resolves in
RslCompanionMetadata `exports/localization_en.json`, the client's whole text table (~31k keys). That
dictionary is the shared one: a later id table should carry keys, not copied text. **`docs/inbox-types.json` is a copy of RslCompanionMetadata `exports/inbox_types.json`**, which Metadata Studio diffs and uploads (type `InboxTypes`, beside `Localization`). Refresh by copying; if the two disagree, the metadata repo is right. Never pair
`InboxTypeId` member names with ids by position (explicit values). No inbox item records a sender. Raid Mail
(`PersonalMessages`) is not exported until its filled shape is seen. Same standing: a summary, never
the contract.

[docs/raidtools-update-data-account.md](docs/raidtools-update-data-account.md) is the prompt for the
site's half of 1.42's mismatch notice: "Update Data" passes the card's in-game id on the launch URI
as `&account=`, and its "click Export account there" message goes, since 1.41 starts the update
itself. Same standing: a summary, never the contract.

[docs/raidtools-gzip-uploads.md](docs/raidtools-gzip-uploads.md) is the prompt for RaidTools to accept
gzip upload bodies (`UseRequestDecompression`). **The uploader sends gzip since 1.48** (6.2 MB → 0.4 MB)
and does not wait for it: a server that can't read the body answers 415 or the model-binding 400
(`application/problem+json`), and `UploadConsolidatedAsync` then resends it plain and stays plain for
that server for the session (`PlainUploadServers`). The controller's own 400s are `{message}` JSON and
are never resent. Same standing: a summary, never the contract.

[docs/raidtools-uploaded-data-and-metadata.md](docs/raidtools-uploaded-data-and-metadata.md) is the
cross-cutting one: how RaidTools joins the payload's ids to its `MetadataType` catalogs, which side
wins (the payload, for anything the account owns), what an unknown id renders as, why version skew
is normal, and that dev and prod each need every catalog uploaded. It also lists what was broken on
2026-09-30: catalogs with no reader (`MasteryIndex`, `RoleIndex`, `ResourceTypes`,
`ArtifactSetTypes`), and frontend name tables kept by hand beside a served catalog. **It is also why
this payload stays ids-only.** A request to "just send the names" gets pointed there. Same standing:
a summary, never the contract.

**The bundled `exports/champion_index.json` is a verbatim copy of
`RslCompanionMetadata/exports/champion_index.json`** — one file, one shape. The slim/full pair this
note used to describe is gone: `types[]` was 89% of the old catalog, folding it into the champion
made the single file smaller than the slim copy had been, and the `--slim-out` flag went with it.
Refresh after a game patch by **copying**, never by a separate export run; if the copy disagrees
with the metadata repo, the metadata repo is right.

It holds **playable champions only**. `boss_index.json` is a separate file under a separate schema
and is deliberately **not** bundled — this path names heroes an account owns, and no account owns a
boss. A boss id falls back to `Template_<id>`, which is correct. `LoadChampionCatalog` reads `name`,
`faction` and `role` and nothing else, so the reshape of `forms[]` did not touch this path. The rule
for both files: `RslCompanionMetadata/docs/champion-index-contract.md`.

They live in this repo precisely because it is public, so consumers can reference them without access
to the private engine. **Nothing the uploader sends now describes anyone but the signed-in user** —
that became true when the clan roster export was withdrawn, and it is a property worth keeping.

**Any change to an emitted JSON must update that pair's two files in the same commit as the code
change** — a new/renamed/retyped field, a new resource id, or even a changed resource *name*. Bump
`schemaVersion` in the JSON Schema plus the "Schema version" line in the `.md`, add a Changelog row,
and state the consumer impact in the commit message and release tag. The contract is only useful if
it is never behind the code.

Note the payload has two fields the engine's own `ConsolidatedProfile` model does not:
`uploaderVersion` and `gameVersion` are stamped on at serialize time by
`MainForm.SerializeWithProvenance`, so engine-level dumps legitimately lack them (the schema marks
them optional for that reason).

## Config

`appsettings.json` (next to the exe):

| Key | Purpose | Default |
| --- | --- | --- |
| `ApiBaseUrl` | RSL Companion API origin when the launch URI names none (see `ApiTarget`) | `https://api.rslcompanion.com` |
| `Endpoints.SyncConsolidated` | Parser sync path for "Update user data" | `/api/sync/consolidated/raw` |
| `Endpoints.BuildCertification` | Memory-map lookup for an uncovered game build | `/api/extractor/offsets` |
| `Endpoints.HeroBaseStats` | Newer champion base-stat catalog for `champions[].baseStats`; nothing serves it yet | `/api/hero-base-stats` |
| `Endpoints.HandoffExchange` | Redeems the launch URI's one-time code for a Firebase custom token | `/api/extractor/handoff/exchange` |
| `Endpoints.Logout` | Revokes the session server-side, for "sign out everywhere" only | `/api/auth/logout` |
| `Endpoints.Feedback` | "Send feedback" dialog; shared with the website's feedback form | `/api/feedback` |
| `Endpoints.ErrorReports` | Opt-in error reports (one log line server-side); 404 = not live yet | `/api/extractor/errors` |

User preferences the app writes back live in `%LOCALAPPDATA%\RslCompanion\settings.json`
([UserSettings.cs](UserSettings.cs)) — *not* in `appsettings.json`, which is install-time config next
to the exe and part of the installer's signed file set.

**Uninstall removes `settings.json` and a downloaded `hero_base_stats.json`, and deliberately
nothing else in that folder.** The answers it
holds are consent — stay signed in, log level, may-we-check-for-updates — and consent should not
outlive the app that asked for it; leaving it meant a reinstall inherited the answers and never
re-asked. Its neighbour `calibrated-offsets.json` stays: it is minutes of scanning per game build,
keyed by build hash so it survives reinstalls and game updates correctly, and no part of the
uninstall's job. A downloaded `hero_base_stats.json` goes for the opposite reason to the one that
keeps the offsets: it is a ~2.2 MB catalog the app *fetched* rather than work the user paid for, and
every install ships its own copy beside the exe — so a reinstall loses nothing and a leftover is only
an orphan. A `dirifempty` entry takes the folder only when that leaves nothing behind.

## Build & release

```
dotnet build RslCompanionUploader.csproj
```

Installer: `installer/setup.iss` (Inno Setup 6). Releases: push a `v*` tag —
`.github/workflows/release.yml` builds (with submodule), compiles the installer, and attaches
it + SHA-256 checksum to a GitHub Release. CI needs the `EXTRACTION_REPO_TOKEN` secret (PAT
with read access to the private extraction repo) to fetch the submodule.

**Dev builds are pre-releases, and production installs never see them.** Tag `v1.2.0-dev.1` (any
`-<label>`) and the workflow publishes a GitHub *pre-release* that is never marked latest. Production
installs read `/releases/latest`, which never returns a pre-release, and get.rslcompanion.com
redirects through the same "latest". So nobody is offered a build they didn't ask for. The exe,
installer and MSIX are stamped with the numeric part (`1.2.0`, since none of them accepts a label).
The full name (`1.2.0-dev.1`) is the informational version, which is what the title bar and About
show and what `ReleaseVersion.Current` reads.

**The dev channel is decided per install, at check time** (`MainForm.UpdateChannelIncludesPrereleases`).
It is on when the session's server is not prod, or Actions ▸ Server picks dev while signed out, or the
running build is itself a pre-release. It reads `/releases` and takes the newest non-draft release
by `ReleaseVersion`, which orders semver-style: `1.2.0-dev.1 < 1.2.0-dev.2 < 1.2.0 < 1.3.0-dev.1`.
So a dev install is offered the next dev build, then the production release it led up to, and on
that build it drops back to the prod channel. Signing in to a dev server re-checks immediately,
because the startup check ran before any session existed. **Never make `/releases/latest` return a
pre-release** (by marking one latest by hand on GitHub). That one flag is what keeps dev builds away
from players.
