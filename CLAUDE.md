# Moto Club: notes for Claude

Godot **4.7.2 .NET (C#)** game for Steam: build dirt bike tracks with an excavator and run a moto club that NPC riders pay to ride. The owner tests on a **PS5 DualSense**, so design for the controller first.

## Rules
- **Every new feature registers debug commands, trainer entries and watches through `Dbg`** (see `docs/ARCHITECTURE.md` → "Debug system contract"). Name them `<feature>.<thing>`, call `Dbg.RemoveOwner(this)` in `_ExitTree`, and mark tuning values `persist: true`.
- Gameplay reads input only through `GameInput` (it's blocked while the console is open). Add new bindings in `GameInput.DefineActions()` for both the pad and the keyboard.
- Terrain edits go through `DeformableTerrain` methods, which return the m³ moved. Never create or destroy dirt outside the stockpile and debug stamps.
- Nodes moved in `_Process` set `PhysicsInterpolationMode = Off`. Physics runs at 120 Hz on Jolt.
- Add or extend `SelfTest` checks for new systems when it's practical.

## Build and verify
```bash
dotnet build
```

```bash
godot --headless --path . -- --selftest --no-cvars
```

- `dotnet build` must report 0 warnings.
- The self test exits 0 when it passes.

For a visual check without a GPU, use `xvfb-run` with `--rendering-driver opengl3`, plus `-- --exec "after 3 game.screenshot name; after 4 game.quit"`. Screenshots land in `user://screenshots`.
