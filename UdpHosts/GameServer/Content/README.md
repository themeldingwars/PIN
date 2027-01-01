# Server content

Everything the game server places in the world that the 1962 client never shipped, because Red 5's servers kept it: deployables, outposts, melding perimeters, encounters, NPC spawns and so on. It's an overlay on the client's static DB (SDB) and refers to it by SDB ids.

## Layout

```
schemas/<kind>.schema.json   one JSON schema per kind of content
schemas/common.schema.json   data types the schemas share, e.g. vector3, quaternion and id
spawn-tables/<family>.json   spawn tables, shared by every zone, e.g. brontodons.json
creature-pools/<family>.json the creatures that attack in an area, by role, e.g. centauri.json
wave-plans/<family>.json     when an encounter's attackers come and in which groups, e.g. thumper.json
zones/<zone id>/<kind>.json  what a zone has of that kind, a missing file means none
zones/<zone id>/zone.json    settings of the whole zone, a missing file or field means the defaults
```

The kinds so far:

- `deployables`: deployables that are there when the zone starts
- `outposts`: outposts with their spawn points
- `meldings`: melding perimeters
- `encounters`: what runs in the zone, LGV races and melding repulsors so far, the `type` field says which
- `regions`: where NPCs spawn, each with a shape (a circle or a polygon), a spawn table and how many groups it keeps alive

A spawn table lists groups with a weight, e.g. a herd of a Herdmaster and three to five Brontodons. A spawn picks one group and spawns all of its members, the group respawns once all of them are dead. Table ids are unique across the files in `spawn-tables`, since regions and thumper waves refer to tables by id only. A group's `style` says how its members behave together: a `herd` shares a home and drifts around it, `solo` members each keep the spot they spawned at. `spread` is how far they spread around their home, `leash_distance` how far they chase someone from it, `assist_distance` how close the others have to be to a member that gets hit to join in and `attacks_on_sight` whether they start fights or only fight back, the style's defaults when left out. A table with `activated_by` is what an ability's ActivateSpawnTable command spawns next to its caster, e.g. a Herdmaster calling for help or a lair that bursts open. A table without a `level` gives a lair's creatures the levels of the nearest outpost. A lair placed under `deployables` comes back five minutes after it's gone.

A creature pool lists the creatures that attack in an area by role, e.g. Centauri Ticks as `basic`, the ones that come along as `extra` and a Shield Crawler as `heavy`, each with how many come and how often it's picked. A wave plan says when an encounter's groups come and which roles they're made of, in stages: the last stage whose time has come sends the group, e.g. a batch of Ticks with an extra every 30 s give or take 5 and a heavy group every third time from 60 s on, and an optional `boss` group comes once. The pools' counts are those of thumpers of scale 0.8 to 1.0, the server makes the groups bigger for larger thumpers and smaller for the Stock ones, and `max_alive` holds back new groups while that many attackers are alive. A thumper runs the plan `thumper` against the pool of the region it stands in, or the zone's when no region names one, and spawns nothing without a pool. A group the pool lacks a role for is skipped, so the same plan works for creatures without a heavy one. Pool and plan ids are unique across their files.

`zone.json` holds the defaults of the zone's regions under `population`: `activation_radius`, how close a player has to come to a region's edge for it to fill (300 m), and `despawn_after_seconds`, how long it keeps its NPCs after the last player left (180 s). A region can override both, and `creatures` names the zone's creature pool, a region can name its own. Everything else about spawning, the tick rate and how members find a spot, stays in the code.

## Rules

- **Ids** are lowercase letters and digits with dashes, e.g. `ne-brontodon-01`, and unique within their file. Where the game itself uses a number, the entry keeps it, outposts for example, since the client and RIN refer to them by id.
- **Vectors** are `[x, y, z]`, orientations are quaternions `[x, y, z, w]`.
- **Ranges** such as a count or the respawn time are `[min, max]` with both ends included, or a single number.
- **`notes`** instead of comments. The files are written by tools (the Shared.Content library, the replay import, Anvil), and those don't keep comments.
- **`source`** says where an imported entry came from, e.g. a replay or capture entity. Set **`edited`** to `true` when you change an imported entry, a re-import then leaves it alone.
- The schemas make Rider and VS Code complete fields and flag mistakes while you type, through the `$schema` at the top of every file.

## Trying changes

Set `WatchContent` to `true` and `ContentPath` to this folder in the `GameServer` section of `appsettings.json`, then the game server reloads a zone whenever one of its files changes. Without `ContentPath` it reads the copy in the build output, which doesn't see your edits. Deployables, regions, spawn tables and the population settings in `zone.json` change in the running game right away, the other kinds only after a restart. A file with problems is logged and the zone keeps what it had.

In the game, `regions` lists the spawn regions near you with what's alive in them, and `region_respawn <id>` spawns a region's groups anew. A region only has NPCs while a player is within its activation radius.

## Checking

`dotnet test` in the repository loads and validates every zone.
