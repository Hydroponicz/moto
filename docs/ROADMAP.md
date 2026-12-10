# Roadmap

Each step ships with its own debug commands, trainer entries, watches and, where it makes sense, self-test checks.

## 1. Terrain deformation and dirt bike physics (done, first pass)
- [x] Chunked deformable heightfield with dig, dump, flatten, smooth and pack, plus volume accounting
- [x] Soil layers (compaction and grass) feeding tyre grip, slumping by angle of repose
- [x] Track save/load and test feature stamps (kicker, tabletop, step-up, roller, whoops, berms, pad)
- [x] Raycast bike: suspension, tyre model, engine and gearbox, lean balance, air control, crashes
- [x] Chase camera, build-mode camera, HUD
- [x] Debug trainer and console, watch HUD, debug draw, self test
- [x] Handling presets: Arcade (default: wheelies, stoppies, donuts, manual flips, forgiving landings) and Sim
- [x] Tyre ruts, berms and roost on a 10 cm detail layer; moisture and mud; Water brush
- [x] Mud visuals: terrain shader (wet sheen, glossy patches, puddles in ruts), roost/splash/dust particles, mud coat on the bike
- [ ] Your feel-tuning pass on a real PS5 pad (use `cvars.diff bike.` to bake the results in)

## 2. The excavator (first pass done)
- [x] Tracked base you drive (follows the ground, 32° climb limit, packs what it rolls over), a swinging cab, boom, stick and bucket
- [x] Simplified "aim the bucket" controls with arm IK and automatic carry height over piles
- [x] Bucket scoop cycle through `DeformableTerrain.Scoop`; pour with `Dump`; level, tamp, smooth, water; bucket overflow to the stockpile (assist, can be turned off)
- [x] Excavator camera, HUD bucket gauge, warnings, falling dirt and dust
- [x] Debug: `excavator.*` cvars, hold/aim/input/fill/empty/teleport commands, watches, debug draw, self-test checks
- [ ] Your feel-tuning pass on the PS5 pad (`cvars.diff excavator.`)
- [ ] Optional ISO / per-joint control scheme for players who want the real thing
- [x] Track marks: grouser imprints, side berms and worn grass, depth from the soil
- [x] Engine sounds (CC0, Freesound) pitched by load; bike engine pitched by rpm
- [ ] Fuel and wear hooks for the economy later
- [ ] Real model

## 2b. The bulldozer and land clearing (first pass: the dozer)
- [x] Bulldozer you get into (△ cycles bike → excavator → bulldozer, hold △ for the bike); shared `TrackedMachine` base
- [x] Blade through `DeformableTerrain.Blade`: cut to a floor (R2), carry and spill a heap, spread (L2), tilt, grade lock; heap slows the dozer
- [x] Debug: `dozer.*` cvars, hold/input/grade/blade_reset commands, `dozer.blade` watch, debug draw, self-test checks (track marks, pushing, cut floor, grade lock, soil conserved)
- [ ] Your feel-tuning pass on the PS5 pad (`cvars.diff dozer.`)
- [ ] Trees and stumps on the plot: fell trees, pull or rip out stumps, push debris into piles (the MudRunner × Road Craft clearing loop)
- [ ] Ripper for hard-packed ground and stumps
- [ ] Recut the engine loops from the original Freesound files before release
- [ ] Real models

## 3. Track definition
- Riders need a route. Lay a centre-line spline with checkpoints on top of the shaped terrain
- Start gate, finish, lap timing
- Track validation: rideable slopes, landing checks (simulate a ghost bike over every jump), width
- Debug: draw the spline, run a ghost lap, show jump trajectories

## 4. NPC riders
- AI uses the same `DirtBike`, steering along the spline with speed planned from curvature and jump requirements
- Skill, bravery and fitness stats; crashes; learning the track
- Debug: spawn N riders, show their speed plan, force a crash, slow-mo follow cam

## 5. Club management
- Day pass and membership pricing, rider demand driven by track rating (flow, jumps, variety, safety, maintenance)
- Track wear: ruts and loose soil build up through the day, then a groom/water/pack loop
- Facilities: parking, pits, wash bay, food truck, toilets, spectator areas; staff
- Money, loans, buying more land (plot expansion)
- Debug: add money, set time of day, demand multiplier, fast-forward

## 6. Content and polish
- Real models (bike, rider ragdoll, excavator), terrain shader (triplanar dirt and grass with roost and tyre marks), particles, audio (engine sound driven by rpm and load), weather and moisture (mud)
- Terrain3D or simple meshes for the background scenery around the plot
- Options menu (rebinding, deadzones, graphics), save game slots

## 7. Steam
- Steamworks via GodotSteam (C# bindings) or Steamworks.NET
- Achievements, cloud saves (tracks are small binary files), Steam Input config, Workshop track sharing
- Export presets, CI build plus `--selftest` gate, Steam Deck verification
