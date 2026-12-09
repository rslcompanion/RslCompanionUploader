# RSL Companion Uploader — maintainer handbook

> **Who this is for.** A person or an AI agent (Gemini, Claude, Codex, anything else) that has to
> support this app **without any memory of earlier sessions**. Everything you need to start is in
> this file or linked from it. Nothing here assumes a particular agent's memory or tools.
>
> **How to read it.** Sections 1–3 orient you. Section 4 is the upload process end to end.
> Section 5 is the set of rules, with the reasoning behind each one. Sections 6–9 are runbooks.
> Section 10 is "where do I look for X".
>
> **Rule of precedence.** If this handbook disagrees with a repo's `CLAUDE.md`, the schema pair
> (`docs/export-schema.md` + `.json`) or the code, the **code and schema win, then `CLAUDE.md`**.
> This handbook is a map and a summary of reasoning, and it can be out of date. Fix it when you
> find it wrong.
>
> Written 2026-12-05 against uploader **v1.68.0**, payload **schema 53**, Raid builds **11.75.0 /
> 11.80.0 / 11.85.5** in the shipped catalog (Raid itself is on 11.95.x).

---

## 1. What the system is

RSL Companion (rslcompanion.com) is a website for *Raid: Shadow Legends* players. Players see their
own account — champions, gear, progress — on the site. The data reaches the site through this
**desktop uploader**:

1. The player runs Raid on Windows.
2. The uploader reads the **live Raid process memory** (read-only) through a private extraction
   engine.
3. It builds one JSON document describing that player's own account (the *consolidated profile*).
4. It gzips it and POSTs it to the RSL Companion API, signed in as the player.
5. The API (repo **RaidTools**) stores it and the site renders it, joining ids to game catalogs
   produced by the **RslCompanionMetadata** repo.

The uploader never writes to the game, never automates gameplay, and never sends anything about any
player other than the signed-in one.

## 2. The repositories and how they fit

