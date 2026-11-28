# Mnemosyne pipe protocol (shared spec)

Single source of truth for the Ariadne ↔ Mnemosyne IPC. Referenced by both
`D:\Dev\Ariadne\PLAN.md` and `D:\Dev\Mnemosyne\PLAN.md` (milestone 5). Version this file;
breaking changes bump `protocol` in the hello response.

## Transport

- Named pipe `\\.\pipe\mnemosyne`, byte mode, one client per server stream instance
  (server should allow several instances — every game client in the fleet connects).
- **Newline-delimited JSON**: one request or response object per `\n`-terminated line,
  UTF-8, no BOM. No binary frames in v1 — mesh payloads are handed off as file paths
  (single-machine deployment). The envelope reserves `data` for future inline bytes
  (base64) so remote support is additive.

## Service lifecycle (verified 2026-08-24)

The service is a plain console app, but nobody should have to remember to start it — so
Ariadne starts it. The contract that makes that safe:

- **Single instance, machine-wide.** The service holds `Global\MnemosyneService`; a second
  launch prints `another Mnemosyne service is already running` and exits 0 without touching
  the pipe. *Verified: four simultaneous launches → exactly one survivor.*
- **Discovery.** On every run the service stamps its own exe path into
  `%APPDATA%\Mnemosyne\service.path`. Ariadne reads that file when its configured path is
  empty, so rebuilding or moving the service needs no plugin config change. A machine that
  has never run the service has no marker — Ariadne logs a one-line hint instead of guessing.
- **Autostart trigger.** Ariadne probes `File.Exists(\\.\pipe\mnemosyne)` before connecting
  (named pipes are real entries in the filesystem namespace, so this is exact and free — it
  beats eating the 2 s connect timeout to discover the same thing). Missing pipe → launch,
  rate-limited to one attempt per 30 s, serialised across game clients by
  `Global\MnemosyneServiceLaunch`. The connect still fails that cycle; the existing backoff
  retry picks it up. Config: `AutoStartMnemosyne` (default on), `MnemosyneServicePath`
  (empty = use the marker).
- **Observability when hidden.** An autostarted service has no console window, so it tees
  everything it prints to `%APPDATA%\Mnemosyne\service.log` (truncated per run).
- **Restart is transparent.** Killing the service leaves clients with zombie pipe handles;
  they drop on the next request timeout and reconnect — no plugin reload needed.

## Envelope

Request: `{ "id": <int>, "op": "<name>", ...op fields }`
Response: `{ "id": <same int>, "ok": true, ...result }` or
`{ "id": <int>, "ok": false, "error": "<message>" }`

`id` is client-chosen and echoed verbatim; clients may pipeline. Server must answer every
request, in any order. Unknown `op` → `ok:false`.

## Operations (v1)

### `hello`
→ `{ ok, protocol: 1, app: "mnemosyne"|"mnemosyne-stub", version: "<semver>", meshVersion: 25,
     exePath: "<absolute path>", builtAt: "YYYY-MM-DD HH:MM:SSZ" }`
Client sends first; use to gate features and detect the stub. `exePath`/`builtAt` (added
2026-09-20) name which *build* is answering — the exe the process started from and that file's
write time — so a stale staged service is visible instead of silent: this machine ran a service
built 2026-09-12 for a week while every in-process check passed, and only the live pipe knew.
Older services omit both fields; treat their absence as "unknown", never as a fault. The service
prints the same line at start-up, so `%APPDATA%\Mnemosyne\service.log` always names what is
running, and Ariadne warns when the answering build is not the one the marker points at.

### `listZones`
→ `{ ok, zones: [ { cacheKey, version, customization, size, mtime } ] }`
Everything the cache index holds. `cacheKey` is the vnavmesh filename stem
(`{bg}__{filter:X}__{festivals}__{sgs}`), `version` the serializer version from the header,
`customization` the header's per-zone customization counter, `mtime` ISO-8601 UTC.

### `zoneStatus`
`{ cacheKey }` → `{ ok, status: "cached"|"missing"|"stale"|"building", version, customization }`
`stale` = present but header version ≠ current `meshVersion` (or unreadable).
`building` = a server-side build for this key is running; `progress` is 0..1 (see below).

`recapture?: string` (spec'd 2026-09-30), only with `cached`: a live capture would change the served
mesh, and why. The builder has a revision number. Each mesh the service writes records the revision
it was built with, in `<file>.rev`; vnavmesh's files and older files have none and count as 0. The
field is set when a builder fix since the file's revision applies to this zone. So far there is one:
revision 2 leaves out collision boxes placed in `*navimesh*` layers (designer navigation scaffolding;
The Ghimlyt Dark's became a 5,000 m² floor nobody can stand on). It applies to 10 dungeons. Absent
means a capture would build the same mesh. Ariadne enables its "Capture zone" button only while this
is set; `/ariadne capture` still forces one.

### `getMesh`
`{ cacheKey }` → `{ ok, path: "<absolute path to .navmesh>", version, customization, size }`
or `ok:false` if missing/stale. Path must stay valid until overwritten by a newer build of
the same key; Ariadne copies immediately. (Future remote: same op, `data` field instead of
`path`.)

**Builder fallback** (server-side, since 2026-08-08): when a zone is absent from
vnavmesh's cache, Mnemosyne may build it from game files itself and serve the result from
its own store (`%APPDATA%\Mnemosyne\built`). `zoneStatus` reports `cached` when either
vnavmesh's file or a current built file exists. vnavmesh's cache always wins when both
exist. Built meshes are baseline (no festivals, shared groups in default state) and lack
vnavmesh's per-zone customizations.

**Builds never block a request** (changed 2026-08-24, phase 2 — previously `getMesh` and
`findPath` blocked for the whole cold build). A build now runs on its own thread and every
op answers immediately:

- `zoneStatus` → `status: "building"`, `progress: 0..1`
- `getMesh` → `ok: false`, `result: "meshNotReady"`
- `findPath` / `Query.Mesh.*` → `ok: false`, `result: "meshNotReady"`

The old behaviour was actively harmful with a fleet: one cold build held the build lock for
tens of seconds, so all four clients' next request blew the 10 s request timeout, dropped
their pipes and reconnected. `meshNotReady` is retryable — poll `zoneStatus` and re-issue
when it reports `cached`.

**Overrides are baked into served files** (answered 2026-08-24 by the Mnemosyne session;
Ariadne PLAN asked whether to bake or keep in-memory — **bake**). The `.navmesh` handed
back by `getMesh` has the zone's OverrideStore edits already applied (blocks, prunes,
off-mesh links, later cost paints), so a seeded vnavmesh cache carries the curated mesh
too — custom meshes work during the transition, not only after the replacement. The
viewer keeps applying overrides in memory for live editing. Consequence for clients: a
served file can differ from vnavmesh's own build of the same cacheKey by design; the
header's `customization` field is unchanged (it tracks vnavmesh's per-zone version, not
ours).

