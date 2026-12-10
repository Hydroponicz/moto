# Architecture notes

## Terrain: custom heightfield for the plot, not Terrain3D

Terrain3D is an excellent plugin for large, hand-sculpted worlds. This game has different needs.

| Need | Custom heightfield | Terrain3D |
|---|---|---|
| Edits every frame while digging, with collision updated right away | Each chunk rebuilds its mesh and trimesh collider in about 1–2 ms, and a brush only touches a few chunks | Supports runtime editing, but it's built around editor sculpting. Regenerating collision during play is coarser and harder to control. |
| Exact soil volume accounting (an excavator can't create dirt) | Every brush returns the m³ it moved, and the self test checks that nothing is lost | You'd have to wrap its API yourself |
| Extra per-vertex soil layers (compaction, grass, later moisture) that affect tyre grip and slumping | Plain `byte[]` arrays sitting next to the heights | Control maps are meant for texturing, not simulation |
| Calling it from C# | Native C#, no marshalling | It's a GDExtension, so C# goes through `Call("…")` with strings and no typed API |
| Size | A track plot is a few hundred metres across | Built for kilometres |

So the playable plot uses `DeformableTerrain`. Terrain3D is still a good choice for the **scenery around the plot** (distant hills, farmland), which never changes. If you install it later, let it surround the plot and blend at the edges. `TerrainData` is pure data and isn't tied to any node, so it could even push the plot's heights into a Terrain3D region if we ever want one unified look.

### Data model

`TerrainData` stores one value per vertex in four layers:

- `Height` in metres
- `Compaction` from 0 (loose) to 255 (hard-packed)
- `Grass` from 0 to 255
- `Moisture` from 0 (dry) to 255 (saturated mud)

On top of that sits a **rut detail layer**: height offsets on a 10 cm grid (`DetailSub` = 5 per 0.5 m cell), stored in sparse tiles that match the 32-cell chunks and are only allocated where tyres have touched the ground. The surface is base height plus detail offset (`SampleSurface`). Detail offsets are real soil: `TotalVolume` counts them, and `BakeDetail` moves them exactly into the base heights before any brush or stamp edits that area. Track files are version 2 (moisture plus detail tiles); version 1 files still load.

Mesh, collision and height queries all split each cell into the same two triangles, along the diagonal from (x+1, z) to (x, z+1). That means `SampleHeight` returns exactly the surface the bike drives on.

### Soil rules

- **Dig and dump** loosen the soil they touch.
- **Pack** raises compaction and lets the soil settle slightly.
- **Slumping** relaxes any pair of neighbouring vertices whose height difference is steeper than the angle of repose. The repose angle blends from 34° for loose soil to 68° for packed soil. Soil only moves between vertices, so total volume is conserved.
- **Tyres** pack the soil and wear the grass away over time. Mud barely packs.
- **Ruts** (`DeformableTerrain.ApplyWheel`, toggle `terrain.deform`). Each tick a loaded tyre presses into the detail layer. Sinkage per pass is `soft × load`, where `soft` blends `SinkLoose`, `SinkPacked` and `SinkMud` by compaction and moisture, and grass roots resist it. A pass takes contact length ÷ speed, so the depth rate is `soft × load × (|v| + SpinDig × wheelspin + SettleSpeed) / contact length`, capped at a maximum rut depth per soil type. The removed soil goes into berms beside the rut; a spinning rear tyre throws `RoostPerSlip × slip` of it backwards as roost splats. Rut walls then slump to the soil's repose angle (`MudReposeDeg` in mud). Slumping only limits the steepness the ruts *add* on top of the base slope (`RelaxPair` clamps the height difference to `[min(-max, baseDiff), max(max, baseDiff)]`), so on a berm or ramp face packed steeper than that angle the ruts don't shovel dirt downhill into stepped holes. `terrain.rut_face [deg]` builds a packed, soaked face and runs tyres along it to check this. Every step only moves soil, so volume is exact.
- **Feedback to the bike.** `ApplyWheel` returns the sinkage and moisture. The tyre gets bulldozing drag (`bike.soil_drag × sink / wheel radius × load`) and mud grip (`terrain.grip_mud`). Wheel rays hit the 0.5 m collider, then move onto the detail surface and tilt their normal by its slope. Rut walls push the tyre back toward the rut bottom (`bike.rut_guide`), and that slope is capped because a tyre bridges the 10 cm grid. Riding in an existing rut is easier: it's already at full depth, so there's little left to sink.
- **Rendering.** Chunks with detail within `terrain.detail_view_distance` (default 50 m) of the camera draw at 10 cm resolution, split into 4 × 4 tiles. Edits mark only the touched tiles, so a tyre redraws one or two small tiles, batched at about 8 Hz. Collision always stays at 0.5 m.
- **Surface shader** (`shaders/terrain.gdshader`, toggle `terrain.shader`). Vertex colour carries the soil colour; UV2 carries moisture (x) and puddle depth (y). Moisture lowers roughness (`terrain.wet_roughness`), with extra gloss in noise patches (`terrain.gloss_patches`) and lumpy normals (`terrain.mud_bumps`). `DeformableTerrain.PuddleAt` fills rut bottoms with water once moisture passes `terrain.puddle_moisture` and the rut is deeper than about `terrain.puddle_depth`, on ground no steeper than `terrain.puddle_max_slope` (water runs off berm faces). Puddles get a flat, slowly rippling normal and a muddy tint. Puddles only show on the 10 cm meshes, because base-resolution chunks have no ruts. Debug views use a plain unshaded-colour material.

### Tyre spray

`WheelSpray` (a child of the bike, created in `DirtBike._Ready`) works out a strength from 0 to 1 per wheel every frame. Strengths come from the wheel state that `ApplyWheel` returns (`Loose`, `Mud`, `GrassCover`) plus `Wheel.Spin` and speed:

- **Roost** (rear only) rises with wheelspin. Packed ground and grass throw less.
- **Splash** rises with speed through wet ground.
- **Dust** rises with speed on dry, loose dirt.

**Clods** are simulated on the CPU, not as GPU particles, because GPU particle collision isn't reliable across renderers. Each clod flies ballistically, then collides with `DeformableTerrain.HeightAt` (the real surface, ruts included). Dry clods skip once; mud clods stick. Landed clods stay on the ground as ruts are dug under them, then shrink away after `spray.clod_linger`. One `MultiMeshInstance3D` draws them all. The budget recycles the oldest clod. `WorstClodBelowGround` feeds the `spray.clods` watch and the self test. **Dust** uses GPU particles because it only drifts. Splash and muddy roost build a mud coat on the bike (`BikeVisual.SetMudCoat`). All of this is visual only; the soil really moved is the roost splat in `ApplyWheel`. Cvars and commands are under `spray.*`; `spray.wheels` shows the live strengths.


## Excavator

`Build/Excavator.cs` is the track-building machine. It aims for "fun, not a simulator": you steer the bucket, and the machine works out the rest.

- **Body.** An `AnimatableBody3D` on the Vehicles layer, moved in `_PhysicsProcess` (`SyncToPhysics`), so the bike bumps into it and its visuals are interpolated. It is kinematic: `FitGround` fits a plane to six samples along the tracks and lifts it so no sample pokes through, then the height and rotation are smoothed. Climbing is refused when the ground 1.5 m past the leading end of the tracks rises steeper than `excavator.climb_limit` (32°), so lips and ruts don't stop it but walls do. Rolling tracks raise compaction under them through `Pack(settle: false)`, which changes no heights.
- **Arm.** The right stick sets the swing and the *reach* (horizontal distance of the bucket from the swing axis). The bucket height comes from the tool: the carry height is the highest ground under the bucket plus `excavator.clearance` and the R1/L1 offset, so it lifts over piles by itself. That target is converted into the (possibly tilted) cab frame, the bucket pin moves toward it at no more than `excavator.arm_speed` with an exponential follow (`arm_response`), and a two-link, elbow-up IK gives the boom and stick angles. Targets out of reach are clamped to the arm's workspace; `ArmError` reports by how much. The hydraulic rams are placed between fixed points on the parts each tick.
- **Tools.** R2 runs a scoop cycle (`ScoopPhase`): plunge to `ScoopDepth` below the ground, drag toward the cab while `DeformableTerrain.Scoop` cuts down to that floor, lift. Holding R2 repeats it, each scoop starting from the new, lower ground. L2 opens the bucket and pours with `Dump`. ✕ latches the ground height under the bucket and `Flatten`s to it while you move the bucket around. ○ lifts and drops the bucket, and each hit `Pack`s. □ `Smooth`s, Create `Wet`s. Rates are in m³/s and turned into brush rates with `DeformableTerrain.BrushArea`, so the spread (D-pad) doesn't change how fast dirt moves.
- **Dirt.** Everything cut goes into the bucket (`Load`, up to `bucket_capacity`). With `excavator.use_stockpile` on (the default), the overflow goes into the shared `TerraformTool` stockpile, and pouring takes the bucket first and then the stockpile. Off, the bucket is all you have, and a full or empty bucket warns. Warnings reuse the stockpile's HUD flash, red ring and rumble. The self test checks that terrain + bucket + stockpile stays constant through dig, dump and level.
- **Camera.** `CameraRig/ExcavatorCamera` follows the cab heading from behind and over the right (arm) shoulder, looking between the cab and the bucket. `excavator.cam_*` cvars tune it; `excavator.cam_yaw` looks from another side.

Build mode has two tools (`Main.BuildTool`, L3 / B / `game.build_tool`): the excavator (default) and the brush (`TerraformTool`). Entering build mode further than `excavator.call_distance` from the excavator parks it beside the bike.

## Bike physics

The bike is a single `RigidBody3D` plus two raycast wheels. Everything happens in `_IntegrateForces` at 120 Hz.

- **Suspension rays** cast along the bike's up axis with the lean removed, so the suspension keeps working mid-corner.
- **Where forces act.** Normal and lateral forces are applied at a virtual contact patch on the leaned bike's centre plane, which gives real bike balance: equilibrium at tan(lean) = v²/(gR). `TireForceLift` moves that patch up toward the centre of mass to soften it. Drive and brake forces use their own height (`TireForceLiftLong`), so weight transfer, wheelies and nose dives stay strong.
- **Steering.** The stick sets a target lean, capped at atan(grip × margin). A PD controller reaches that lean, and the front wheel steers to the angle that matches the *actual* lean at the current speed. The result is coordinated turns that stay inside the grip limit. Below about 2 m/s it blends to direct steering.
- **Yaw stability.** Damps any yaw rate beyond what the steering geometry asks for, which stops throttle-on spin-outs. Holding the rear brake (○) fades it out, so you can brake-slide the back end around for tight turns. Traction assist also saves rear grip that's needed for cornering (friction circle).
- **Turn-in assist** (Arcade, `bike.turn_assist`). The lean controller rolls the bike about its centre of mass, which swings the contact patches sideways. The heavily loaded rear tyre then kicks the nose the wrong way for about 0.1 s. The assist drives the yaw rate straight to the rate the steering is heading for, `g·tan(lerp(lean, target lean, TurnInLead)) / v`. This is the same rate yaw stability allows, so the two don't fight. It fades out with the rear brake (slides) and below 5 m/s.
- **Drawn wheels** (`BikeVisual.PlaceWheels`). Suspension rays point straight down (lean removed), so the physics hub sits off the bike's centre plane when leaned, and a leaned wheel's lowest point is higher than its hub. Drawn wheels stay in the frame and only move along the bike's up axis (the front stays in the steered fork). Each sits at the height where the leaned tyre's lowest point touches the contact height. When that needs more than full extension, the whole drawn bike drops along its up axis (about 15 cm at 45° lean, 33 cm at 56°). The `bike.visual` watch shows the drop and the tyre gaps; the self test checks the gap during a full-lock turn.
- **Drive grip.** The rear tyre's drive force uses its own grip limit, `maxFLong = grip × surface × load × DriveGrip`. In mud only part of the grip loss applies to drive and braking (`MudTraction`), while side grip takes the whole mud penalty. The friction circle becomes an ellipse. Arcade uses `DriveGrip` 1.3 and `MudTraction` 0.5, so the bike hooks up and drives through mud but still slides around in it.
- **Jumps.** On takeoff, `TakeoffAbsorb` cancels most of the pitch spin that doesn't match the jump's arc, like a rider's legs soaking up the lip kick. In the air, `AirPitchAssist` keeps the nose on the trajectory, and the left stick offsets it by up to `AirPitchRangeDeg` (back = nose up). Revving the rear wheel lifts the nose and braking drops it, through wheel reaction torque. With only one wheel down, pitch is damped (`OneWheelPitchDamp`) to tame bucking on crests and steady wheelies.
- **Rear wheel.** It integrates its own angular velocity in 8 substeps against the slip-ratio tyre force. Traction assist caps drive torque near the grip limit; lower it for roost and powerslides.
- **Gearbox.** Shifts are based on road speed (allowing about 25 % slip), so wheelspin doesn't trigger upshifts.

**Air frame.** With both wheels off the ground, the level frame is built from the bike's own side axis, flattened (`b.X` with Y removed). Lean is `asin(-b.X.Y)`. Both stay continuous all the way round a flip at any lean, and a clean flip reads 0° lean throughout. On the ground the frame is still built from `fwd × Up`. In the air, stick left/right (lean target and whip torque) fades out as the bike pitches away from level and as the stick is pushed forward or back (`bike.air_flip_steer_cut`). A flip pulled on one stick always picks up some sideways input, and mid-flip that torque would twist the bike out of plane.

**Releasing a flip** (Arcade, `bike.air_flip_finish`). Let go more than about halfway round and the rider carries the spin on to the landing angle at 80 % of the flip rate. Let go earlier, or over-rotated past the landing, and the air assist pulls it back the short way (the hold damping stops the spin first).

Every tunable lives in `BikeTuning` and is registered as a persistent `bike.*` cvar.

`BikeTuning.ApplyPreset` resets every field to its code default (Sim), then the Arcade preset overrides a subset. `DirtBike._Ready` applies Arcade before registering, so cvar defaults (`cvars.reset`, `cvars.diff`) are the Arcade values. `Dbg.LoadCvars` loads `*.preset` keys first, so saved individual values still apply on top of a saved preset.

### Arcade assists

All of these are 0 or off in Sim, and each has its own `bike.*` cvar.

- **Wheelie / stoppie.** A PD controller sets the one-wheel angle against the ground under the wheel that's down. Stick pull (with throttle) sets the wheelie target; push with the front brake sets the stoppie target. Past `WheelieLoopDeg` or `StoppieLoopDeg` you bail. While on one wheel, yaw is damped. During a stoppie, the nose is also sprung toward the direction of travel, and the front brake eases off as the rear climbs past the target, because a front-brake stoppie is yaw-unstable.
- **Air.** `AirStickOverride` fades the trajectory assist while the stick is held, so you can flip. Once the stick has been used in a jump, `AirHoldDamp` stops rotation when it's released.
- **Landing.** `LandingAbsorb` cancels a share of pitch and roll spin on touchdown after more than 0.25 s of air.
- **Burnout.** Throttle plus brake below 3 m/s. The rear brake and traction assist let go, only `BurnoutPush` of the rear force moves the bike, the spinning tyre loses side grip (combined slip), and steer adds `BurnoutYawTorque` for donuts.
- **Level frame through flips.** `rightFlat` (level right axis) is kept on the same side as the bike's own right axis, and falls back to it near vertical, so it never flips as the nose passes 90°. Pitch is measured over the full ±180° against `headingFlat`. Without this, the lean reading jumped 180° mid-flip and the balance controller rolled the bike sideways.
- **Flip control.** With `AirFlipRateDeg` > 0, the stick sets a target spin rate rather than a torque. The rider builds up to that rate at `AirFlipResponse` (capped by `AirPitchTorque`) and then holds it, so a flip starts with a firm push and carries steady momentum instead of accelerating the whole way round. Releasing the stick lets `AirHoldDamp` bleed the spin off over about 0.4 s.
- **Roll axis.** With one wheel down or in the air, the lean controller rolls about the level heading instead of the bike's pitched forward axis, so roll torque doesn't leak into yaw during wheelies, stoppies and flips.

## Debug system contract

**Every feature registers its debug surface through `Dbg`. Nothing talks to the console UI directly.**

```csharp
Dbg.Float("bike.grip", "Tyre grip", () => T.Grip, v => T.Grip = v, 0.2f, 3f, 0.05f, help, owner: this, persist: true);
Dbg.Action("terrain.pack_all", "Pack entire plot", () => ..., help, this);
Dbg.Command("terrain.save", "[name]", help, args => ..., this, trainer: true, label: "Quick save track");
Dbg.Watch("bike.speed", () => $"{SpeedMs * 3.6f:0} km/h", this);
// and in _ExitTree:
Dbg.RemoveOwner(this);
```

- The **name prefix** decides which trainer tab an entry appears in. `category:` overrides it (for example, "Bike tuning").
- `persist: true` includes the value in `cvars.save` and `cvars.load`. Use it for tuning, not for transient state.
- Gameplay must read input through `GameInput.*`, never `Input.*`. When the console is open, `GameInput.Blocked` is set and gameplay sees neutral input.

## Input

All bindings are defined in code in `GameInput.DefineActions()`, which keeps them in one place and makes a rebinding menu easy later. Godot 4.5 and newer use SDL3 for gamepads, so the DualSense's touchpad click works as `JoyButton.Touchpad`. If Steam Input is turned on for the game, Steam may present the pad as an Xbox controller. The bindings still work, but the touchpad toggle then falls back to L3+R3.

## Physics settings

- Jolt Physics, 120 Hz ticks, and physics interpolation on.
- Anything moved in `_Process` (cameras, the build cursor) sets `PhysicsInterpolationMode = Off`.
- Collision layers are defined in `PhysicsLayers`.
