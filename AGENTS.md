# Agent instructions — RslCompanionUploader (public repo)

Applies to any coding agent (Gemini CLI, Codex, Claude Code, Copilot …). You have **no memory of
earlier sessions**; everything durable is in this repo's files.

## Read first, in this order

1. [docs/HANDBOOK.md](docs/HANDBOOK.md): the system map, the upload process, the rules and why they exist, runbooks.
2. [CLAUDE.md](CLAUDE.md): the detailed per-feature decisions (despite the name, it is for every agent).
   Search it for the feature you are touching before you design anything.
3. [docs/export-schema.md](docs/export-schema.md): the payload contract.
4. Working on the engine (`extraction/`, private submodule)? Its `AGENTS.md`, `CLAUDE.md` and
   `docs/RESEARCH-HANDBOOK.md` apply there.

## Non-negotiable rules

- **This repo is public.** Never add engine internals (memory offsets, class walks, scan techniques),
  secrets, tokens or any player's personal data.
- **Never send data about anyone but the signed-in player** (no clan rosters, leaderboards, opponents).
- **Sign-in stays in the user's real browser.** No embedded sign-in, no password form, no reading the
  browser's session. The launch URI carries a one-time code, never a token.
- **`ApiTarget` allow-list is exact-match.** Never prefix/contains.
- **Never send `?move=true` without the user's explicit yes** in the move dialog.
- **Any change to the emitted JSON updates `docs/export-schema.md` + `.json` in the same commit**
  (bump `schemaVersion`, add a changelog row).
- Absent ≠ 0 ≠ empty. An empty roster or empty skills list is a failed read.
- User-facing messages: one sentence that informs, no "to do X, do Y". Menu paths say `Actions → …`.

## Workflow

- Build: `dotnet build RslCompanionUploader.csproj`; test: `dotnet test tests/RslCompanionUploader.Tests`.
- Branch: everything to `main`; a release is a `vX.Y.Z` tag (CI builds the installer).
- Commit only when the owner asks. Check `git log`/`git status` first: other agents may be working
  here. Never discard changes you did not make.
- Learned something non-obvious? Write it into `docs/HANDBOOK.md` or `CLAUDE.md`, not only into your
  own memory.
