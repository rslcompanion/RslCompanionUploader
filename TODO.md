# TODO / follow-ups

Open work for the uploader and its engine. **Check `git log` before trusting an item**: several
sessions work in these repos at once. How things work and why: [docs/HANDBOOK.md](docs/HANDBOOK.md).
Other backlogs: RaidTools `TODO.md` (the website: launch, legal, GDPR, the Data Protection key
rotation) and RslCompanionMetadata `TODO.md` (game catalogs).

## Code signing

Releases are unsigned. SmartScreen warns, and Avast has locked a freshly downloaded installer and
virtualized setup's first run (CyberCapture). `release.yml` already has the signing step; it runs
only once the Azure Trusted Signing secrets are set (`signcfg`, keyed on `AZURE_CLIENT_ID`).

## Checks nobody has done by hand

- **WebView2 bootstrap** on a machine without the runtime (a clean Windows 10 VM): setup should
  install it per-user and the page should come up.
- **Avast and the native engine.** `RslCompanionEngine.dll` ships unsigned since 1.48.0. Check that
  an export runs and nothing is quarantined.
- **No managed engine left behind.** An upgrade from 1.47.x or older should leave no
  `RslCompanion.Extraction.dll` / `RslCompanion.MemoryCore.dll` in the install folder
  (`[InstallDelete]` in `installer/setup.iss`).
- **gzip upload.** With Details on (admin), a 1.48+ upload's sync line should say "sent gzip".
- **Website sign-in uploads nothing.** Sign in on the site with the app closed: since 1.48.1 only a
  launch with `intent=update` or `account=` uploads.
- **`unlockedRewardIds`** (schema 42, a path-event cell opened with a key) is unit-tested only: no
  cell had been opened with a key when it shipped. Check it on a live export when one is.
- **The `-dev` pre-release channel has never been used.** The first `vX.Y.Z-dev.N` tag is its test
  (CLAUDE.md, "Dev builds are pre-releases").

## Event data still to confirm

- **On-screen checklist** at the end of `extraction/docs/events-findings.md`: summon pool 55 vs 40,
  tournament claims, Forge Pass level.
- **Path-event points not yet seen on a path event**: Champ Chase, Soulstones, Champion Training and
  Artifact Enhancement (event 4453, read live on 2026-10-09, scored only shards and artifact drops).
  During the next path event that scores them, compare its `scoring` with
  `extraction/tools/EventProbe --appmodel --rules <eventId>` and the game's rules screen.
- **Action ids 52, 55 and 61** have no `GlobalEventAction` member in
  [docs/event-actions.json](docs/event-actions.json) (`member: null`). Bind each by evidence when an
  event that scores it runs, never by the enum's declaration order.
- **`GlobalEventInfo.MaxPointsPerDay`** (`int?`) is not exported. It was unset or 0 on every event seen
  up to 2026-10-10. If an event sets it, exporting it is a schema change (pair + changelog row).

## Decide: make this repo private before the public rollout? (added 2026-11-30)

Preparation for users outside the current circle starts soon. Before that, write up the full impact,
benefits and drawbacks of making `rslcompanion/RslCompanionUploader` private, then decide. Settle it
**before** the rollout: making the repo private later breaks every install already in the field (see
the first item below).

Known so far, to confirm and complete in the write-up:

**What breaks or has to move**
- **Update checks.** `UpdateChecker` calls `api.github.com/repos/rslcompanion/RslCompanionUploader/releases/latest`
  (and `/releases` for the dev channel) without authentication. On a private repo both answer 404, so
  every installed copy stops finding updates, silently. Releases would need a public home
  (a public releases-only repo, the RSL Companion API, or assets.rslcompanion.com) **and a release that
  points the checker there must ship while the repo is still public**.
- **Installer downloads.** The update banner downloads the `…-Setup-<v>.exe` and its `.sha256` from the
  release's assets. Private release assets need a token, so in-app updates fail. Check where
  get.rslcompanion.com redirects; if it is GitHub's `releases/latest/download/…`, first-time installs
  break too.
- **Build provenance.** The release workflow publishes a GitHub attestation, and the release notes
  tell users to verify the build with `gh attestation verify`. Check whether attestations work on
  private repos on the current GitHub plan, and that outsiders can verify them.
- **CI cost.** Actions minutes are free on public repos and metered on private ones. Windows runners
  count double, and every release builds the NativeAOT engine.
- **Public docs.** RaidTools and other consumers read `docs/export-schema.*`, `docs/*-enums.json`,
  `docs/inbox-types.json` and the `raidtools-*.md` prompts from here. CLAUDE.md says they live here
  *because* the repo is public. They would need another public home, or consumers would need repo access.
- **CLAUDE.md** describes a public repo / private engine split throughout. It needs rewriting to
  match whatever is decided.

**What making it private would gain**
- It hides the app's own code: sign-in handoff, API routes and payload handling, update and install
  logic. The memory-reading code is already private (`extraction/`), and it ships as a native DLL.
- It hides the payload contract and the account-data docs from anyone browsing.
- It makes it harder to copy the app or to build a look-alike uploader against the API.

**What it would cost beyond breakage**
- Trust. A public repo lets players and antivirus vendors see what an app that reads game memory and
  holds a sign-in token actually does. The "verify this build came from this repo" promise needs a
  public repo.
- Little real secrecy: the API routes and the payload are visible in network traffic, and the shipped
  exe can be decompiled.

**Middle options to weigh**
- Keep the repo public and keep it as it is: only the engine is private, which is the current design.
- Make the repo private but publish releases and docs from a separate public repo or from rslcompanion.com.
- Move the update feed to the RSL Companion API so it no longer depends on GitHub at all.

**Done when:** there is a written recommendation with the migration steps and their order, and the
owner has decided.
