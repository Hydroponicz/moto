# Moto Club

Bulldoze and dig your own dirt bike tracks with real machines, then open your club to NPC riders who pay to ride them.
Think *RollerCoaster Tycoon / Thrillville*, but with motocross tracks and a moto club to run.

**Engine:** Godot 4.7.2 (.NET / C#) · **Target:** Steam (Windows first) · **Input:** controller first (tested on a PS5 DualSense), keyboard and mouse supported

## Status: milestone 1 (terrain and bike)

- **Deformable terrain.** A 256 × 256 m plot at 0.5 m resolution, split into 32-cell chunks, each with its own mesh and trimesh collider. Dig, dump, flatten, smooth and pack tools track soil volume exactly through a dirt stockpile. Loose soil slumps until it settles at its angle of repose, and packed dirt can hold steeper faces. Tyres pack the soil and wear the grass away along the racing line. Tyres also press real ruts into a 10 cm detail layer: deep in mud and loose dirt, barely on packed ground. Soil heaps into berms and wheelspin throws roost, the ruts guide your wheels, and mud drags and slides. A terrain shader gives wet mud a patchy sheen and fills muddy ruts with standing water. The tyres throw roost clods, mud splash and dust, and the bike gets caked in mud. Tracks can be saved and loaded.
- **Machines.** Tap △ to get into the next vehicle: bike → excavator → bulldozer → bike. Hold △ to jump straight back on the bike. A machine that's far away is brought over and parked beside you. Each machine has its own engine sound, and its tracks press grouser marks into soft ground, squeeze the soil up beside them and wear the grass away.
- **Excavator.** A tracked excavator that builds the track for real: drive it with the left stick, swing the cab and reach the bucket with the right stick, R2 to dig and L2 to dump. You aim the bucket, not the joints: the boom and stick angles are solved for you, and the bucket rides at a carry height over whatever is under it, so it lifts itself over piles. Holding R2 keeps scooping deeper; ✕ levels to the height where you started (tabletops and landings), ○ tamps dirt so it holds steep faces, □ smooths. A full bucket overflows into the dirt stockpile and dumping keeps pouring from it, so you can dig here and build over there without shuttling back and forth (turn that off with `excavator.use_stockpile 0`). The tracks won't climb anything steeper than 32°. L3 switches to the free brush tools.
- **Bulldozer.** Pushes dirt with its blade. Hold R2 to cut: the blade drops 30 cm below the ground where you pressed it and holds that height, so it shaves the bumps off flat and carries the dirt ahead in a heap that spills off the ends into windrows. Let go to carry the heap, back off to leave it. L2 spreads the heap out as an even layer. The right stick raises and lowers the blade, L1/R1 tilt it for banked turns, and ✕ locks the blade at its current height for flat pads and landings. A heaped blade slows the dozer down.
- **Engine sounds.** CC0 recordings from Freesound (see [docs/AUDIO_CREDITS.md](docs/AUDIO_CREDITS.md)), pitched by the engine: the bike crossfades from an idle loop to an on-load rev loop with rpm, and the machines rev up under load.
- **Dirt bike physics.** Raycast suspension with separate bump and rebound damping. The tyre model uses slip angle and slip ratio with a friction circle, and grip changes with the surface: loose dirt, packed dirt or grass. The rear wheel has its own spin, driven by a torque curve through a 5-speed gearbox with an automatic clutch. The bike leans the physically correct amount for its speed and steer angle. Weight transfer gives you wheelies and nose dives, and you can pitch and whip the bike in the air. Crashes reset you to the last safe spot.
- **Debug trainer and console.** Every feature registers its tweakables and actions in one place, and you can drive all of it from the controller.
- **Self test.** A scripted run checks the bike and terrain automatically. It passes on Godot 4.7.2.

## Getting started

1. Install **Godot 4.7.2 .NET** and the **.NET 8 SDK**.
2. Open `project.godot` in the editor and press **Build** (the hammer icon), then **Run** (F5).
3. Plug in the PS5 controller before you launch. Wired or Bluetooth both work, through Godot's SDL input.

Command-line helpers:

```bash
godot --headless --path . -- --selftest --no-cvars
```

```bash
godot --path . -- --exec "terrain.view Grip; bike.debug_draw 1; game.timescale 0.5"
```

- `--selftest` exits with code 0 when every check passes, so it can run in CI.
- `--exec` runs console commands at startup. `--no-cvars` skips your saved tuning.

## Controls

| | PS5 controller | Keyboard / mouse |
|---|---|---|
| **Ride** | R2 throttle · L2 brake · ○ rear brake (hold in a turn to slide the back out) · L-stick steer (X) and rider lean (Y) · R-stick look · R3 camera · Create reset · L1/R1 shift (manual box) | W throttle · S brake · Space rear brake · A/D steer · I/K lean · C camera · R reset · Q/E shift |
| **Tricks** (Arcade preset) | Pull L-stick back + R2 = wheelie (pull harder = higher, too far loops out) · push forward + L2 = stoppie · R2 + L2 while stopped = burnout, add steer for a donut · in the air hold back/forward to flip, let go to stop rotating | K + W wheelie · I + S stoppie · W + S while stopped (A/D for a donut) · I/K in the air |
| **Excavator** | L-stick drive (tank turning) · R-stick swing cab ←→ / bucket out–in ↑↓ · R2 dig (hold to keep scooping) · L2 dump · R1/L1 raise/lower the bucket · ✕ level · ○ tamp · □ smooth · Create water · D-pad ←→ bucket spread, ↑↓ zoom · L3 brush tools | WASD drive · J/L swing · I/K reach · LMB dig · RMB dump · R/F raise/lower · 2 level · 3 tamp · 1 smooth · 4 water · `[` `]` spread · Z/X or wheel zoom · B brush tools |
| **Bulldozer** | L-stick drive · R-stick ↑↓ blade up/down · R2 cut (hold) · L2 spread · L1/R1 tilt the blade · ✕ grade lock · ○ blade back on the ground · D-pad ↑↓ zoom · L3 brush tools | WASD drive · I/K blade · LMB cut · RMB spread · J/L tilt · 2 grade lock · 3 blade reset · Z/X or wheel zoom · B brush tools |
| **Brush tools** (from a machine, L3) | L-stick move cursor · R-stick orbit · L1/R1 zoom · R2 dig · L2 dump · □ smooth · ✕ flatten · ○ pack · Create water (makes mud) · D-pad ←→ brush size, ↑↓ strength | Mouse aim · WASD move · MMB drag or Q/E orbit · wheel zoom · LMB dig · RMB dump · 1 smooth · 2 flatten · 3 pack · 4 water · `[` `]` size · `-` `=` strength · B back to the machine |
| **Global** | △ next vehicle (bike → excavator → bulldozer), hold △ back to the bike · Options pause · **touchpad click** (or L3+R3) debug trainer | Tab next vehicle, hold Tab for the bike · Esc pause · **`** or F1 debug console |

## Handling presets

`bike.preset` (trainer tab **Bike**) switches between two complete tunings. Switching resets every `bike.*` value to that preset's defaults.

- **Arcade** (default): open-world action-game feel. Quick, planted steering with lots of grip, stick-driven wheelies and stoppies, burnouts and donuts, manual flips that stop when you release the stick, and forgiving landings.
- **Sim**: closer to a real 450. Wheelies and stoppies come only from weight transfer, and the air assist keeps the nose on the arc.

If you saved tuning before the presets existed, run `cvars.reset bike.; cvars.save` once. Otherwise your old saved values override the Arcade defaults.

## Debug trainer and console

Press the touchpad (or `` ` ``) to open it.