### `findPath`
`{ cacheKey, from: [x,y,z], to: [x,y,z], fly: bool }`
→ `{ ok, waypoints: [ [x,y,z], ... ], partial: bool }` or `ok:false` with error (no mesh,
no path). Game/world coordinates, Y-up, identical to vnavmesh's `Nav.Pathfind`.
`partial: true` means the path stops short of `to` — for walk, disconnected mesh; for
fly, the server's voxel-search step budget was exhausted (long open-air hops): follow the
returned waypoints and re-query from the last one (receding horizon). A fly request whose
zone's flying volume is not loaded yet answers `meshNotReady` (retryable) and loads it in
the background, the same shape as a zone that is still building. **Known
divergence**: runs on the raw cached mesh — no per-festival `CustomizeMesh`, no
flood-fill pruning.

**Classified answers** (spec'd 2026-08-23 from the Odysseus field requirements — Ariadne
PLAN.md §3 "Honest answers instead of one no"; server implementation pending). The
response gains an optional `result` field so consumers can act once, correctly, instead
of disambiguating "no" by experiment:

- `"ok"` — waypoints reach `to` (possibly `partial` per above)
- `"targetOffMesh"` — `to` isn't on the mesh/volume; `nearest: [x,y,z]` carries the
  closest reachable point (consumer decides: fight from here / walk the last yalm)
- `"noRouteOnMesh"` — both ends on-mesh, no route: the mesh is lying (hole, bad voxels) —
  the tonight-signal for "rebuild / add an override"
- `"meshNotReady"` — zone still loading/building server-side; retryable
- `"unreachable"` — goal is on the mesh but in a flood-fill-pruned region (vnavmesh's
  `FLAG_UNREACHABLE`): genuinely disconnected, not a mesh defect. Do not report it as one.

Two further values, added with the implementation (2026-08-24):

- `"startOffMesh"` — `from` isn't on the mesh; `nearest` is the closest point to *`from`*.
  Distinct from `targetOffMesh` because the consumer's move is different: get the character
  onto the mesh first, rather than accepting a shorter goal.
- `"avoidIgnored"` — the avoid circle sealed the only corridor, so the returned route
  ignores it (see `avoidCenter` below).

One value added with the bounded searches (2026-09-19, from the Yak T'el field report):

- `"budgetExhausted"` — the search ran out of its step budget before it could decide
  anything, so `partial: true` and the waypoints are the best route it found toward `to`.
  Re-issue from the last waypoint (receding horizon) or accept the partial; do **not** read
  it as "no route exists", which is what `noRouteOnMesh` means and what this value exists to
  keep honest. Budgets are ~2 s of search: a route that needs more than that is a bad answer
  for a consumer standing still, whatever it eventually proves.

`nearest: [x,y,z]` accompanies `targetOffMesh`, `startOffMesh` and — since the island work
below — `noRouteOnMesh`, where it carries the closest reachable ground to `to`. On the fly
path the same field carries the closest point the flight can *certainly* reach, so a fly
`targetOffMesh` answers with a fly-to point rather than nothing. It is absent otherwise — and
for a walk answer also when nothing usable lies within 20 y (or the caller's larger
tolerance), because a consolation point is a promise that something is there: an off-mesh
`from` 500 y up gets the naked `startOffMesh`, with no `nearest` at all.

**Disconnected goals answer first, not last** (2026-09-19). The server labels the mesh's
poly islands once per loaded zone (walkable polys, override links included), so when `to`
sits in a different island from `from` it returns `noRouteOnMesh` immediately, with
`nearest` = the closest reachable ground to `to` and the waypoints still leading there. A
goal with no route is the case that must answer *fastest* — before this it exhausted the
whole component first (7,622 ms measured on a 141k-poly field zone) and, on the fly side,
blew past a consumer's 10 s timeout entirely.

**Reachability is provable, never disprovable** (2026-09-19). The fly side gets the walk
side's idea in the only direction that is honest: a fly failure's `nearest` comes from a
*bounded walk* over the coarse octree from the flight's own start (1,200 visits — under a
second, measured 867 ms cold on a field zone), and anything that walk reaches is provably
reachable, because the coarse graph's empty leaves are clear at full resolution. The converse
is not claimed: the coarse graph cannot prove a goal *un*reachable — the fine voxel engine
connects things it cannot — so a coarse failure never becomes the answer, it only names how
far the flight can be trusted to get, and how to fly-to *that* point. Labelling every leaf
instead, so a fly failure could be answered from a label the way the walk side answers from
islands, was tried and rejected: `CollectFaceNeighbors` answers each adjacency query by
probing the tree spatially, per direction, so building a whole-zone label map inside a
request cost seconds (a cold fly answer went 1,434 → 16,066 ms). The walk side's islands are
a *fine* mesh label and exist; the fly side's are coarse, and do not.

One value the server never sends, added 2026-09-08:

- `"serviceUnavailable"` — nothing answered the pipe. The client synthesizes this when a
  request gets no response at all: the service is not running, the connection is still in
  backoff, or the request timed out and the connection was dropped.

  It exists because the alternative was reporting a dead service as `meshNotReady`, and
  those two demand opposite behaviour from a consumer. `meshNotReady` is a *wait* — the
  zone is building, poll and re-issue. `serviceUnavailable` is a *stop* — nothing is
  serving meshes, and no amount of retrying will change that until the service is back.
  Conflating them cost a debugging session chasing a doorway that turned out to path
  perfectly well: every request had been answered "mesh not ready" by a service that was
  not running at all.

  A consumer that only knows the older vocabulary sees an unfamiliar string, which the
  spec already requires it to tolerate — and unfamiliar-but-honest beats familiar-and-wrong.


Servers that omit `result` are treated as legacy (`ok` iff waypoints non-empty). Clients
must tolerate unknown values (treat as `"unreachable"`).

**Status: implemented server-side 2026-08-24.** `ok:false` responses now always carry a
`result`; `ok:true` carries one only when it is not a plain success (`avoidIgnored`).

**Reaching consumers.** The vnavmesh-shaped gates return a bare `List<Vector3>`, so they
structurally cannot carry a classification — "no path" and "your goal is 2 y off the mesh,
stand here instead" look identical through them. Ariadne therefore adds
`Ariadne.Nav.PathfindDetailed(from, to, fly)` → `(result, waypoints, nearest, partial)`
alongside the compat gates. A legacy server that omits `result` is reported as `"ok"` when
waypoints came back and `"unreachable"` when they did not, so the field is never empty.

**Multi-modal legs** (spec'd 2026-08-23 — Mnemosyne PLAN.md milestone 11; additive.
**First case implemented 2026-08-25**: a fly route the volume cannot complete now lands and
walks the remainder, answering `result: "walkedTail"` with a `fly` leg and a `walk` leg
(`enter: "land"`). Constraints and the richer transitions are still pending.)

