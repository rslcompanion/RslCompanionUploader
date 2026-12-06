# TODO / follow-ups

Open work for the uploader and its engine. **Check `git log` before trusting an item**: several
sessions work in these repos at once. How things work and why: [docs/HANDBOOK.md](docs/HANDBOOK.md).
Other backlogs: RaidTools `TODO.md` (the website: launch, legal, GDPR, the Data Protection key
rotation) and RslCompanionMetadata `TODO.md` (game catalogs).

## Code signing: not available, parked (2026-12-07)

Releases are unsigned, and the owner cannot get a signing certificate for now. SmartScreen warns, and
Avast has locked a freshly downloaded installer and virtualized setup's first run (CyberCapture). The
signing step in `release.yml` stays in place and runs once the Azure Trusted Signing secrets are set
(`signcfg`, keyed on `AZURE_CLIENT_ID`). Until then, the public repo, the version info on every
binary and the `.sha256` + build attestation on each release are what make the app look trustworthy.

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