- **With the controller:** L1/R1 switches tabs, the D-pad selects, ←→ changes a value (hold □ for fine steps), ✕ toggles or runs an entry, △ pauses the game and ○ closes the panel.
- **With the keyboard:** start typing to run a command. Tab completes, ↑↓ steps through history, and you can chain commands with `;`.
- **Watch HUD (top right):** shows live values such as speed, rpm, lean, suspension, loads, slip, grip, air time, terrain rebuild cost and fps. Turn it on or off with `hud.watches`.

Some useful commands:

```
help bike                  list everything under bike.*
bike.debug_draw 1          suspension rays, tyre force arrows, CoM, velocity
terrain.view Grip          colour the ground by grip (also Compaction, Contours, Slope, Grass)
terrain.stamp tabletop 1.5 drop a feature ahead of the bike / at the build cursor
bike.launch                fling the bike to test landings
bike.trace 5               log speed / pitch vs travel / lean / yaw rate / suspension every 50 ms
bike.input 1 0 1           hold fixed throttle/brake/steer (repeatable tests); bike.player_control 1 to undo
bike.preset Sim            switch handling preset (Arcade / Sim)
bike.teleport -38 52       the starter mud pit (centre -38, 42)
terrain.view Ruts          colour ruts blue and berms red (also Moisture)
terrain.wet 4              soak the ground ahead of the bike into mud
terrain.stamp mudpit       drop a mud pit
terrain.rut_face 55        build a steep muddy face and run tyres along it (rut check)
game.seat Dozer            get into the bulldozer (Bike / Excavator / Dozer / Brush)
excavator.to_bike          park the excavator beside the bike (machines also come over by themselves when you get in far away; dozer.to_bike too)
excavator.hold dig 5       hold a bucket action for 5 s (dig/dump/level/tamp/smooth/water); excavator.aim 5 90 sets reach/swing
excavator.use_stockpile 0  bucket-only: carry every load yourself (default on: overflow/pour via the stockpile)
excavator.debug_draw 1     bucket target vs reached, reach circles, tracks (red = too steep to climb)
dozer.hold cut 5           hold R2 for 5 s (or spread); dozer.input 1 0 drives it, dozer.player_control gives it back
dozer.grade 4.5            lock the blade edge at world height 4.5 m (dozer.grade_lock 0 to free it)
dozer.cut_depth 0.5        how deep R2 cuts; dozer.blade_capacity / push_slowdown set how the heap slows you
excavator.track_mark_depth 1  deeper track marks (also dozer.*; terrain.track_* for grousers, berms, grass wear)
audio.engine_volume -6     all engines quieter (audio.engines 0 turns them off; audio.bike_* tunes the bike's pitch)
build.infinite_dirt 1      dump without using the stockpile (normally you dig to collect dirt; you start with 200 m³)
build.hold dump 10         hold a build tool at the cursor for 10 s (dig/dump/flatten/smooth/pack/water)
spray.test 5               fire every tyre spray emitter for 5 s (check the look while parked)
spray.wash                 clean the mud off the bike (spray.bike_mud sets it)
spray.clear                remove clods lying around (watch spray.clods)
bike.turn_assist 20        turn-in sharpness (yaw follows the lean at once); 0 = raw physics
bike.drive_grip 1.3        rear tyre grip for acceleration; bike.mud_traction = drive grip kept in mud
bike.air_flip_finish 1     let go past halfway round a flip and it carries round to the landing
terrain.shader 0           compare against the plain material (terrain.wet_roughness, puddle_* tune it)
bike.air_flip_rate 450     full-stick flip spin (deg/s); air_flip_response = how fast it builds
game.timescale 0.25        slow motion
bike.grip *=1.2            relative edits: +=, -=, *=
cvars.save                 persist tuning to user://debug_cvars.cfg (auto-loaded next run)
cvars.diff bike.           show what you changed vs code defaults (paste back into BikeTuning.cs)
cvars.reset bike.          back to defaults
terrain.save mytrack       user://tracks/mytrack.track
after 2 "bike.reset; game.screenshot"   delayed / scripted commands
selftest.run               automated bike + terrain checks
```

## Project layout

```
src/Core/        Main bootstrap, GameInput (all bindings), physics layers, self test
src/DebugTools/  Dbg registry (commands / cvars / watches), DebugConsole UI, DebugDraw
src/Terrain/     TerrainData (pure data + save/load), TerrainChunk, DeformableTerrain, TerrainStamps
src/Bike/        DirtBike physics, BikeTuning (all tunables), BikeVisual (placeholder model)
src/Build/       TrackedMachine (shared tracks, ground fit, track marks, engine), Excavator (arm IK, bucket tools),
                 Bulldozer (blade), TerraformTool (brush tools + the shared dirt stockpile)
src/Audio/       EngineSound (pitched, crossfaded loops), BikeEngineSound (rpm-driven)
src/CameraRig/   ChaseCamera, MachineCamera
src/UI/          GameHud
audio/           engine loops (credits in docs/AUDIO_CREDITS.md)
docs/            ARCHITECTURE.md (design decisions), ROADMAP.md, AUDIO_CREDITS.md
```

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for why things are built the way they are, including why the playable plot doesn't use Terrain3D, and [docs/ROADMAP.md](docs/ROADMAP.md) for the step-by-step plan.
