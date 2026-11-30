# TODO / follow-ups

What is open across the repos is tracked in [NEXT-SESSION.md](NEXT-SESSION.md). Items specific to
this repo:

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