All checkouts live side by side (on the owner's machine under `D:\Codex\`).

| Repo | Visibility | Role | Branch rule |
| --- | --- | --- | --- |
| `RslCompanionUploader` (this one) | **public** | WinForms + WebView2 desktop app: sign-in, UI, upload, self-update, installer | everything to `main`; release = tag `vX.Y.Z` |
| `RslCompanionExtraction` | private | the extraction **engine**; mounted here as the submodule `extraction/` | commit in the submodule, then bump the pointer here |
| `RslCompanionMetadata` | private | **game** static data (champions, stats, sets, skills, rotations, images, localization) → JSON catalogs uploaded to RaidTools; contains `MetadataStudio` | `main` |
| `RaidTools` | private | the website: .NET 10 API + Angular frontend + MongoDB | **push to `dev` only**; prod moves only through GitHub Actions → *Release to prod* |
| `RSL-game-assets` | private | static images; pushing `master` publishes `publish-root/` to `assets.rslcompanion.com` **with `--delete`** | `master` = production |

Two different kinds of data, two different producers:

- **Account data** (what *this player* has) → the engine → this uploader → `POST /api/sync/consolidated/raw`.
- **Game data** (what the *game* contains: names, base stats, set bonuses, reward tables) →
  RslCompanionMetadata → `/admin/metadata` in RaidTools.

The payload is deliberately **ids only**. Names come from the metadata catalogs. A request to "just
send the names" is answered by
[raidtools-uploaded-data-and-metadata.md](raidtools-uploaded-data-and-metadata.md).

### Engine and metadata share one low-level library

`extraction/Core/RslCompanion.MemoryCore.csproj` (process attach, IL2CPP class/instance resolution,
offset catalog) is shared by the engine and by RslCompanionMetadata. The metadata repo references
**only** MemoryCore, never the account engine. Core is intentionally *not* its own repo: offsets move
on every game patch and a third repo would make every fix a three-way submodule bump.

### Public / private split

This repo is public, **and stays public (owner's decision, 2026-12-07)**. The app cannot be
code-signed, so its trust rests on anyone being able to read what an app that reads game memory and
holds a sign-in token does, and to check a release against this repo (`.sha256`, build
attestation). Making it private would also break every installed copy's update checks and installer
downloads, which go to this repo's GitHub releases without signing in. Do not reopen this without the
owner. The engine is private and optional at build time:

- With `extraction/` checked out, the build defines `EXTRACTION` and the app can read the game.
- Without it the app still builds and runs; extraction code is behind `#if EXTRACTION` and the
  update button is hidden.
- The engine ships as a **NativeAOT DLL** (`RslCompanionEngine.dll`), never as managed assemblies
  (they decompile to near-source). Never ship its `.pdb`. [Engine.cs](../Engine.cs) is the only
  bridge: a C API that answers in JSON, ABI-version checked.

**Never document engine internals (memory offsets, class walks, scan techniques) in this public
repo.** They belong in the engine repo — see its `docs/RESEARCH-HANDBOOK.md`.

## 3. The game, as far as this project is concerned

- Raid is a **Unity IL2CPP** game. Code is native in `GameAssembly.dll`; type names, field names
  and field offsets exist at runtime and in `Raid_Data\il2cpp_data\Metadata\global-metadata.dat`
  (metadata **v39** since Unity 6.3).
- A game **build** is identified by **SHA-256 of `GameAssembly.dll`**, not by the version string.
  Every memory map ("offsets") is keyed by that hash.
- Raid patches roughly monthly. A patch can move field offsets. The engine resolves most things **by
  class and field name at runtime**, so many patches need nothing; the rest are handled by the
  build-coverage flow (section 7).
- Static game data also exists **on disk**: the client caches its whole static dataset per build
  (MessagePack + LZ4, ~27 MB decoded) under
  `%LOCALAPPDATA%Low\Plarium\Raid_ Shadow Legends\static-data\...`. RslCompanionMetadata reads it with
  the game closed. Account data is never on disk; it is only in memory.
- Some data is **server-side only**: battle XP maths, rotation maps for Cursed City / Grim Forest,
  event reward tables. The client only holds what the server sent for the current period.
- Rotations: Cursed City and Grim Forest rotate every 30 days, Doom Tower every 30 days (global),
  Live Arena on a 42-day cycle (28-day season + 14-day pre-season). All game settings times are
  **UTC**.

Vocabulary that trips people up (game-internal name → UI name):

| Internal | In the game UI |
| --- | --- |
| `Hero`, `HeroType` | champion, champion type (the payload says `champions[]`; the `*HeroId` join keys keep the game's word) |
| `DoubleAscend` | Awakening (and Blessings) |
| `FoggyForest` | Grim Forest |
| `Alliance` | Clan |
| `ConquestEvent` | Frontier Event |
| "universal" event | Titan Event |
| "threeline" event (`soloTypeId` 2) | path events (Hero's Path, Wicked Path…) — the **title changes each run; match on the type** |
| "bingo" event (`soloTypeId` 3) | Deck of Fate |
| Observatory | the Great Hall's location tab (`areaBonuses[]`) |
| Bronze / Silver / Gold Mastery Points | basic / advanced / divine mastery scrolls |

## 4. The upload process, end to end

This is what happens when a player presses **Update user data**, or when the website's *Update Data*
button launches the app.

### 4.1 Startup (before any click)

1. [Program.cs](../Program.cs) starts the message loop; it does **no** authentication.
   [SingleInstance.cs](../SingleInstance.cs) makes sure one process owns the window; a second launch
   forwards its URI over a named pipe and waits for a one-byte ack.
2. [Forms/MainForm.cs](../Forms/MainForm.cs) opens immediately, signed-out. The whole UI is one
   WebView2 page ([Forms/AppShell.cs](../Forms/AppShell.cs)); `MainForm` is the backend and pushes a
   single view-state to the page. The page posts back a fixed set of actions (`export`, `signIn`,
   `signOut`, `refresh`, `openUrl`, `installUpdate`, `logDetail`, `copyLog`, `feedback`, `menu`,
   `removeAccount`, `window`, `chrome`).
3. `RestoreSessionAsync` runs on Load: redeem a launch code if the process was started from a
   `rslcompanion-extractor://` link, else restore a saved session if the user opted in.
4. A **status poll** watches the Raid process: not running / running / account readable. When it
   sees a build that neither the shipped nor the local catalog covers, it starts the build-coverage
   flow (section 7).
5. If the user opted in, the update checker runs once now and hourly after.

### 4.2 Sign-in (always the real browser)

1. Sign In opens [SignInPanel](../Forms/SignInPanel.cs): an explanation, the stay-signed-in choice,
   and a button. **Nothing launches until the user clicks.**
2. The default browser opens `/connect-extractor`. The site mints a **one-time code (~60 s, single
   use, only its hash stored server-side)** and launches `rslcompanion-extractor://sync?code=…`
   (optionally `&api=<origin>`, `&intent=update`, `&account=<in-game id>`).
3. Windows starts the app (or the running app receives it through the pipe).
   [Auth/ExtractorHandoff.cs](../Auth/ExtractorHandoff.cs) redeems the code for a Firebase **custom
   token**; `signInWithCustomToken` gives this install its own refresh token.
4. `&api=` is checked against an **exact allow-list** ([ApiTarget.cs](../ApiTarget.cs)). A session
   belongs to one environment (API + site + Firebase project) for life.
5. Persistence is opt-in ([Auth/SessionProtection.cs](../Auth/SessionProtection.cs)): `None`
   (default, nothing on disk), `WindowsAccount` (DPAPI), `WindowsHello` (DPAPI + TPM-backed key).

### 4.3 Reading the game (the engine)

Off the UI thread, `MainForm` calls the engine through [Engine.cs](../Engine.cs):

1. **Attach** to `Raid.exe`, hash `GameAssembly.dll`, look the build up in:
   the session cache → the user's `%LOCALAPPDATA%\RslCompanion\calibrated-offsets.json` → the shipped
   `extraction/Core/known-offsets.json` (the last two merge per field, local wins).
2. **Find the live account** (`User` object with a `UserGameData` child, validated by class name and
   by liveness — the client replaces its user graph mid-session).
3. **Read each phase** (account, resources, champions, artifact vault, relics, gemstones, guardians,
   clan id + name, progress, events, inbox …). Engine console lines arrive through a callback;
   [MainForm](../Forms/MainForm.cs) `LogEngineLine` logs them at *detail* level and turns phase
   markers into plain-language progress lines (`PhaseProgress`).
4. Typical read time: **~1 s** (0.7–1.2 s since 1.50.2). A new Raid build may pay one 3–4 s class
   search once.

### 4.4 Validate, then upload

1. **Validate**: the profile must carry a parseable positive account id. The **name is not
   required** (new players have none; the engine sends "Player &lt;id&gt;"). The engine itself
   refuses the misreads that matter (empty roster, all-zero inventory).
2. **Serialize** with provenance (`SerializeWithProvenance` adds `uploaderVersion`, `gameVersion`).
3. **Who holds this account?** If this profile does not own the in-game id, ask the server
   (`GET /api/accounts/{id}/holder`) and, if needed, ask the user: *Move it to my profile*, *Just
   update it* (default), or Cancel; or *Take it back* (Cancel default) during a 7-day reclaim window.
   **Never send `?move=true` without that explicit yes.** A failed holder lookup → upload without
   moving (always safe).
4. **Upload**: gzip (6 MB → ~0.4 MB), `POST /api/sync/consolidated/raw`. If the server can't read
   gzip (415 or a model-binding 400) the app resends plain and stays plain for that server for the
   session.
5. **Interpret the answer** (`UploadResult` in [Api/RslCompanionApiClient.cs](../Api/RslCompanionApiClient.cs)):

| Server answer | Meaning | Counts as a "rejection"? |
| --- | --- | --- |
| 2xx | stored; may say `migration`, `updatedAnotherProfile`, `reclaimed` | resets the counter |
| 401 with Firebase revoke codes | session ended on the server (signed out elsewhere) → app signs out, keeps a resume request | no |
| 403 | environment/permission refusal (`Forbidden`) | no |
| 409 | ownership rule refusing (one record per game account) — shows the server's sentence | no |
| 429 with `code: "upload-limit"` | daily per-account cap (default 5/UTC day) — `LimitReached` | no |
| 429 with empty body | request-rate limiter (120/min/user) — `Throttled`; **auto-retried once after 65 s** | no |
| other 4xx/5xx | rejected | yes — **2 in a row triggers a non-silent update check** |

6. Reload the accounts grid. One "Update timing" line (detail level) splits the time into read /
   serialize / upload / reload. Since 1.50.2 the **server's import is the larger share**; read that
   line before blaming the engine.

### 4.5 What the payload contains

Defined by the contract pair [export-schema.md](export-schema.md) + [export-schema.json](export-schema.json)
(schema 53). Top level: account, resources, `champions[]` (with skills, masteries, awakening,
`baseStats`, stat breakdown), the whole artifact vault (`artifacts[]` / `accessories[]`), relics,
gemstones, faction guardians, Great Hall (`affinityBonuses[]`, `areaBonuses[]`), `clanId` +
`clanName`, mode progress (arena, Doom Tower, Cursed City, Grim Forest, siege, clan bosses), events,
tournaments, battle passes, inbox, energy, XP boosts, `baseStatsCatalog`, provenance.

Static id tables shipped beside it for consumers: [role-names.json](role-names.json),
[artifact-enums.json](artifact-enums.json), [relic-enums.json](relic-enums.json),
[inbox-types.json](inbox-types.json), [event-actions.json](event-actions.json).

## 5. Rules, and the reasoning behind them

These are decisions the owner made, usually after something went wrong. Each one has a "why"; keep
the why when you are tempted to change the rule. **"MUST NOT" items are not open for re-litigation
by an agent.** Raise them with the owner instead.

### 5.1 Consent and privacy (the strongest rules)

- **MUST NOT send data about anyone but the signed-in player.** The clan roster export was removed
  for this reason (clanmates never installed the app or agreed). The roster is technically reachable
  and costs nothing to read; that is irrelevant. Tournaments carry the player's own rank only;
  leaderboards and siege opponents are not read. Do not bring any of it back.
- Persistence, auto-update checks and similar are **opt-in, asked once, revocable**. A default must
  never decide on the user's behalf by silence.
- **Error reports are opt-in** (1.70). The first failure asks *Always / Just this once / No*, nothing
  is sent before the answer, and Actions → Send error reports automatically changes it. A report
  carries versions, the build hash prefix and the scrubbed technical error, **never account data** (no
  ids, names, memory values, export, emails or tokens; user paths become `%USERPROFILE%`). Check any
  new field against that rule. Details: [CLAUDE.md](../CLAUDE.md), "Error reports".
- Uninstall removes `settings.json` (consent answers) and a downloaded catalog, nothing else.
- Diagnostics (detail log lines, the engine's on-disk log) are **admin-only** (`role: "admin"`
  claim); for everyone else detail lines are dropped, not hidden.

### 5.2 Security

- **Sign-in is always the user's real browser.** An embedded WebView2 sign-in was built, tested and
  abandoned (Google/Microsoft refuse embedded consent; popups have no opener; stale cached script).
  Do not rebuild it, do not read the browser's session, do not add a password form.
- **The launch URI carries a one-time code, never a token.** URIs become process arguments that any
  local process and EDR logs can read. `rt=` (old refresh-token parameter) is intentionally refused.
- **`ApiTarget` allow-list is exact-match.** Never replace it with prefix/contains matching.
  `https://api.rslcompanion.com.evil.example` and `https://api.rslcompanion.com@evil.example` are the
  first test cases. A refused `api` sends nothing and never falls back to prod.
- Permission lives on the server (RaidTools). The client's gates are UI only; a 403 is the real
  stop. Do not move authorization decisions into the app.
- **One record per game account; moving it is the user's decision.** Whoever can sign in to the game
  account (i.e. can produce a fresh read of it) can claim it; history grants nothing. Never add a
  reclaim that skips the game read.

### 5.3 Data correctness (the "confident wrong answer" family)

Most real bugs in this project were **plausible-looking wrong data**, not crashes. Hence:

- **Absent ≠ zero ≠ empty.** `null` means "not known"; `0` is a real value; `[]` on a list that can
  never be empty (champions, a champion's skills) means **a failed read**. Never coalesce. `roleId`
  `0` is Attack, `null` is unknown; `factionId` `0` *is* unknown — the two cannot share a helper.
  `formIndex` `0` is the base form and is falsy in JavaScript.
- **Validate before trusting.** A calibration that reads garbage is refused before it can be written
  to a catalog that is trusted forever. An extraction without an account id is not uploaded.
- **Ids are bound by explicit rules, never by declaration order** (enum values, event actions).
  Unknown id = unknown, never guessed.
- **Computed fields say where they came from** (`baseStatsCatalog` names the catalog build). A stale
  computed block is *suspect*, not wrong.
- **A partial feed must not blank stored data**, but a present `[]` for "events that ended" must
  replace it. Each consumer prompt doc states which.

### 5.4 Contract discipline

- **Any change to an emitted JSON updates the schema pair in the same commit**: field
  added/renamed/retyped, new resource id, even a changed resource *name*. Bump `schemaVersion` in the
  `.json` and the "Schema version" line in the `.md`, add a Changelog row, and state consumer impact
  in the commit message and release notes.
- **Renames are two-step** (emit both, consumer moves, drop the old) — `heroes[]` → `champions[]`
  took schema 16 and 17. Emitting only the new name would silently empty the server's roster.
- Installs update opt-in, so **consumers keep fallbacks for old uploaders for a long time**.
- `docs/raidtools-*.md` files are **prompts for the consumer side**, written to hand to an agent
  working in RaidTools. They are summaries, never the contract; the schema pair wins.

### 5.5 User experience

- **Messages inform, in one sentence, and stop.** No "to do X, do Y" follow-ups unless the owner
  asks (e.g. the account-mismatch notice was cut to its first sentence).
- Every user-facing menu path says **`Actions → …`** (not Help).
- The update banner downloads and verifies the installer itself (SHA-256 file in the release). It
  never opens the GitHub release page (six assets, one of them an un-installable self-signed MSIX);
  dead ends link `get.rslcompanion.com`. Nothing installs until the user restarts or quits.
- A website button's launch runs the export only when it says so (`intent=update` or `account=`);
  `/connect-extractor` is a sign-in, never an upload.
- An account mismatch (site asked for A, Raid is on B) is **reported, never blocked**.
- Clicking the Shared/Not shared switch opens the site; the app never changes sharing itself.

### 5.6 How to reason before changing something (checklist)

1. Read the repo's `CLAUDE.md` section for the area — it records *why*, including approaches that
   were tried and abandoned. Search it for the feature name before designing.
2. Ask: does this send anything about another person? Does it decide something by default that the
   user didn't choose? Does it widen what a web page can make the app do?
3. Ask: if this read is wrong, does it fail loudly or produce plausible data? Prefer loud.
4. Ask: does this change the wire? Then schema pair + changelog + consumer prompt.
5. Ask: is this account data (engine) or game data (metadata repo)? Put it in the right place.
6. Verify against the live game or a real export, not only by reasoning. Many notes in these repos
   exist because a confident theory turned out wrong.

### 5.7 Lessons that cost the most

Each of these was learned by shipping the mistake.

- **An event with an optional listener is a place to lose data.** The single-instance pipe raised
  forwarded launches to whoever subscribed. Only the sign-in panel did, so a signed-in window dropped
  them silently for months. Anything carrying a single-use value needs exactly one owner, plus a queue
  for when that owner isn't ready.
- **A 404 from a lookup can mean the route was never built.** The memory-map endpoint answered 404
  for two months and every caller read it as "nothing published yet". Check that the server has the
  route before reading a 404 as an answer.
- **One account's holdings are not the game's structure.** A doc once claimed the Great Hall's
  location stats vary by location; it had read one player's *purchases*. Every location declares the
  same eight, which is why both tables ship the whole declared grid.
- **A negative result from a scan is worth exactly as much as the scan's coverage.** Four times a
  scan said "not there" because its stride, region cap or value filter skipped what it looked for.
- **A field that gates other fields must be resolved by name, never left to calibration.** An
  unresolved `Hero._type` silently cost faction, role and type id for an entire roster.
- **Verify a computed column on data that can actually disagree.** The flat-vs-percentage
  bug passed a cell-for-cell check against the client, because every cell that could have exposed it
  was blank on the test account.

## 6. Build, test, release

```powershell
git submodule update --init          # needs access to the private engine
dotnet build RslCompanionUploader.csproj
dotnet test tests/RslCompanionUploader.Tests
```

- Building the native engine needs the **MSVC x64 build tools + a Windows SDK** (see README). The
  `BuildNativeEngine` target takes ~25 s and is skipped when no engine file changed.
- **Releases:** push a tag `vX.Y.Z` on `main`. `.github/workflows/release.yml` builds with the
  submodule (secret `EXTRACTION_REPO_TOKEN`), runs tests in Release, compiles the Inno installer
  (`installer/setup.iss`), downloads and verifies the WebView2 bootstrapper, and attaches installer +
  `.sha256` to a GitHub Release. A release takes ~2–3 minutes.
- **`get.rslcompanion.com` needs no per-release action.** Cloudflare 301s it to GitHub's
  `releases/latest/download/RslCompanionAccountDataExtractor-Setup.exe`, and GitHub resolves
  "latest" itself. So every release must keep attaching the **unversioned** `-Setup.exe` beside the
  version-stamped one (which is what the update banner downloads, with its `.sha256`).
- `vX.Y.Z-dev.N` tags make GitHub *pre-releases* (never "latest"). The channel exists but is
  **parked/untested**; while the site is pre-launch the owner ships plain `vX.Y.Z`. Never mark a
  pre-release as latest by hand: it would also redirect `get.rslcompanion.com` to it.
- Engine change → commit in `extraction/` and **push the private repo first** (CI fetches the
  submodule commit with `EXTRACTION_REPO_TOKEN`, so an unpushed pointer fails the release) → commit
  the submodule pointer here → tag.
- Compiling the installer locally needs `installer\redist\MicrosoftEdgeWebview2Setup.exe` first (CI
  downloads it; see the note in `setup.iss`). ISCC stops with an explanation without it.
- The `gh` CLI may not be on PATH on the owner's machine; it is at
  `C:\Program Files\GitHub CLI\gh.exe`. In Claude Code's auto mode, `gh pr merge` needs a
  `Bash(gh pr merge:*)` allow rule in `.claude/settings.local.json`, which the agent can't add itself.

## 7. Runbook: a new Raid patch

What happens automatically for players, and what maintainers do.

**Automatic (in the app):** the status poll finds an uncovered build → asks the server for a
published memory map (`GET /api/extractor/offsets/{hash}`, opt-in prompt) → installs it locally →
else runs the local calibration scan (~35–50 s, validated before saving). If the uploader is known
to be outdated, the scan waits for the update instead. Two failed setups of one build in a session →
"a new version is needed" notice + an update check. *Actions → Set up this Raid version* forces it.

**Maintainer steps** (in order; skipping one leaves a plausible stale surface such as
`Template_<id>` names or missing portraits):

1. Start Raid on the new build, sign in, open the uploader, let it calibrate (or *Actions → Set up
   this Raid version*). An admin then runs *Actions → Publish memory map for this Raid version* so
   other players get it from the server, **signed in to prod**: the action publishes to the session's
   own server, and the first try (2026-10-09) went to dev by mistake.
2. In the engine, fold the calibration into `Core/known-offsets.json` (`KnownOffsets.Export`; keeps
   the newest 3 builds). Run a full export and compare against the previous one.
3. In RslCompanionMetadata, open **MetadataStudio → Quick sync**: check game data against **Dev**,
   upload changes; then the same against **Production**.
4. Studio → *Copy new images* → push `RSL-game-assets` `master` (copy additively; never wipe and
   regenerate — `--delete` would remove live images the launcher no longer has on disk).
5. RaidTools Compendium snapshot: `dotnet run -- export-compendium` in `RaidTools.Api`, commit to
   `dev`, owner releases to prod.
6. Copy the re-cut `champion_index.json` and `hero_base_stats.json` from
   `RslCompanionMetadata/exports/` into `extraction/exports/` (a **copy**, never a separate run),
   commit the engine, bump the submodule here, tag a patch release.

Details live in RslCompanionMetadata `docs/HANDBOOK.md` and the engine's `docs/RESEARCH-HANDBOOK.md`.

## 8. Runbook: adding a new field to the payload

1. Find the data in the game (engine `docs/RESEARCH-HANDBOOK.md`: name-first, verify against the
   game screen).
2. Decide: account data (engine + payload) or game data (metadata catalog, payload carries only ids)?
3. Implement in the engine (`extraction/Extractors/…`, model in `extraction/Models/`, register in
   `ExportJson` — no reflection serialization in the native build).
4. Update `docs/export-schema.md` + `.json` in the **same commit**; bump schema; changelog row.
5. If an enum/id table is involved, ship or update a `docs/*.json` table, with how each value was
   verified.
6. Write a `docs/raidtools-<feature>.md` prompt for the consumer side (storage, partial-feed rule,
   traps).
7. Verify on a live export; release.

## 9. Troubleshooting

| Symptom | Look at first |
| --- | --- |
| "Update banner is broken" / download fails | Antivirus (Avast on the owner's machine) touching the fresh `.exe`. `%LocalAppData%\RslCompanionUploader\update\` (`%TEMP%\RslCompanionUploader\update\` on versions up to 1.68) shows whether the download ran; it is emptied at the next start. Reproduce the download in PowerShell; if PowerShell succeeds, it's AV. |
| Installer's taskbar icon is generic | Avast CyberCapture virtualizing the first run (blue frame, "Avast CyberCapture" tab). Not an icon bug; the real fix is signing. |
| Account tile green but export fails | stale/dead `User` object (game signed out elsewhere, or graph replaced mid-session) — engine liveness checks; see engine CLAUDE.md. |
| Zero heroes / zeros everywhere after a patch | a re-discovered offset was wrong; compare `calibrated-offsets.json` with the shipped catalog; never trust a calibration that wasn't validated. |
| Slow update | the "Update timing" line: since 1.50.2 the server import usually dominates. |
| Upload 429 | `upload-limit` = daily cap (server message says when it reopens); bare 429 = rate limiter, auto-retry once. |
| Site shows empty data on dev | test dev at `https://dev.rslcompanion.com`, not the `*.pages.dev` address (CORS). |
| Website "Update Data" says the app didn't respond | the app must redeem the code within ~60 s; check single-instance forwarding and the log. |
| The site's buttons start a dev build | a local build registers `rslcompanion-extractor://` (HKCU) to its own exe on every start. Start the installed app once to take it back. |
| A local run behaves like an old version | `bin\Debug\` can hold a stale `net10.0-windows\` beside the real `net10.0-windows10.0.19041.0\`. Check the `LastWriteTime` of the exe you ran. |

## 10. Where to look for X

| Question | File |
| --- | --- |
| Why does the app do X? | [CLAUDE.md](../CLAUDE.md) (search the feature name) |
| Exact payload field meaning | [export-schema.md](export-schema.md) |
| What the app receives for an uncovered build | [build-certification-schema.md](build-certification-schema.md) |
| How RaidTools should consume a feature | `docs/raidtools-*.md` |
| How payload ids join to names | [raidtools-uploaded-data-and-metadata.md](raidtools-uploaded-data-and-metadata.md) |
| Engine behaviour, layouts, traps | `extraction/CLAUDE.md`, `extraction/docs/RESEARCH-HANDBOOK.md` (private) |
| Game catalogs, Studio, patch workflow | RslCompanionMetadata `README.md`, `docs/HANDBOOK.md` (private) |
| Server side | RaidTools `AGENTS.md`, `CLAUDE.md`, `docs/` (private) |
| Open work | [TODO.md](../TODO.md) (uploader + engine); RaidTools `TODO.md` (site) — check `git log` before trusting either |

### Working rules for any agent

- Several sessions/agents may work in these repos at once. **Check `git log` and `git status`
  before trusting any "current state" note**, and never discard uncommitted work you didn't make.
- Commit only when asked. Uploader: `main`. RaidTools: `dev`, never `main`.
- Never put secrets, tokens, or a player's personal data into commits, logs, URLs or issues.
- When you learn something non-obvious, **write it into the repo's docs** (this handbook,
  `CLAUDE.md`, or a findings doc), not only into your own memory. Other agents cannot see your memory.
