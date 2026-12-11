# RaidTools: the Abyss Devourer in the Codex (live boss, Raid 12.00.0)

A prompt for an agent working in the RaidTools repo (backend + frontend). It is a **summary of the
contract, not part of it**. If it ever disagrees with `RslCompanionMetadata/exports/live_boss_index.json`
or `RslCompanionMetadata/tools/export-live-boss-index.mjs` (whose header documents every key), those
win and this is what needs fixing. **The account upload is unchanged**: this is game data, not
account data.

---

## Where things stand (done, on `dev`)

Raid 12.00.0 added the **Abyss Devourer**, a co-op "live boss": 3 players, 2 champions each,
against one boss (type **28020**) flanked by **Devouring Eyes** (type **28030**, one per affinity).
The game calls the mode `LiveBoss`, area id **16**.

These are already uploaded to dev and drawn by the Codex snapshot (`export-codex`, commit
`84b182c9`), with no RaidTools code change:

- **Area page** `/areas/abyss-devourer` and **boss page** `/bosses/abyss-devourer`: kit (Tentacle
  Lash, Abyssal Glare, Adaptable Membrane, From True Beyond, plus the shared boss passives) and one
  encounter row per difficulty with full stats. The Devouring Eye is its minion.
- **Relics** 95–102 in a new group "Devourer" (relic super group 9, group 13).
- `StageEncounterIndex`: stages 16019001–16019006. Stages 1–4 are named Easy / Normal / Hard /
  Brutal. **Stages 5 and 6 have no difficulty name in the game yet** (levels 320 and 350); the text
  "Nightmare" exists but is not tied to a stage. Label them by level, never invent a name.

What the site does **not** have yet is everything about the mode around the boss. That is the new
catalog below.

## The new catalog: `live_boss_index.json`

Cut by MetadataStudio (row "Live boss index (Abyss Devourer)") from the client's static data,
written to `RslCompanionMetadata/exports/live_boss_index.json`. One small file (~57 KB), one mode.
Shape, abridged:

```jsonc
{
  "generatedAt": "2026-12-11T…Z", "gameVersion": "12.00.0", "source": "static-data bh.",
  "areaId": 16, "name": "Abyss Devourer", "bossTypeId": 28020, "eyeTypeId": 28030,
  "settings": {
    "requiredLevel": 37, "partySize": 3, "championsPerPlayer": 2,
    "maxKeys": 3, "keysPerBattle": 1, "maxBotsInParty": 2,
    "turnTimeLimitSeconds": 10, "draftTimeoutSeconds": 300,
    "firstRaidStartsAt": "2026-12-10T08:00:00.000Z",
    "raids": [ { "raidNumber": 1, "durationMinutes": 7350, "resetMinutes": 150, "raidsPerRotation": 4 },
               { "raidNumber": 2, "durationMinutes": 9930, "resetMinutes": 150, "raidsPerRotation": 4 } ],
    "ratingMilestonePoints": { "1": 1, "2": 3, "3": 6, "4": 10 }, "ratingWeekCoefficients": [10, 8, 6, 4]
  },
  "difficulties": [
    { "difficulty": 4, "name": "Brutal", "stageId": 16019004, "bossTypeId": 28020,
      "declaredHp": 18069232, "u": 1268460,
      "brackets": [
        { "bracket": 1, "minPercent": 14.94, "maxPercent": 34.31, "minDamage": 2700000,  "maxDamage": 6200000,  "chestTier": 10 },
        { "bracket": 4, "minPercent": 91.31, "maxPercent": null,  "minDamage": 16500000, "maxDamage": null,     "chestTier": 13 }
      ] }
    // Easy, Normal, Hard, Brutal (4 brackets each)
  ],
  "chests": [
    { "tier": 13, "name": "Prestige Chest",
      "contents": { "picks": 9, "slots": [
        { "type": 55, "typeName": null, "rolls": 1, "options": [
          { "weight": 30, "count": 160, "reward": { "kind": "resource", "id": 4000, "name": "Starstone" } } ] },
        { "type": 53, "rolls": 5, "options": [
          { "weight": 100, "count": 1, "reward": { "kind": "item", "id": 24313, "name": null,
                                                    "internalName": "LiveBoss_ArtifactChest_13" } } ] },
        { "type": 58, "rolls": 1, "options": [
          { "weight": 70, "count": 1, "reward": { "kind": "championFragments", "typeId": 10880, "name": "Krateion the Inkseer" } } ] }
      ] } }
    // tiers 1–13, Novice … Prestige
  ],
  "eyeSkills": [
    { "elementId": 1, "element": "Magic", "skills": [
      { "skillTypeId": 9000111, "name": "Bolt Of Magic", "description": "Deals 50,000 (Easy), …", "w": 60, "a": 3 } ] }
    // Magic, Force, Spirit: 7 skills each, 21 in all
  ]
}
```

### What each part means, and the traps

- **Damage brackets are the chest table.** One battle's team damage on a difficulty falls into a
  bracket, and the bracket's `chestTier` is the chest the party gets. Below bracket 1's `minDamage`
  pays nothing. `maxDamage: null` is "Over N Damage", the game's own wording
  (`l10n:live-boss/last-range-chest-condition#label`). Tiers overlap across difficulties on purpose:
  Easy's top bracket and Normal's bottom one both pay tier 4. **Show `minDamage` / `maxDamage`**; the
  `…Percent` fields are the stored source (percent of `declaredHp`), kept for audit.