Why it was needed: the navmesh and the voxel volume disagree at doorways. Measured at the
Yedlihmad door — the mesh leaves it open and walks through fine, while the volume seals it,
because the opening is narrower than a voxel leaf. It is also simply true that you cannot
fly indoors. Before this, a fly request there returned a partial route that died 11.3 m short
at the threshold; now it completes, ending the same 1.8 m from the goal as the walk route. Request gains `constraints?: ["noFly","noMount","noTeleport",
"noDismount"]` (e.g. quest vehicles = `["noFly","noMount","noDismount","noTeleport"]`);
when the server plans multi-modally it adds `legs`:

```
legs: [ { mode: "walk"|"fly"|"ride", enter?: "mount"|"jumpOff"|"land"|"dismount"|"teleport"|"zipline",
          enterArg?: <aetheryteId>, first: <index into waypoints>, count: <n> } ]
```

Legs index into the flat `waypoints` array so legacy consumers that ignore `legs` still
get a followable (if mode-naive) path. `enter` is the transition the follower performs
before walking/flying that leg's waypoints — mount/land at the leg boundary, land at the
destination's floor, dismount before interiors.

**Client support (Ariadne, 2026-09-19):** `walk`/`fly` mode switching and the `land`
transition are executed — the walk leg is held while the game still reports flight, driven at
its first waypoint, until the character is on the ground (10 s budget; after that the leg is
followed on foot and the log says so). `mount`, `dismount`, `jumpOff` and `teleport` are parsed
and logged as not-yet-executed, and the leg is followed as-is. An unknown mode drops that leg
only, an unknown transition is ignored, a span past the end of `waypoints` is clamped, and a
server that sends no `legs` at all gets the old flat-list behaviour.

