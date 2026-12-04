# Plan: write only what changed on "Update user data"

Status: **plan, nothing built.** Written 2026-12-04. Same standing as the other `raidtools-*.md`
notes: a brief for work in RaidTools, never part of the payload contract.

## The bottleneck is the database, not the upload

| Step | Time | Source |
|---|---|---|
| Read the game | 0.6–1.4 s | engine logs, 2026-12-04 |
| gzip 6 MB → ~0.4 MB and POST | well under 1 s | `UploadConsolidatedAsync` diagnostic line |
| **Server import** | **11–12 s** | RaidTools `docs/import-performance.md` (dev, 2026-10-21) |

The import rewrites the whole account every time: ~880 heroes, ~6,170 artifacts, ~400 relics,
~600 gemstones, ~160 souls, about 7.5 MB of BSON. Atlas M0 moves ~1 MB/s per connection, and the
API (Cloud Run, GCP) talks to a cluster on Azure. Then the import deletes the previous snapshot's
rows (`purge-previous`, 2–3 s). A typical re-sync changes a few dozen to a few hundred of those
rows.

So the saving comes from **the server writing only changed rows**. Making the *uploader* send only
changed items would save almost nothing: the body is already 0.4 MB and reads in under 0.2 s.
That is phase 3 below, and is probably not worth doing.

## Phase 0: measure the churn first (no code change in the import)

Each consolidated account on dev already has two copies to compare: the `active` snapshot and the
`backup`. They are two consecutive uploads whenever the outgoing one was certified. An admin-only
script/endpoint counts, per collection, rows that were **added / removed / changed / unchanged**
between them, keyed by `OriginalId`. Run it over the real accounts.

- If the typical upload changes under ~10% of rows, continue.
- If heroes change on almost every upload (`HeroPower` and `statBreakdown` move whenever gear or
  the Great Hall changes), heroes still win little. Artifacts are 6,000 of the rows and are the
  ones that matter.

## Phase 1: rows carry a validity range instead of one snapshot id

Today every row has `AccountSnapshotId`, and a snapshot is "every row with my id". That is why
an unchanged artifact has to be rewritten. Re-parenting unchanged rows to the new id does not
work, because the outgoing snapshot is often **kept as the backup with its rows**, so both
snapshots must see the same rows.

New shape: per game account, a snapshot gets a sequence number `Seq` (1, 2, 3…). Every child
row (`heroes`, `artifacts`, `relics`, `gemstones`) gets:

- `FromSeq`: the first snapshot it belongs to
- `ToSeq`: the first snapshot it **no longer** belongs to (`null` = still current)
- `ContentHash`: a hash of the mapped document, without `_id`, `SyncedAt`, `FromSeq`, `ToSeq`

A row belongs to snapshot `S` when `FromSeq <= S.Seq && (ToSeq == null || ToSeq > S.Seq)`.

### The import, with a delta

1. Read the current rows' `{_id, OriginalId, ContentHash}` only (projected, ~300 KB for 6,000
   artifacts instead of 6 MB).
2. Map the payload as today, hash each mapped document, compare by `OriginalId`:
   - **same hash** → untouched. No write. This is the 95% case.
   - **different hash** → close the old row (`ToSeq = new`) and insert the new row
     (`FromSeq = new`).
   - **in the payload, not in the database** → insert (`FromSeq = new`).
   - **in the database, not in the payload** → **deleted in game**: close it (`ToSeq = new`).
3. The writes: one `UpdateMany` per collection for all closed ids (`_id $in [...]`) and one
   `InsertMany` for the new and changed rows. Kilobytes, not megabytes.
4. Activate exactly as today (the swap). Readers of the old snapshot still see the rows it had,
   because the closed rows' `ToSeq` is the new `Seq`. Readers of the new snapshot see the new rows.
   Nothing is visible until the swap, the same guarantee as now.

### Deleted items in game

The full payload stays, so **absence is still the signal**. That is the main reason not to send
deltas from the uploader. An artifact the player sold or used up as fodder, or a champion they
fed, is simply not in the export. The import finds its row has no match and closes it.

- It disappears from the active snapshot at the swap, the same moment it does today.
- The **backup still has it**, because the backup's `Seq` falls inside the closed row's range.
  Reverting to the backup restores it, as today.
- The row is physically deleted only when no retained snapshot (active, backup, any pending one)
  can see it: `purge` = delete rows whose `[FromSeq, ToSeq)` contains no retained `Seq`. That is
  a few dozen rows per upload, not 7,500, so `purge-previous` drops from 2–3 s to near zero.
