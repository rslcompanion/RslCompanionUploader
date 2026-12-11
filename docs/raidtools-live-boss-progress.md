# Store and show the account's Abyss Devourer progress (schema 54)

Consumer-side prompt for **RaidTools**, written to be handed straight to an agent: paste it into a
Claude Code session opened on that repo.

It is a *summary*. [`export-schema.md`](export-schema.md) / [`.json`](export-schema.json) are the
contract (section **"`liveBoss` — the Abyss Devourer"**, Changelog row 54); where this file disagrees
with them, they win, and this one is stale and should be fixed. The game-data side (the boss, stages,
chest brackets, rating rules) is [`raidtools-abyss-devourer.md`](raidtools-abyss-devourer.md) and
RslCompanionMetadata `exports/live_boss_index.json`.

---

## What changed on the producer

Uploader **v1.71.0 (schema 54)** adds one top-level object, `liveBoss`, and four resource ids. Today
`ConsolidatedJsonSyncAdapter` deserializes into a class without `liveBoss`, so **it is dropped on
import** until this lands. The resource ids need no code: they arrive in `resources[]` like any other.

A real payload (12.00.0, the first raid week):

```jsonc
"liveBoss": {
  "keys": 2,
  "nextKeysAt": "2026-12-15T13:00:00Z",
  "lastProcessedRotation": 1,
  "lastProcessedRaid": 1,
  "highestUnlockedDifficulty": 3,
  "difficulties": [
    { "difficulty": 1, "bestDamage": 4217549, "bestTeamDamage": 7065903,
      "raids": [ { "raid": 1, "keyScore": 10, "keysUsed": 1 } ] },
    { "difficulty": 2, "bestDamage": 3086715, "bestTeamDamage": 4289089,
      "raids": [ { "raid": 1, "keyScore": 10, "keysUsed": 1 } ] }
  ]
}
```

| Field | Meaning |
|---|---|
| `keys` | Abyss Keys held (resource 8). **Not** in `resources[]`. Absent when unread |
| `nextKeysAt` | next key refill, UTC |
| `lastProcessedRotation` / `lastProcessedRaid` | the newest rotation / raid (week) the server has settled for this account |
| `highestUnlockedDifficulty` | 1 Easy, 2 Normal, 3 Hard, 4 Brutal; unlocked = id ≤ this |
| `difficulties[].bestDamage` | the account's own best damage in one battle |
| `difficulties[].bestTeamDamage` | the best team total in one of its battles: what the chest brackets score |
| `difficulties[].raids[]` | per raid week: `keyScore` (rating points from keys, a number) and `keysUsed` |

New resources: **4210–4213 Fanged Tentacles** (Rare, Epic, Legendary, Mythical), the Devourer's relic
material. Starstone (4000) was already sent.

## What to build

1. **Store it** on the account snapshot beside `clanBosses`, as one nullable object (a new
   `LiveBossProgress` with the fields above). No new collection is needed.
2. **Serve it** with the account's other mode progress (wherever `clanBosses` is served).
3. **Show it** on the account's Events & progress page as an "Abyss Devourer" tile: keys held / 3
   (`settings.maxKeys` in the catalog) and the refill time, then one row per difficulty with the best
   team damage and the **chest tier it reaches**, looked up in the catalog's
   `difficulties[d].brackets` (`minDamage ≤ bestTeamDamage ≤ maxDamage` → `chestTier`). Locked
   difficulties (id > `highestUnlockedDifficulty`) are shown greyed, never omitted.
4. **Name the four resource ids** if the site keeps a hand table of resource names. Better: read them
   from the resource catalog, since the payload is ids-only (see
   [`raidtools-uploaded-data-and-metadata.md`](raidtools-uploaded-data-and-metadata.md)).

## Rules that make this need care

1. **Absent means "not read", never "none".** Every pre-54 payload omits `liveBoss`, and a 54 payload
   omits it when the read could not be validated (and on Raid builds before 12.00.0). Store null, and a
   later feed that omits the block **must not blank** one a previous feed stored. Inside the block,
   `keys` and `nextKeysAt` follow the same rule.
2. **A present block replaces the stored one whole.** `difficulties: []` is real: no battle yet. A
   difficulty missing from the array has no record; it is not "keep the old one".
3. **`lastProcessedRaid` is not "this week".** It is what the server has settled, and it lags the
   running raid. Compute the current rotation and raid from `settings` in `live_boss_index.json`
   (`firstRaidStartsAt` and the raid durations), and match `raids[].raid` to it. A `raids[]` entry for
   an older raid is history, not this week's score.
4. **`bestTeamDamage` is a sum, and that is all it is.** The payload never says who the teammates were,
   by design (the account's own numbers only, the same rule as the clan roster). Do not try to recover
   or display a team.
5. **Fanged Tentacles have no history before schema 54.** Earlier exports dropped ids 4210–4213, so an
   older snapshot without them is not a zero balance. Do not draw a trend line through it.
6. **Difficulties 5 and 6 exist as stages (16019005/6) with no name in the game.** If one ever appears
   in `difficulties[]`, label it by its stage level from the catalog, never invent "Nightmare".
7. **`keyScore` is a number, not an integer.** The game stores a double. Today's values are whole, but
   do not type the field as `int`.

## Done when

A dev upload from v1.71.0 shows the tile with the right keys, the refill time, and per difficulty the
best team damage and its chest tier, and a following upload from an older uploader leaves it as it was.