**Cosmoliner rides** (spec'd and implemented both sides 2026-11-14). In the Cosmic Exploration
zones (Sinus Ardorum, Phaenna, Oizys, Auxesia) the service also plans walk routes over the
Cosmoliner: zipline lines you board by running into a trigger box, which carry you one way to a
landing faster than a mount. A route that rides marks each ride as its own leg:

    legs: [ {mode:"walk", first:0, count:10},
            {mode:"ride", enter:"zipline", first:10, count:1},   // the landing
            {mode:"walk", first:11, count:6}, ... ]

- The waypoint before a ride leg is the line's trigger; the ride leg's one waypoint is where the
  game sets you down. Run into the trigger and let the game carry you; do not steer toward the
  landing, which is a straight line through the air.
- A ride is taken when it beats walking by at least 20%, or when the goal cannot be walked to at
  all (some areas join only by the lines). Walks under 150 y are never offered a ride.
- `etaSeconds` is the planned time, rides included.
- A consumer that ignores `legs` still gets a followable route: walking into the trigger boards
  the line, and the next waypoint is where it lands.
- Which lines run on a world is community progress the layout does not record. A consumer that
  reaches a trigger and is not carried reports it (`reportTraversal`, mode `ride`, below) and asks
  again; the service then routes without that line for 30 minutes.

Ariadne follows ride legs (RideAttempt): into the trigger, hands off while carried, reports every
ride, and re-plans when a line does not carry.

### `nearestPoint` / `isPointOnMesh` / `pointOnFloor`  (spec'd 2026-08-24, Mnemosyne session)

The `Query.Mesh.*` gates consumers call (Theseus, Olympus, SealBreaker), served from the
loaded zone. Semantics match vnavmesh's `NavmeshQuery` helpers exactly.

```
nearestPoint    { cacheKey, point: [x,y,z], halfExtentXZ=5, halfExtentY=5, reachableOnly=false }
                → { ok, found: bool, point?: [x,y,z] }
isPointOnMesh   { cacheKey, point, halfExtentY=5, allowUnreachable=true }
                → { ok, onMesh: bool }
pointOnFloor    { cacheKey, point, halfExtentXZ=5, allowUnreachable=true }
                → { ok, found: bool, point?: [x,y,z] }
```

- `nearestPoint` = vnavmesh `Query.Mesh.NearestPoint`; with `reachableOnly:true` it is
  `Query.Mesh.NearestPointReachable` (filter excludes `FLAG_UNREACHABLE` 0x10).
- `pointOnFloor` = largest-Y point still below `point.Y` within the XZ tolerance
  (vnavmesh searches ±2048 y vertically; same here).
- `Query.Mesh.FlagToPoint` stays **client-side**: Ariadne reads the map flag from game
  state, then calls `pointOnFloor`.

### `reachableCells`  (spec'd 2026-09-14, Mnemosyne session — **implemented both sides 2026-09-19**)

"Where can I walk from here?" as a grid. Asked for by Theseus's dungeon auto-solver
(`D:\Dev\Theseus\theseus-autosolver-architecture.md` §5.2) to find unexplored ground and the
edges where the mesh is cut off. Mnemosyne answers only *reachability*: it has no notion of
explored or visited, and must not grow one. That state is per-run and lives in the consumer.

```
reachableCells { cacheKey, from: [x,y,z], radius=120, cellSize=2, minY?, maxY? }
  → { ok, result: "ok",
      start:   [x,y,z],          // `from` snapped onto the mesh: where the flood began
      origin:  [x, z],           // world X/Z of the grid's min corner
      cellSize, width, depth,    // columns = width × depth, row-major: index = zi * width + xi
      columns: [int, ...],       // one entry per surface: its column index, ascending
      heights: [float, ...],     // one entry per surface: Y at the cell centre, 0.1 y precision
      states:  [int, ...],       // one entry per surface: 1 reachable · 2 cutOff
      reachableOutside: bool,    // the flood reached mesh beyond this window
      stats:   { reachablePolys, walkablePolys } }
```

**The grid is aligned to the world, not to `from`.**
`origin = floor((from.xz - radius) / cellSize) * cellSize`, and
`width = ceil((from.x + radius - origin.x) / cellSize)` (same for `depth` on Z). A cell's centre is
`origin + (index + 0.5) * cellSize`. Two queries with the same `cellSize` therefore share cell
boundaries wherever they overlap. That is what lets a consumer keep one visited set across many
queries without resampling. `radius` is half the side of a square, so 120 y at 2 y cells is
120 × 120 = 14,400 columns.

**Columns hold surfaces, not a single value, because dungeons are stacked.** A column can have
several walkable floors, e.g. both ends of a 30 y lift shaft, or a walkway over a plaza. Every one is
reported, highest first within its column. Samples in one column less than 2 y apart vertically
(the agent height, so no two separate floors can be closer) merge into one surface, which is
`reachable` if either sample was. A column with no entry has no walkable mesh (`noMesh`). The
arrays are parallel and sparse: `columns[i]`, `heights[i]` and `states[i]` describe surface `i`.
Optional `minY` / `maxY` (world Y) drop surfaces outside a band, for "just this floor".

**How a surface is found.** A column has a surface wherever a walkable poly covers its cell centre.
Walkable means it passes the same default filter `findPath` uses, so polys blocked by an override
are not walkable. The height comes from the detail mesh at the centre. Sampling is at the centre
only, so a feature narrower than a cell can be absent: a doorway meshed 0.5 y wide will not show at
2 y cells. Connectivity through it is still correct, because reachability is computed on polys,
not cells (below). Use `cellSize` ≤ 1 where narrow openings matter.

**How reachability is decided.** One flood, not a pathfind per cell. Start from the poly nearest
`from` (the same snap `findPath` uses: 5 y each way) and spread across poly adjacency, including
tile borders. The flood uses the `findPath` filter and follows override links in their direction
(both ways when `bidirectional`). **The flood is zone-wide, not clipped to the window.** A cell is
`reachable` even when the only route to it leaves the grid and comes back. It is `cutOff` when it
is walkable mesh the flood never reached. `reachable` means connected; it does not promise a short
route, and `findPath` remains the authority on an actual path.

**`cutOff` next to `reachable` is where gates live, but only at the same height.** Compare
heights before calling an edge a gate. A `cutOff` surface 30 y above a `reachable` one in the next
column is another storey, not a closed door.

**`reachableOutside`** is true when the flood reached any walkable poly that lies at least partly
outside the window (horizontally, or outside `minY`/`maxY`). `false` means everything reachable from
here is in this answer, so an exhausted grid really is exhausted rather than just too small.

**Classified results**, same vocabulary as `findPath`:

- `startOffMesh`: `from` is not within the snap of any walkable poly. Carries `nearest: [x,y,z]`
  and no grid.
- `meshNotReady`: the zone is loading or building; retryable.
- `failed`: bad arguments. `cellSize` must be 0.5–16, `radius` greater than 0 and at most 512,
  and `width × depth` at most 65,536. Alignment can add a column or row, so size for that: radius
  127 at 1 y always fits, radius 128 may not. A bigger grid is refused rather than truncated.

**Deliberately not included.**
- *Detour class.* The CLI `reachmap` marks cells reachable only by a >3× detour. That needs a
  pathfind per cell, and exploration does not use it.
- *Visited / explored state.* Consumer-side, per run (above).
- *Gated links.* Links usable only once an interaction has happened (lifts, activated shuttles)
  are not in the override format yet, and `findPath` has no conditions input either. When gated
  links land, both ops take the same "conditions currently true" list, so a lift's far floor turns
  `reachable` once the caller says the lever is pulled.

**Cost** (measured 2026-09-19). One flood over the zone's polys plus a rasterisation of the
window. The flood is cached per `(cacheKey, start poly, overrides stamp)` — capped at four
components per loaded zone, and dropped with the zone, which is what makes an override edit
invalidate it — so repeated queries from the same area redo only the rasterisation. Measured on
a dungeon (`y6d1`, 4,673 walkable polys): flood 1.7 ms, and on a field zone (`x6f2`, 141,101
walkable polys) 56 ms warm for the spec's 14,400-column case (121 × 121 at 2 y) — the
rasterisation is ~4 µs per column, dominated by the per-surface detail-mesh height sample, so
the 20 ms target above was optimistic; 56 ms is what it is, and it is 180× inside Ariadne's 10 s
request timeout. Cold, add the zone load (596 ms for that 141k-poly field, 76 ms for the
dungeon). Payload: 114 KB for 9,967 surfaces on that window, and 27 KB for a 961-column one —
inside the line sizes `buildZone` already sends.

**Relationship to `reachmap`.** The CLI command answers a similar question differently: one
pathfind per cell, a 20 y horizontal snap that hides holes, and a ±2 y vertical window that
erases storeys. It is a debugging picture, not this computation. The CLI now renders this op
itself — `Mnemosyne.Cli reachcells <zone> [x y z] [radius] [cellSize] [minY] [maxY]`, driving
`ZoneService.Handle` in process so it can run while a service is serving a live game session —
so the two pictures can be put side by side. They agree wherever a cell centre is meshed and
diverge in the fringes: `reachmap`'s 20 y snap calls a cell reachable when *any* ground is
within 20 y of it, while this op samples the centre, as specified.

### `meshNear`  (spec'd and implemented both sides 2026-10-04)

The served mesh around a point, as polygons, for Ariadne's in-game mesh view (Config → "Show
navmesh around me"). Debugging only: no consumer should route from it.

```json
{"id":1,"op":"meshNear","cacheKey":"...","point":[x,y,z],"radius":30}
```

`radius` defaults to 30 y, at most 100. A poly is included when any vertex is within `radius`
horizontally and vertically.

```json
{"id":1,"ok":true,"result":"ok","start":[x,y,z],
 "counts":[4,3],"verts":[x,y,z, ...],"states":[1,2],"walls":[5,0],
 "links":[[x1,y1,z1,x2,y2,z2]],"obstacles":[[x,y,z,radius,height]],"truncated":false}
```

| field | meaning |
|---|---|
| `counts`, `states`, `walls` | parallel, one entry per poly |
| `verts` | each poly's vertices in order, `counts[i]` of them; served polys, overrides baked in |
| `states` | 0 walkable (`point` off the mesh, so no reachability) · 1 reachable from `point` · 2 walkable but cut off from it · 3 blocked (fails the walk filter: override blocks, the step-height limit) |
| `walls` | bit j set: edge j (vertex j to j+1) has no neighbour, so it is the mesh's edge |
| `links` | off-mesh connections in the mesh and override links in range |
| `obstacles` | what route padding keeps clear of: recorded obstacles and auto-found uncarved solids |
| `start` | `point` snapped onto the mesh (the 5 y snap findPath uses); absent with result `startOffMesh` |
| `truncated` | more than 4,000 polys in range; the rest are left out |

Reachability is the zone-wide component from `start`, the same flood `reachableCells` uses,
override links included. Measured at Eulmore's Canopy stair, radius 30: 225 polys, about 20 KB,
10 ms once the zone is loaded.

### `transitions`  (spec'd 2026-09-29, Mnemosyne session — **not implemented yet**)

The places in a zone where a character is moved, or knocked over, by something other than walking:
slides, rides and lifts it steps into; ledges it drops off; things that roll or fall across the
route. Asked for by Theseus's auto-solver (`theseus-autosolver-architecture.md`, the section written
after The Burn): the two crossings that stopped that run are laid out in the zone files, and the
solver should path from that data instead of inferring a drop from a route that ends short.

v1 is a **listing**. Routing through transitions is a separate, later change to `findPath`
(below); nothing here changes what `findPath` answers today.