- A champion fed and an identical one pulled the next day have different `OriginalId`s, so it is
  one close and one insert, never a silent "unchanged".

### When to fall back to a full write

Write everything with `FromSeq = new` (today's behaviour, just tagged) whenever the diff can't be
trusted:

- first import of the account, or no current rows
- the profile changed: a move, a reclaim, an update into another profile's copy (rows carry
  `FirebaseUid`)
- duplicate `OriginalId`s in the payload
- a non-consolidated sync method

### What has to change in RaidTools

- `SyncManager`: the diff and the closed/inserted writes, `Seq` on `AccountSnapshot`, the new
  purge rule, and `DiscardPendingSnapshotAsync` (undo = delete `FromSeq == new` rows, reopen
  `ToSeq == new` rows).
- **Every reader that filters child rows by `AccountSnapshotId`.** About 20 sites: Dashboard,
  Inventory, Roster, Migration (the holder check reads another profile's heroes),
  `SavedSnapshotService`, the admin user view, `StartupMaintenance` and the maintenance entries.
  Put the filter behind one helper, `RowsOf(snapshot)`, then change it in one place.
- Indexes: `(AccountId, FirebaseUid, FromSeq, ToSeq)` on each child collection, and drop the four
  unused `(FirebaseUid, AccountId, …)` ones while there.
- Migration of existing data: give each active and backup snapshot a `Seq`, and its rows
  `FromSeq = Seq, ToSeq = Seq + 1` (backup) or `ToSeq = null` (active). Archived snapshots
  already have no rows.
- Concurrency: two uploads of the same account at once must not both build on the same `Seq`.
  Allocate the new `Seq` with a conditional update on the account (compare-and-set), and let the
  loser do a full write or retry.
- Souls (~160, no instance id) and the resources document: keep rewriting them whole. They are
  small.
- A changed mapping (a new field on `ArtifactDocument`) changes every hash, so the first upload
  after that deploy rewrites everything once. That is correct, not a bug.

### Expected result

`write-snapshot` 5–7 s → under 1 s, `purge-previous` 2–3 s → ~0. One extra projected read
(~0.3–0.6 s on M0). The import should go from **11–12 s to roughly 2–4 s** on the same cluster.
This is an estimate until phase 0 gives real churn numbers and phase 1 is measured with the
existing `StepMs` laps.

## Phase 2: proof

- Tests: unchanged payload writes 0 rows; one sold artifact closes 1 row; one upgraded artifact
  closes 1 and inserts 1; revert to the backup shows the sold artifact again; a failed write
  phase leaves the active snapshot exactly as it was; a move falls back to the full write.
- On dev: compare `StepMs` before and after on the same account, and diff every reader's output
  (roster, vault, relics, dashboard) between a full-write snapshot and a delta snapshot of the
  same payload. They must be identical.

## Phase 3: the hybrid — the uploader compares, the server only writes

The uploader holds the server's per-row hashes and works out the delta itself. The server
receives only the changed items, an id list for each collection, and the base it was computed
against. **It still needs phase 1**: the range model is what avoids the writes. The hybrid moves
the comparison, and the read it needs, off the upload path.

### What it saves over phase 1

- The projected hash read (~0.3–0.6 s on M0) leaves the upload. It happens when the profile
  loads, while nobody is waiting.
- The body goes from ~0.4 MB to tens of KB, and the server parses ~100 items instead of ~8,000.
- Expected: phase 1's ~2–4 s → roughly **1.5–3 s**. That's real but smaller than phase 1's own
  gain, which is why it comes after phase 1, not instead of it.

### The flow

1. **Profile load** (`LoadAccountsAsync`, or the first time an account is matched to the running
   game): `GET /api/accounts/{id}/manifest` →
   `{ seq, mappingVersion, hashes: { champions: {id: h}, artifacts: {...}, accessories: {...},
   relics: {...}, gemstones: {...} } }`. About 7,500 × (id + 8-byte hash) ≈ 90 KB. Kept in
   memory per game account and per server.
2. **After an accepted upload** the response returns the new `seq`. The uploader already knows
   the hashes it just sent, so it updates its copy without downloading again. One download per
   session per account, often none after that.
3. **Update user data**: read the game as today; hash each item; compare with the manifest.
4. `POST /api/sync/consolidated/delta` with:
   - `baseSeq`, `mappingVersion`
   - the top-level sections exactly as today (account, resources, Great Hall, progress, events,
     inbox, guardians…): they are a few hundred KB and are not row collections
   - for each row collection, **only the changed and new items**, plus **`ids[]`: every id the
     account has now**
5. The server checks `baseSeq` is still the active snapshot's `Seq` (compare-and-set). Then it
   applies the delta with phase 1's writes.
6. **Any mismatch → `409 {code: "delta-base-stale"}` → the uploader sends the full payload to
   today's endpoint at once**, in the same click. Mismatches include another device or the website
   having uploaded since, a backup revert, a deploy with a new `mappingVersion`, or no manifest.
   The full path never goes away and is always correct.

### Deleted items, in the hybrid

The changed items alone can't say what was deleted, so **every delta carries the full id list**
per collection. ~7,500 ints is ~30 KB raw, ~15 KB gzipped. The server closes every current row
whose id is not in the list, exactly as phase 1 closes rows missing from a full payload.

- A list of removed ids only would be smaller and is fragile. The uploader would be asserting
  what the server holds, and one wrong assumption leaves a sold item on the site for good. The
  full id list says what *exists*, so the server reconciles against its own rows and can't
  drift.
- An empty id list for champions is refused, the same as an empty `champions[]` today (the
  never-empty invariant).
- Count checks (`HeroCount`, `ArtifactCount`, the reconciliation counters) read the id list's
  length, not the number of items sent.

### Traps that only the hybrid has

- **The hash must be over the payload item, not the server's mapped document.** The uploader never
  sees the mapped document. Define the hash as the first 8 bytes of SHA-256 over the item's
  compact UTF-8 JSON, exactly as the engine emits it. The server hashes the raw bytes of each
  array element it receives on a *full* upload. Pin parity with a test on each side using the same
  fixture. **Decide this in phase 1** (store the payload-item hash, not a mapped-document hash), or
  phase 1's hashes can't be reused and every row is rewritten once when the hybrid ships.
- **A mapping change on the server no longer shows up in the hashes.** With mapped-document
  hashes, a new field on `ArtifactDocument` changed every hash by itself. With payload-item hashes
  it doesn't. Bump `mappingVersion` whenever `SyncManager`'s row mapping changes, and refuse
  deltas against an older one, so the next upload is full.
- **Fields the server derives from another part of the payload.** An unchanged item isn't sent,
  so the server can't re-derive those fields for it. Today:
  - `IsFactionGuardian` comes from `factionGuardians[]` as well as the hero
    (`guardianHeroIds.Contains(h.Id) || h.IsFactionGuardian`). A champion that becomes a guardian
    without changing anything else would keep a stale flag.
  - `EquippedHeroId` falls back to the hero→artifact map for feeds that don't state the wearer on
    the artifact. The consolidated feed does state it, so this one is safe for this endpoint.
  - Fix: the engine emits every such field on the item itself, and the server stops deriving it
    for the delta path. Or the uploader folds the inputs into the item's hash. Audit the mapping
    for any other cross-section lookup before shipping.
- **Uploader schema bumps change hashes.** A new field on artifacts makes every artifact
  "changed" once. That's a one-time full-size delta, which is correct.
- **Cases that stay on the full endpoint:** first import, any upload that asks to move or reclaim,
  any account held by another profile (the holder check's evidence compares *all* champions), and
  `PlainUploadServers`-style fallback when the server has no `/delta` route yet (404 → full).

### Contract and docs

A separate endpoint (`/api/sync/consolidated/delta`) leaves `docs/export-schema.*` exactly as it
is. The full payload stays the contract, and everything that reads it (backups, saved snapshots,
consumers) is untouched. The delta body gets its own schema pair
(`docs/delta-upload-schema.md` / `.json`), with the same rule: it changes in the same commit as
the code.

### Recommendation

Build phase 1 first, then measure. Add the hybrid only if the remaining ~2–4 s is still a
complaint. Its gain is about a second, and the cost is a second endpoint, a hash-parity contract
between two repos, and the derived-field audit.

## Status (2026-12-04)

**Phase 1 is built on RaidTools branch `delta-import` (from `dev`), not committed, not deployed.**
RaidTools `docs/import-performance.md` ("Ranged rows") describes what shipped. No uploader change.

**It hashes the mapped document, not the payload item, against the recommendation above.** The
server only receives the payload as a deserialized DTO. Getting each item's exact bytes would mean
re-reading the body as raw JSON beside the DTO, and that would pin the server to the engine's
serializer before anything needs it. The mapped hash also catches the derived fields
(`IsFactionGuardian`, the wearer) and mapping changes by itself, so phase 1 needs neither
`mappingVersion` nor the audit. **Cost:** if the hybrid is ever built, the server must also store a
payload-item hash per row. The first upload after that deploy fills it in by rewriting every row
once, the same as a mapping change. Nothing else is lost.
