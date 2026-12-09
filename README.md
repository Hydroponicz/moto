# Moto Club

Build dirt bike tracks with an excavator, then open your club to NPC riders who pay to ride them.
Think *RollerCoaster Tycoon / Thrillville*, but with motocross tracks and a moto club to run.

**Engine:** Godot 4.7.2 (.NET / C#) · **Target:** Steam (Windows first) · **Input:** controller first (tested on a PS5 DualSense), keyboard and mouse supported

## Status: milestone 1 (terrain and bike)

- **Deformable terrain.** A 256 × 256 m plot at 0.5 m resolution, split into 32-cell chunks, each with its own mesh and trimesh collider. Dig, dump, flatten, smooth and pack tools track soil volume exactly through a dirt stockpile. Loose soil slumps until it settles at its angle of repose, and packed dirt can hold steeper faces. Tyres pack the soil and wear the grass away along the racing line. Tracks can be saved and loaded.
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
| **Build** | L-stick move cursor · R-stick orbit · L1/R1 zoom · R2 dig · L2 dump · □ smooth · ✕ flatten · ○ pack · D-pad ←→ brush size, ↑↓ strength | Mouse aim · WASD move · MMB drag or Q/E orbit · wheel zoom · LMB dig · RMB dump · 1 smooth · 2 flatten · 3 pack · `[` `]` size · `-` `=` strength |
| **Global** | △ switch ride/build · Options pause · **touchpad click** (or L3+R3) debug trainer | Tab ride/build · Esc pause · **`** or F1 debug console |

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
src/Build/       TerraformTool – build mode brush (stand-in for the excavator)
src/CameraRig/   ChaseCamera
src/UI/          GameHud
docs/            ARCHITECTURE.md (design decisions), ROADMAP.md
```

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for why things are built the way they are, including why the playable plot doesn't use Terrain3D, and [docs/ROADMAP.md](docs/ROADMAP.md) for the step-by-step plan.