```
transitions { cacheKey, near?: [x,y,z], radius?: 0, include?: ["boss", "ambient"] }
  → { ok, result: "ok", transitions: [ {
        id:       "cp:7559897" | "drop:<x>:<y>:<z>",   // stable across calls and variants
        kind:     "ride" | "slide" | "lift" | "drop" | "hazard"   (+ "boss" | "ambient" when included),
        source:   "zoneFile" | "mesh",
        from:     [x,y,z],       // where it is entered; for a hazard, where it starts
        to:       [x,y,z],       // the path's last point; for a hazard, where it lands
        landing?: [x,y,z],       // carried kinds: the spawn marker (PopRange) within 6 y of `to` -
                                 // where the game hands the character over
        fromSnap?: [x,y,z],      // nearest walkable point to the first `enterAt` (else `from`) on the
                                 // served mesh, within 10 y
        toSnap?:   [x,y,z],      // same for `landing` (else `to`) - the point to path on from
        path?:    [[x,y,z], ...],// zone-file control points in world space, in travel order
        enterAt?: [ { pos: [x,y,z], shape: "Box"|"Cylinder"|..., scale: [x,y,z], instanceId } ],
        lanes:    int,           // parallel copies merged into this one (a slide has four)
        length, climb,           // along `path` (or from->to for a drop); climb < 0 is downhill
        instanceIds: [int, ...], layer: "planmap.lgb/LVD_GIMMICK_01"
      } ] }
```

`near` + `radius` (yalms, horizontal) keep transitions with either end inside the circle;
`radius` 0 or absent means the whole zone. Results are ordered by distance from `near` when it is
given, otherwise by kind.

**The kinds, and where each comes from.**