- **`declaredHp` is the game's number, prefer it for display.** The encounter index *computes* HP from
  stats and gets Brutal 1 HP high (18,069,233 vs 18,069,232, a fixed-point rounding edge). The
  encounter rows can stay as they are, but where the page states the boss's HP per difficulty, use
  `declaredHp`.
- **Unidentified fields ship raw, never renamed.** `difficulties[].u` (~7% of HP), and
  `eyeSkills[].skills[].w` / `.a` (they look like a draw weight 60/30/10 and a cost 3/6/12, but
  that is not verified). Don't label them in the UI. If one has to show, say "unknown".
- **Chest contents use the same `FlexibleReward` decode as `ModeRewards`** (same `slots` / `options`
  / `reward.kind` shape), so reuse whatever renders those chests. (RaidTools had no component that
  draws a chest's slots with weights: `chestChips` in `core/mode-rewards.ts` lists distinct options
  only. The Codex reuses its `optionChip` naming and draws the slots itself.) Things new here:
  - **Slot `type` 53–58 have `typeName: null`**: they are past the end of the game's known
    reward-type enum. That only names the roll group, not what it pays. Group by `type` and don't
    print the type.
  - **Items 24301–24313 / 24321–24333 have `name: null` and an `internalName`**
    (`LiveBoss_ArtifactChest_N`, `LiveBoss_RelicCraftMaterialDrops_N`). They are nested chests the
    game opens into gear and relic materials. Render them as "Gear chest" / "Relic material chest"
    by `internalName` prefix, and never print the raw `internalName`.
  - **Resource 11100 is Bitter Eye, not Fanged Tentacles.** An earlier version of this note guessed
    Fanged Tentacles. The game's `ResourceTypeId` enum (global-metadata.dat, 12.00.0) names 11100
    `TalentTree_Core_Opener`, a talent-tree resource ("Used to unlock Core & Power Pins"), which the
    game calls Bitter Eye; schema 55 ships it in `resources[]` (see export-schema.md). Fanged Tentacles
    are the relic craft materials 4210–4213 (`RelicCraftMaterial_LiveBoss_Rare` … `_Mythical`), paid
    inside the nested relic-material chests. Take the name from the account-resource catalog, never
    hardcode it.
  - Champion fragments of **Krateion the Inkseer** (10880) are in every chest tier, but in tiers
    1–10 slot 58 also has an option the decoder could not read (`reward: { "kind": "unknown" }`,
    weight 70 at tier 1 falling to 10 at tier 10). It is probably "no fragment", but that is not
    verified: show it as "Unknown reward", never as nothing or a guess.
- **Eye skills are keyed by affinity, and the binding was checked.** Key 1 holds "Bolt Of Magic",
  2 "Bolt Of Force", 3 "Bolt Of Spirit"; the exporter fails (exit 3) if that ever stops holding.
  Draw the affinity with the site's existing affinity icons. The players' chat lines call them red,
  blue and green Eyes, but which colour is which affinity is not in the data, so don't print colours.
- **Skill descriptions carry the game's rich-text tags** (`<color=#1ee600>[Keen Sight]</color>`).
  Render them through the same pipe the skill pages use for skill descriptions.
- **Raid schedule.** `firstRaidStartsAt` is UTC. Each raid in `raids[]` lasts `durationMinutes`,
  then `resetMinutes` of downtime. Whether raid 1 and 2 alternate, and what a "rotation" of 4 means
  on the calendar, is **not verified**: show the first start and the durations, and do not compute a
  countdown until someone has checked it against the game.

## What to build

### Backend

1. **New `MetadataType.LiveBossIndex`**, uploaded on `/admin/metadata` from
   `exports/live_boss_index.json`. Copy the `ArenaLeagueIndex` pattern end to end (model, service,
   admin tile, cache stamp, `CatalogVersions` entry, tests). Validate on upload that `difficulties`,
   `chests` and `eyeSkills` are non-empty and every bracket's `chestTier` exists in `chests`. Store the
   producer's shape; extra fields must be tolerated, because unidentified keys may get names later.
2. **`export-codex`**: when the active `LiveBossIndex` revision exists, write it into the Codex
   snapshot as `data/live-boss.json` (one file; it is small) and note its revision in `meta.json`
   like the other catalogs. No API endpoint is needed for the Codex, since the snapshot is static.
   Skip the file, with an `EXPORT:` line saying so, when no revision is uploaded.
3. Upload it to dev, then run `export-codex`.

### Frontend (the Codex)

On **`/bosses/abyss-devourer`** (and linked from `/areas/abyss-devourer`), when `live-boss.json` is
present, add three sections under the existing kit and encounters:

1. **How it works**: party of `partySize` players × `championsPerPlayer` champions, `keysPerBattle`
   Abyss Key per battle (`maxKeys` max), unlocks at level `requiredLevel`.
2. **Rewards by damage**: one table per difficulty, with rows of damage range → chest name. A chest
   name opens its contents: slots in `type` order, each option with its weight and count. Reuse the
   mode-reward chest component.
3. **Devouring Eye skills**: three columns, one per affinity, each skill's name and description.

Encounter rows 5 and 6 keep their level, with no difficulty name.

## Upload checklist (owner)

- RslCompanionMetadata: `tools/export-live-boss-index.mjs` and `exports/live_boss_index.json` are
  committed. Once RaidTools has the type, set the Studio row's RaidTools type to `LiveBossIndex` (it
  is `null` now, so Studio shows the diff but no upload button), add it to `RaidToolsTypes`, then
  Quick sync to dev, check, then prod.
- After a patch that changes the mode, re-cut it. It reads the static data with Raid closed or open.