| kind | source | what it is | how it is recognised |
|---|---|---|---|
| `ride` | zoneFile | carried roughly level (Xelphatol's wind shuttles) | a scripted path (`ClientPath`) with a trigger volume within 4 y of its start, ≥ 8 y long, climb within ±5 y |
| `slide` | zoneFile | carried downhill (The Burn's slide into the Scorpion's Den) | as `ride`, climb ≤ −5 y |
| `lift` | zoneFile | carried uphill | as `ride`, climb ≥ +5 y |
| `drop` | mesh | a ledge you walk off (The Burn's entrance, 4 y) | the edge of one mesh island within 3 y horizontally of a lower island, 0.5–10 y below |
| `hazard` | zoneFile | something that rolls or falls onto the route (The Burn's boulders) | a scripted path with no trigger at its start, descending ≥ 5 y, ending on walkable mesh |
| `boss` | zoneFile | a boss fight's own scripted mechanics | a scripted path in a layer whose name contains `boss`; omitted unless included |
| `ambient` | zoneFile | NPC walk loops, effects | every other scripted path; omitted unless included |

A trigger at the start is what separates something you step into from something that comes at you;
whether the start has walkable ground under it does not (a boulder in The Burn starts on a meshed
cliff ledge). Parallel paths of one kind whose ends are within 5 y of each other are merged, with
`lanes` counting them and `enterAt` holding every lane's trigger.

**Mesh checks are always against the served mesh.** `fromSnap`/`toSnap` are computed on the mesh
this op serves for `cacheKey`, so they agree with `findPath`. A `hazard` whose end is not on
walkable mesh is reported as `ambient` instead: it comes down, but not where a character stands.
**Snap from where the game puts you, not from the path's ends.** For a ride, slide or lift, both ends
of the scripted path can snap to the wrong piece of mesh:
- *Start.* Xelphatol's first shuttle starts 0.6 y from where characters board, but that point snaps
  to a separate island the route cannot reach. The trigger circle (`enterAt`) snaps to the walkway,
  so `fromSnap` comes from the first trigger.
- *End.* Xelphatol's second shuttle ends 2.8 y above a 15 m² landing pad that terrain walls off from
  everything, so snapping `to` gives a landing with no way on. The shuttle's spawn marker (a `PopRange`
  in the same layer, 3.1 y from `to`) sits on the walkway beside the pad, and that walks on to the
  boss (80 y). So `toSnap` comes from `landing` when there is one.

51 of 71 carried transitions have a marker within 6 y of their end: 0.1 y on four of The Burn's five
slides, and 3 y on both Xelphatol shuttles. The Burn's first slide's marker is 0.6 y from where a
character was seen landing. Without a marker, `toSnap` falls back to `to`. A carried transition's `to`
is on walkable mesh in all but four cases (two slides in The Burn, one in Aloalo Island, one lift in
Origenics).

**World space.** A scripted path's control points are local to its instance and are placed with
the same transform as the scene: scale, then rotation X, Y, Z, then translation (row vectors, as
`LgbSceneReader`). Many paths are stored with X and Z at ±180°. A yaw-pitch-roll composition agrees
only when those two are zero, and otherwise mirrors the path. Before 2026-09-30 the CLI did this,
and it put Xelphatol's second shuttle's end 116 y behind it and The Burn's two slide endings 50–57 y
from where characters land (Theseus's field check, `theseus-for-mnemosyne.md` in the Mnemosyne repo).

**What a consumer does with each.**
- `ride` / `slide` / `lift`: walk to a point of `enterAt` (or `fromSnap`), step in, stop moving and
  stop stuck detection until the character lands near `toSnap` — the transit guard's job. All are
  one-way: none is listed in reverse unless the zone files contain a reverse path.
- `drop`: walk to `fromSnap`, keep walking in the direction of `toSnap` until airborne and landed.
- `hazard`: not a crossing. `path` is the line it travels, ending where it lands; the route near
  `toSnap` is dangerous while it runs. **Timing is not in the zone files** — what sets it off and
  when is for the consumer to observe (The Burn has trigger boxes on the path 20–40 y away, which is
  suggestive but unverified).

**Deliberately not in v1.**
- *Interaction-gated crossings* (Xelphatol's counterweight lift, worked by levers): there is no
  scripted path; they are a shared-group animation plus two event objects. A later `kind:
  "interact"` would carry the lever ids; until then the object table and the gate ledger find them.
- *Warps* (touch a crystal, appear elsewhere): not in scripted paths either.
- *Seams* (two islands a step apart at one height): most are walls — 64 of 66 at Camp Dragonhead,
  213 of 216 in Yanxia were blocked by collision — so they are a mesh-building concern, not a
  transition.
- *Layer activity.* Zone files hold every layer a territory can show; a transition from a festival
  or quest-phase layer that is off in the live variant is still listed. `layer` names it so a
  consumer can discount one that is never seen. Filtering by the live capture's active layers is a
  later refinement.

**Classified results**, same vocabulary as `findPath`: `meshNotReady` (retryable),
`failed` (unknown zone or bad arguments). An `ok` with an empty list is a real answer: 72 of 111
dungeons have no ride, slide, lift or hazard at all (measured 2026-09-29, unchanged on 2026-09-30).

**Cost.** Zone files are read once per territory and cached; the mesh checks once per `cacheKey`.
Both are small: the most any dungeon has is about 130 scripted paths (Lapis Manalis).

**Measured** (`Mnemosyne.Cli transitions`, 111 dungeons, 2026-09-30, with the transform above):
ride 15 in 10 duties, slide 33 in 14, lift 23 in 9, hazard 52 in 23, boss 138 in 12. Checked against
where Theseus's characters actually went (2026-09-28/29 runs):

| transition | listed | observed | apart |
|---|---|---|---|
| Xelphatol shuttle 1 | from (345.6, 147, −167.2) | boards at (343, 145, −165) | 3.9 y |
| Xelphatol shuttle 2 | from (411.8, 154.3, −302.8) to (400.5, 154.3, −360.7), heading south | boards at (412, 153, −300); the route goes on south to (341, 167, −408) | 3.1 y at the start; direction agrees |
| The Burn, slide to the first boss (4 lanes) | to (168.1, 20.4, 236.5) | landed at (168.7, 20.2, 236.3) | 0.7 y |
| The Burn, into the last arena (4 lanes) | to (−299.0, 10.0, −384.5) | first position on the arena floor (−299.4, 10.0, −384.3) | 0.5 y |

The last of these is a slide, not a ledge drop. The 15 y past its lip with no mesh is the slide's
own run. The Burn's boulders (three `hazard`s in `LVD_GIMMICK_01`) and Mistwake's slide were checked
against the zone layout only. `drop` is not in this run: it is the island-gap classification
`components` already prints, has been checked on The Burn's entrance only, and misses both of The
Ghimlyt Dark's route drops (open; `theseus-for-mnemosyne.md`, finding 1). Both drops have since
arrived as field evidence (Theseus's crossing reports, 2026-09-30): (29.3, 59.0, 37.5) → (32.6, 47.6,
35.7), seen twice, and (370.2, 12.1, −241.5) → (369.5, −15.0, −264.3). A drop rule can be checked
against those.

**Later: transitions in routes.** `findPath` gains `transitions?: ["slide", "drop", "ride", ...]`,
the kinds the caller will perform. The planner then treats each as a one-way hop from `fromSnap`
to `toSnap`, and a route through one carries a leg for it:
`{ mode: "walk", enter: "slide" | "drop" | "ride" | "lift", enterArg: "<transition id>" }`, extending
the `enter` vocabulary of the multi-modal legs above. Callers that do not ask get today's answers.

### `buildBitmap`  (spec'd 2026-08-24)

`Nav.BuildBitmap{,Bounded,Multi,MultiBounded}` — Olympus uses the bounded forms.

```
buildBitmap { cacheKey, startingPoints: [[x,y,z], ...], filename, pixelSize,
              minBounds?: [x,y,z], maxBounds?: [x,y,z] }
            → { ok, path: "<absolute path written>", min?: [x,y,z], max?: [x,y,z] }
```

Flood-fills walkable polys from the starting points and writes vnavmesh's bitmap format
(vendored `NavmeshBitmap`). Bounds omitted = whole mesh. The server writes the file and
returns its absolute path; the client relays vnavmesh's `bool` from `ok`.

**Response bounds (spec'd 2026-08-25, client live since).** vnavmesh's `BuildBitmap*` return the
rasterized `(min, max)` rather than a bool, so the response carries them. A server that omits them
is still fine: with request bounds the client answers those (the region the caller asked about),
and on an unbounded request it answers **NaN bounds — never `(0,0,0)`**. The same goes for a
refusal and for the client's own wait running out: a zero-area region at the origin is a plausible
spot in most zones, cannot be told apart from a real degenerate bitmap, and describes a file that
was never written. A caller that needs bounds regardless should send `minBounds`/`maxBounds` and
keep its own copy.

### `findPath` additions  (spec'd 2026-08-24)

Request gains the vnavmesh pathfind variants:

- `tolerance?: <yalms>` — `Nav.PathfindWithTolerance` / `SimpleMove.PathfindAndMoveCloseTo`.
  Implementation note (documented divergence): vnavmesh stops A* early with a goal-radius
  heuristic; Mnemosyne paths to the goal and trims trailing waypoints inside the radius,
  and when the goal itself is unreachable it retries against the nearest reachable point
  within `tolerance`. Same practical result for a follower, and it also answers the
  "goal is 1 y off-mesh" case that made consumers retry blindly.
- **Interacting with an NPC: never path to the NPC.** NPC positions are routinely off-mesh -
  behind a counter, on a dais, inside furniture - so asking for one is asking for a point the
  navmesh does not contain. Pass the NPC position with `tolerance` set to the interaction
  range (4-5 y covers most NPCs) and let the server stop you short: it retries against the
  nearest reachable point and trims the tail inside the radius. Then read `result` - `ok`
  means you are standing somewhere you can interact from, and `targetOffMesh` with `nearest`
  means the NPC is further than the tolerance from anything walkable, so walk to `nearest` and
  interact from there rather than retrying. This also avoids the endpoint caveat under
  `clearance`: endpoints are never padded, so handing the follower a goal flush against a
  counter makes the final approach graze it.

- `clearance?: <yalms>` (documented 2026-10-04; the service has honoured it since padding
  landed): how far the route's waypoints and legs are pushed off walls and recorded obstacles
  (PathPadding). Absent means 1.0 y; 0 turns padding off. Endpoints are never padded. **More is
  not safer in clutter.** Padding pushes off mesh edges, and a thin pole barely leaves a hole in
  the mesh. In Amh Araeng's market (2026-10-04), a mounted group stuck on a tent pole, and raising
  the clearance moved routes toward the poles: the closest pass to a pole centre was 1.55 y at 1.0,
  1.18 at 1.5, and 0.36 at 2.0, through the 0.4 y pole. Thin solids need to be recorded obstacles,
  which padding treats as cylinders. So Ariadne does not widen this while mounted.

- `avoidCenter?: [x,y,z]`, `avoidRadius?: <yalms>` — `Nav.PathfindAvoid`. Applies to
  **both ground and fly** legs. Two documented divergences from vnavmesh, both deliberate:
  - vnavmesh only engages avoid when the *straight* `from`→`to` segment enters the circle.
    A hazard sitting on the actual (curved) route is therefore ignored — measured on
    `sea_s1_fld_s1f6`, an avoid circle centred on a waypoint of the returned route changed
    nothing: 24 waypoints in, 24 out, still passing through the centre. Mnemosyne filters
    whenever a positive radius is asked for. Same test after the change: closest approach
    0.0 m → 164.4 m, 13 waypoints.
  - The radius is clamped to `min(dist(from, centre), dist(to, centre)) - 0.5`, so avoid can
    never exclude the start or the goal. Standing inside the hazard means "get no closer",
    not "no path exists".
  - If the circle seals the only corridor, the response carries the unconstrained route with
    `result: "avoidIgnored"` rather than failing. Losing the route *and* the reason is the
    worst answer; the consumer can decide whether to walk it or wait.
  - Flying with avoid bypasses the coarse octree (it has no notion of the circle) and uses
    the voxel search, which is what vnavmesh does for volume paths.

- `avoid?: [[x, y, z, radius], ...]` (spec'd 2026-10-02): several circles at once, for
  **walk** legs. Added for Ariadne's hunt-mark avoidance: while Odysseus drives MSQ, side
  quests and aether currents, every route keeps clear of the B/A/S marks near the player.
  **These circles are a cost, not a wall:** walking inside one costs 25 times as much, so the
  route goes around wherever a way round exists, and goes through only when none does. Then it
  answers `result: "avoidIgnored"`. The single circle above is a hard exclusion, and it could not
  serve here: it rejects every poly whose bounding disc touches the circle, and a field zone's
  polys are tens of yalms across. In Kholusia a 15 y circle beside the route sealed the slope, and
  a circle shrunk to keep clear of the goal still covered the goal's own poly. Both answered
  `avoidIgnored` with the route unchanged. Measured with the soft cost (2026-10-02, Kholusia,
  (221.9, 24.4, 450.2) → (168.4, 40.1, 567.2)):

  | circles | closest approach | length |
  |---|---|---|
  | none | 0.3 y from the circle's centre | 143 y |
  | one, 15 y | 16.6 y (outside it) | 139 y |
  | two, 15 y and 12 y | 16.6 y and 22.9 y | 139 y |
  | one over the goal (shrunk to 2.2 y) | 2.6 y, goal reached | 175 y |

  Each circle is shrunk as the single one is, so none covers the start or the goal (a quest NPC
  beside an A rank is still reached). It combines with `avoidCenter`/`avoidRadius`, which stays
  hard. Fly legs ignore it: a mounted, flying character is not aggroed.

`findPath` response gains `result?: string` — why the answer looks the way it does, when
`ok: true` alone would mislead. Absent means plain success. First member: `"avoidIgnored"`.
Phase 2 grows this into the full classification (off-mesh goal, unreachable component,
needs-teleport, budget-exhausted), so treat an unknown value as informational, never fatal.

### `zoneStatus` additions  (spec'd 2026-08-24)

Response gains `progress: <0..1>` and `building: bool` so `Nav.BuildProgress` reports a
real number while `buildZone`/`TryBuild` runs (`-1` when nothing is building, matching
vnavmesh's idle value). `pathfindInProgress: bool` and `pathfindNumQueued: int` are also
returned, serving `Nav.PathfindInProgress` / `Nav.PathfindNumQueued`.

### `buildZone`
`{ cacheKey, scene: { …SceneCaptureDto… } }` → `{ ok }` ack **immediately** (the build
runs async server-side — client polls `zoneStatus` until `cached`; Ariadne polls every
3 s for up to 5 min). Spec'd 2026-08-23 (Ariadne PLAN "Meshing"; Mnemosyne's deferred
"active acquisition"). **Implemented server-side 2026-08-24**; a server without the op still
answers `ok:false` unknown-op and the client degrades. The ack carries
`result: "meshNotReady"` — the build has started, poll `zoneStatus`.

The scene is Ariadne's live capture of the exact zone variant — the part only the game
process can see: active festival layers, zone shared-group states, live layout instances.
Shape (camelCase, mirrors vnavmesh's `SceneDefinition`; authoritative C# DTO:
`Ariadne/Zone/SceneCapture.cs`, wire-shape locked by `SceneCaptureDtoTests`):

```
{ cacheKey, territoryId, cfcId, festivalLayers: [uint], zoneSGs: [uint],
  terrains: [string], analyticShapes: [{ crc, transform, bbMin, bbMax }],
  meshPaths: [{ crc, path }], bgParts: [{ key, transform, crc, matId, matMask, analytic }],
  colliders: [{ key, transform, crc, matId, matMask, type }],
  exitRanges: [{ key, transform }] }
transform = { t: [x,y,z], r: [x,y,z,w], s: [x,y,z], type: int }
```

`transform.type` is the analytic collider kind (0 box, 1 sphere, 2 cylinder, 3 plane) and is
meaningful only on `analyticShapes`. **Added 2026-08-24** — it was missing from the original
shape, and `SceneExtractor` switches on it to decide what to rasterize, so without it every
sphere and cylinder in a captured zone silently became a box. Caught by building the same
scene twice, once through the wire path: 7467 polys against 7527 on Limsa Lominsa Lower
Decks. Counts and transforms all matched; only the mesh disagreed.

Collision file *contents* are not shipped — `meshPaths`/`terrains` are sqpack paths the
server reads itself via Lumina (its builder already does). Note for the server's line
reader: a dense zone capture is a **multi-megabyte single line**; don't cap line length.
Build result goes into the built store under `cacheKey` exactly as `TryBuild`'s output
does; from there the normal `zoneStatus`/`getMesh`/seed machinery takes over.

### `reportTraversal`
`{ cacheKey, from: [x,y,z], to: [x,y,z], mode: "walk"|"fly"|"direct"|"ride", success: bool, note? }`
→ `{ ok }` (spec'd 2026-08-23; **implemented server-side 2026-08-24**)
Feedback channel from execution back into the mesh (Ariadne PLAN.md §2): the follower (or
a consumer like Odysseus) reports that a traversal succeeded where the mesh said no-path
(`mode: "direct"`, `success: true` = off-mesh-link candidate for the OverrideStore) or
that a planned leg failed (`success: false` = block/cost-paint candidate). Server
accumulates evidence; nothing is auto-applied. Fire-and-forget, idempotent, best-effort.

Server behaviour (2026-08-24): reports land in `%APPDATA%\Mnemosyne\evidence\<bg-key>.json`,
split into link candidates (`mode: "direct"`, `success: true`) and block candidates
(`success: false`). A successful *planned* leg is stored as nothing — the follower reports
every leg and only the surprising ones are evidence. Reports within 5 m of an existing one
merge into a `count` rather than adding a row, since a follower re-reports the same doorway
from a slightly different spot on every attempt. The viewer's edit mode draws them as dashed
candidates, cyan for links and amber for blocks; `Mnemosyne.Cli doors <zone> --record` files
mesh-sealed doors into the same store.

`mode: "ride"` (2026-11-14) is different: not evidence for the mesh but the Cosmoliner's
running state. `from` is the line's trigger and `to` its landing, as the route gave them (the
service matches the line within 10 y of both). `success: false` (reached the trigger, not
carried) leaves the line out of routes for 30 minutes; `success: true` (carried) puts it back.
Answered `ok: false` when no line starts and ends there.

### `notifyMeshBuilt`
`{ cacheKey, path }` → `{ ok }`
Ariadne-side push when it observes vnavmesh finish a fresh build, so Mnemosyne ingests
without waiting on its FileSystemWatcher debounce. Idempotent; Mnemosyne may ignore
duplicates.

### `updateGameState`
`{ cacheKey, territoryId, pos: [x,y,z], rotation: <yaw radians>, flying: bool, speed?: <y/s> }` → `{ ok }`
Ariadne-side push, ~10 Hz while a player is loaded into a zone: the player's live
position for Mnemosyne's viewer (player marker, camera follow, auto zone switch).
`cacheKey` is the zone's exact vnavmesh cache key as Ariadne computes it in-game;
`rotation` is character yaw in radians. Server keeps only the latest sample. Send
best-effort; dropped samples are harmless. `speed` is optional (added 2026-08-10):
if Ariadne can read the character's exact movement speed, send it and the server
uses it verbatim; otherwise the server derives speed from consecutive positions.

### `getGameState`
→ `{ ok, present: bool, cacheKey, territoryId, pos, rotation, flying, ageMs,
     speed, speeds: { ground, fly } }`
Latest pushed game state. `present: false` when nothing has been pushed yet or the
last sample is stale (> 5 s old — treat as "player logged out / Ariadne gone");
the remaining position fields are then absent — but `speeds` is still returned,
since calibration outlives the play session. Poll-friendly (viewer polls ~10 Hz).
`speed` (added 2026-08-10) is the current movement speed in y/s (pushed exactly, or
position-derived). `speeds` holds the server's self-calibrated sustained maxima per
mode, learned by watching the player move (persisted across restarts); fields are
absent until observed. These feed travel-time estimates.

### `findPath` addendum (2026-08-10)
Response gains optional `etaSeconds`: path length divided by the calibrated mode
speed (`speeds.fly` for fly queries, `speeds.ground` otherwise); absent while the
speed is uncalibrated. An estimate — mounting time, casting, and detours are the
client's problem.

### Multi-client (fleet) semantics  (spec'd 2026-08-24 — up to 4+ game clients per PC)

One Mnemosyne service serves every Ariadne on the machine. Rules:

- **One service, many clients.** The service holds a single-instance mutex
  (`Global\MnemosyneService`); a second launch exits immediately rather than racing for
  the pipe. Ariadne may spawn the service when the pipe is absent — spawning is
  idempotent by construction, so all four clients starting at once is safe.
- **Client identity is the connection.** The server tags every request with the pipe
  connection it arrived on; no id is required in the envelope. `updateGameState` should
  additionally carry `character?: string` and `contentId?: number` for display and
  stable identity across reconnects. Ariadne sends `character` as `"Name@World"` and omits
  `contentId` — this Dalamud API version exposes no local content id, and a bare character
  name is not unique across worlds. Treat `character` as the human-facing label and the
  connection as the identity; `contentId` stays in the spec for a client that has one.
- **Zone edits are shared, and hot.** Overrides, obstacles and prunes are stored per *zone*
  (`%APPDATA%\Mnemosyne\overrides\<bg-key>.json`), never per character, so an edit made while
  playing one toon is the same data every other client reads. Since 2026-08-25 the server also
  notices the file changing under a zone it already has loaded and reloads it, so an edit
  reaches every client on its next query — no restart, no zone re-entry. Consumers need do
  nothing; a route simply changes.
- **Per-client state, not global.** Anything that used to be a single latest value is
  now keyed by connection: pushed game state, `pathfindInProgress`, `pathfindNumQueued`.
  A client only ever sees its own counters, matching vnavmesh's per-process semantics.
- **`getGameState` returns the fleet:**

```
getGameState { } → { ok, present, players: [ { clientId, character?, contentId?,
                     cacheKey, territoryId, pos, rotation, flying, speed, ageMs } ],
                     speeds: { ground, fly }, ...legacy single-player fields }
```

  The legacy top-level fields (`pos`, `cacheKey`, …) mirror the **most recently updated**
  player so existing consumers keep working; new consumers read `players`. Entries older
  than the 5 s staleness window are dropped from the list, and `present` is
  `players.length > 0`.
- **Shared, not per-client:** the zone cache, built store, override store and speed
  calibration are machine-wide by design — four toons in the same zone load it once.
  The warm-zone LRU is sized for a fleet (≥ 8) so four clients in four zones do not
  thrash it.
- **Fairness:** queries are per-zone locked, so clients in different zones never block
  each other; clients in the *same* zone serialize briefly on that zone's query object.

## Error/liveness conventions

- Malformed JSON line: server drops the connection (client treats as pipe loss).
- Client reconnect: capped exponential backoff (1s → 30s). All ops are stateless, so
  reconnect needs no session re-establishment beyond `hello`.
- Long ops (`findPath` on cold mesh may need a load): server should still answer other
  pipelined requests; a client-side timeout of 10s per request is reasonable.
- **Zone entry is peak file contention** (CONFIRMED 2026-08-09: holding the built-store
  file with `FileShare.None` and probing `zoneStatus` flips the answer to `missing`;
  releasing flips it back to `cached` — the viewer's auto-zone-switch load is the natural
  holder at exactly the moment Ariadne queries. Second finding, same night: the hold
  lasts the viewer's ENTIRE zone load, which spans vnavmesh's whole build — Ariadne
  retried for 11 s and never got a positive answer, so client-side retries cannot solve
  this. The fix has to be the holder's: **the viewer's loader must open `.navmesh` files
  with `FileShare.Read` — or read-bytes-then-close — never an exclusive handle held for
  the whole load**; while the handle is exclusive, serving *and* copying are both
  impossible for everyone else):
  the moment a player zones in, vnavmesh may be writing its cache file, the viewer may be
  auto-loading the same zone off the `updateGameState` push, and Ariadne is validating —
  all against the same paths. Both sides must treat a transient `IOException` as
  retryable, not as "missing": open mesh files for reading with
  `FileShare.ReadWrite | FileShare.Delete`, and don't let a single failed open turn a
  cached zone into a `missing` answer (Ariadne retries negative answers ×3 with backoff;
  Mnemosyne's `IsCurrentMeshFile` swallowing `IOException` → `false` is the server-side
  spot to harden).

  **RESOLVED Mnemosyne-side 2026-08-09**: all mesh-file reads (MeshCache header/load,
  FastCache segments) now open with `FileShare.ReadWrite | FileShare.Delete`, read bytes
  in a short window and close BEFORE parsing (no handle held across a zone load — the
  viewer's exclusive-hold-for-the-whole-load behavior is gone), and transient
  `IOException`s retry 3× with 150 ms backoff before any negative answer. Verified by
  re-running the repro: a 250 ms exclusive hold on the built-store file now answers
  `zoneStatus: cached` (retry absorbs the hold) instead of `missing`.
