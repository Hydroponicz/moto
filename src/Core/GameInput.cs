using System.Collections.Generic;
using Godot;
using Moto.DebugTools;

namespace Moto.Core;

/// <summary>
/// Autoload. Defines every input action in code (so bindings live in one place and can be
/// re-bound later from an options menu) and is the single way gameplay reads input.
///
/// Gameplay must read input through these static helpers, never Input.* directly:
/// when the debug console is open <see cref="Blocked"/> is set and gameplay sees neutral input.
///
/// Button names follow Godot's SDL layout. On a PS5 DualSense:
///   A = Cross, B = Circle, X = Square, Y = Triangle,
///   Back = Create, Start = Options, Guide = PS, Touchpad = touchpad click,
///   LeftShoulder = L1, RightShoulder = R1, TriggerLeft = L2, TriggerRight = R2,
///   LeftStick = L3, RightStick = R3.
/// </summary>
public partial class GameInput : Node
{
    // ---- ride
    public const string Throttle = "throttle";
    public const string Brake = "brake";
    public const string RearBrake = "rear_brake";
    public const string SteerLeft = "steer_left";
    public const string SteerRight = "steer_right";
    public const string LeanForward = "lean_forward";
    public const string LeanBack = "lean_back";
    public const string ShiftUp = "shift_up";
    public const string ShiftDown = "shift_down";
    public const string ResetBike = "reset_bike";
    public const string CameraCycle = "camera_cycle";
    // ---- camera (right stick)
    public const string LookLeft = "look_left";
    public const string LookRight = "look_right";
    public const string LookUp = "look_up";
    public const string LookDown = "look_down";
    // ---- build / excavator
    public const string ToolDig = "tool_dig";
    public const string ToolDump = "tool_dump";
    public const string ToolSmooth = "tool_smooth";
    public const string ToolFlatten = "tool_flatten";
    public const string ToolPack = "tool_pack";
    public const string ToolWater = "tool_water";
    public const string BrushBigger = "brush_bigger";
    public const string BrushSmaller = "brush_smaller";
    public const string BrushStronger = "brush_stronger";
    public const string BrushWeaker = "brush_weaker";
    public const string ZoomIn = "zoom_in";
    public const string ZoomOut = "zoom_out";
    public const string BuildToolToggle = "build_tool_toggle";
    // ---- excavator (dig/dump/level/tamp/smooth/water reuse the build tool actions)
    public const string ExForward = "ex_forward";
    public const string ExBack = "ex_back";
    public const string ExTurnLeft = "ex_turn_left";
    public const string ExTurnRight = "ex_turn_right";
    public const string ExSwingLeft = "ex_swing_left";
    public const string ExSwingRight = "ex_swing_right";
    public const string ExReachOut = "ex_reach_out";
    public const string ExReachIn = "ex_reach_in";
    public const string ExRaise = "ex_raise";
    public const string ExLower = "ex_lower";
    public const string ExZoomIn = "ex_zoom_in";
    public const string ExZoomOut = "ex_zoom_out";
    // ---- bulldozer (drive and zoom reuse the excavator actions; R2/L2/✕/○ reuse the build tool actions)
    public const string DozerBladeUp = "dozer_blade_up";
    public const string DozerBladeDown = "dozer_blade_down";
    public const string DozerTiltLeft = "dozer_tilt_left";
    public const string DozerTiltRight = "dozer_tilt_right";
    // ---- global
    public const string ModeToggle = "mode_toggle";
    public const string Pause = "pause";
    // ---- debug console (never blocked)
    public const string DbgToggle = "dbg_toggle";
    public const string DbgUp = "dbg_up";
    public const string DbgDown = "dbg_down";
    public const string DbgLeft = "dbg_left";
    public const string DbgRight = "dbg_right";
    public const string DbgAccept = "dbg_accept";
    public const string DbgBack = "dbg_back";
    public const string DbgTabPrev = "dbg_tab_prev";
    public const string DbgTabNext = "dbg_tab_next";
    public const string DbgFine = "dbg_fine";
    public const string DbgPauseGame = "dbg_pause_game";

    /// <summary>True while the debug console owns input.</summary>
    public static bool Blocked { get; set; }
    /// <summary>True if the last meaningful input came from a gamepad (used for on-screen prompts).</summary>
    public static bool UsingGamepad { get; private set; } = true;
    /// <summary>Device id of the last gamepad that sent input (for rumble).</summary>
    public static int LastJoypad { get; private set; }
    public static bool RumbleEnabled = true;
    public static float RumbleScale = 1f;
    public static float StickDeadzone = 0.15f;
    public static float TriggerDeadzone = 0.05f;

    public override void _EnterTree()
    {
        ProcessMode = ProcessModeEnum.Always;
        DefineActions();
    }

    public override void _Ready()
    {
        Input.JoyConnectionChanged += (device, connected) =>
            Dbg.Log($"Gamepad {device} {(connected ? "connected" : "disconnected")}: {Input.GetJoyName((int)device)}");

        Dbg.Bool("input.rumble", "Rumble", () => RumbleEnabled, v => RumbleEnabled = v, "Controller vibration.", this, persist: true);
        Dbg.Float("input.rumble_scale", "Rumble strength", () => RumbleScale, v => RumbleScale = v, 0f, 2f, 0.1f, null, this, persist: true);
        Dbg.Float("input.stick_deadzone", "Stick deadzone", () => StickDeadzone, v => { StickDeadzone = v; DefineActions(); }, 0f, 0.5f, 0.01f, "Radial deadzone for the sticks.", this, persist: true);
        Dbg.Float("input.trigger_deadzone", "Trigger deadzone", () => TriggerDeadzone, v => { TriggerDeadzone = v; DefineActions(); }, 0f, 0.5f, 0.01f, null, this, persist: true);
        Dbg.Action("input.devices", "List gamepads", ListDevices, "Print connected gamepads and their GUIDs.", this);
        Dbg.Action("input.test_rumble", "Test rumble", () => Rumble(0.6f, 1f, 0.4f), null, this);
        Dbg.Watch("input.device", () => UsingGamepad ? $"pad {LastJoypad}" : "kb/mouse", this);
        Dbg.Watch("input.raw", () =>
            $"L({Dbg.F(Input.GetJoyAxis(LastJoypad, JoyAxis.LeftX))},{Dbg.F(Input.GetJoyAxis(LastJoypad, JoyAxis.LeftY))}) " +
            $"R({Dbg.F(Input.GetJoyAxis(LastJoypad, JoyAxis.RightX))},{Dbg.F(Input.GetJoyAxis(LastJoypad, JoyAxis.RightY))}) " +
            $"L2 {Dbg.F(Input.GetJoyAxis(LastJoypad, JoyAxis.TriggerLeft))} R2 {Dbg.F(Input.GetJoyAxis(LastJoypad, JoyAxis.TriggerRight))}", this);
    }

    public override void _Input(InputEvent e)
    {
        switch (e)
        {
            case InputEventJoypadButton jb:
                UsingGamepad = true; LastJoypad = jb.Device; break;
            case InputEventJoypadMotion jm when Mathf.Abs(jm.AxisValue) > 0.3f:
                UsingGamepad = true; LastJoypad = jm.Device; break;
            case InputEventKey:
            case InputEventMouseButton:
                UsingGamepad = false; break;
            case InputEventMouseMotion mm when mm.Relative.LengthSquared() > 4f:
                UsingGamepad = false; break;
        }
    }

    // ------------------------------------------------------------------ queries

    public static float Strength(string action) => Blocked ? 0f : Input.GetActionStrength(action);
    public static bool Held(string action) => !Blocked && Input.IsActionPressed(action);
    public static bool Pressed(string action) => !Blocked && Input.IsActionJustPressed(action);
    public static bool Released(string action) => !Blocked && Input.IsActionJustReleased(action);
    public static float Axis(string negative, string positive) => Blocked ? 0f : Input.GetAxis(negative, positive);
    public static Vector2 Vector(string negX, string posX, string negY, string posY)
        => Blocked ? Vector2.Zero : Input.GetVector(negX, posX, negY, posY, StickDeadzone);

    public static void Rumble(float weak, float strong, float duration)
    {
        if (!RumbleEnabled || !UsingGamepad) return;
        Input.StartJoyVibration(LastJoypad, Mathf.Clamp(weak * RumbleScale, 0, 1), Mathf.Clamp(strong * RumbleScale, 0, 1), duration);
    }

    private static void ListDevices()
    {
        var pads = Input.GetConnectedJoypads();
        if (pads.Count == 0) { Dbg.Log("No gamepads connected."); return; }
        foreach (int id in pads)
            Dbg.Log($"  [{id}] {Input.GetJoyName(id)}  guid={Input.GetJoyGuid(id)}");
    }

    // ------------------------------------------------------------------ bindings

    private static void DefineActions()
    {
        float stick = StickDeadzone, trig = TriggerDeadzone;

        // Ride
        Bind(Throttle, trig, Axis(JoyAxis.TriggerRight, 1), Key(Godot.Key.W), Key(Godot.Key.Up));
        Bind(Brake, trig, Axis(JoyAxis.TriggerLeft, 1), Key(Godot.Key.S), Key(Godot.Key.Down));
        Bind(RearBrake, 0.5f, Btn(JoyButton.B), Key(Godot.Key.Space));
        Bind(SteerLeft, stick, Axis(JoyAxis.LeftX, -1), Key(Godot.Key.A), Key(Godot.Key.Left));
        Bind(SteerRight, stick, Axis(JoyAxis.LeftX, 1), Key(Godot.Key.D), Key(Godot.Key.Right));
        Bind(LeanForward, stick, Axis(JoyAxis.LeftY, -1), Key(Godot.Key.I));
        Bind(LeanBack, stick, Axis(JoyAxis.LeftY, 1), Key(Godot.Key.K));
        Bind(ShiftUp, 0.5f, Btn(JoyButton.RightShoulder), Key(Godot.Key.E));
        Bind(ShiftDown, 0.5f, Btn(JoyButton.LeftShoulder), Key(Godot.Key.Q));
        Bind(ResetBike, 0.5f, Btn(JoyButton.Back), Key(Godot.Key.R));
        Bind(CameraCycle, 0.5f, Btn(JoyButton.RightStick), Key(Godot.Key.C));

        // Camera
        Bind(LookLeft, stick, Axis(JoyAxis.RightX, -1), Key(Godot.Key.Kp4));
        Bind(LookRight, stick, Axis(JoyAxis.RightX, 1), Key(Godot.Key.Kp6));
        Bind(LookUp, stick, Axis(JoyAxis.RightY, -1), Key(Godot.Key.Kp8));
        Bind(LookDown, stick, Axis(JoyAxis.RightY, 1), Key(Godot.Key.Kp2));

        // Build
        Bind(ToolDig, trig, Axis(JoyAxis.TriggerRight, 1), Mouse(MouseButton.Left));
        Bind(ToolDump, trig, Axis(JoyAxis.TriggerLeft, 1), Mouse(MouseButton.Right));
        Bind(ToolSmooth, 0.5f, Btn(JoyButton.X), Key(Godot.Key.Key1));
        Bind(ToolFlatten, 0.5f, Btn(JoyButton.A), Key(Godot.Key.Key2));
        Bind(ToolPack, 0.5f, Btn(JoyButton.B), Key(Godot.Key.Key3));
        Bind(ToolWater, 0.5f, Btn(JoyButton.Back), Key(Godot.Key.Key4)); // Create: only read in build mode
        Bind(BrushBigger, 0.5f, Btn(JoyButton.DpadRight), Key(Godot.Key.Bracketright));
        Bind(BrushSmaller, 0.5f, Btn(JoyButton.DpadLeft), Key(Godot.Key.Bracketleft));
        Bind(BrushStronger, 0.5f, Btn(JoyButton.DpadUp), Key(Godot.Key.Equal));
        Bind(BrushWeaker, 0.5f, Btn(JoyButton.DpadDown), Key(Godot.Key.Minus));
        Bind(ZoomIn, 0.5f, Btn(JoyButton.RightShoulder), Mouse(MouseButton.WheelUp));
        Bind(ZoomOut, 0.5f, Btn(JoyButton.LeftShoulder), Mouse(MouseButton.WheelDown));
        Bind(BuildToolToggle, 0.5f, Btn(JoyButton.LeftStick), Key(Godot.Key.B));

        // Excavator: left stick drives the tracks, right stick swings the cab and reaches the arm.
        Bind(ExForward, stick, Axis(JoyAxis.LeftY, -1), Key(Godot.Key.W));
        Bind(ExBack, stick, Axis(JoyAxis.LeftY, 1), Key(Godot.Key.S));
        Bind(ExTurnLeft, stick, Axis(JoyAxis.LeftX, -1), Key(Godot.Key.A));
        Bind(ExTurnRight, stick, Axis(JoyAxis.LeftX, 1), Key(Godot.Key.D));
        Bind(ExSwingLeft, stick, Axis(JoyAxis.RightX, -1), Key(Godot.Key.J));
        Bind(ExSwingRight, stick, Axis(JoyAxis.RightX, 1), Key(Godot.Key.L));
        Bind(ExReachOut, stick, Axis(JoyAxis.RightY, -1), Key(Godot.Key.I));
        Bind(ExReachIn, stick, Axis(JoyAxis.RightY, 1), Key(Godot.Key.K));
        Bind(ExRaise, 0.5f, Btn(JoyButton.RightShoulder), Key(Godot.Key.R));
        Bind(ExLower, 0.5f, Btn(JoyButton.LeftShoulder), Key(Godot.Key.F));
        Bind(ExZoomIn, 0.5f, Btn(JoyButton.DpadUp), Mouse(MouseButton.WheelUp), Key(Godot.Key.Z));
        Bind(ExZoomOut, 0.5f, Btn(JoyButton.DpadDown), Mouse(MouseButton.WheelDown), Key(Godot.Key.X));

        // Bulldozer: right stick raises / lowers the blade, L1/R1 tilt it.
        Bind(DozerBladeUp, stick, Axis(JoyAxis.RightY, -1), Key(Godot.Key.I));
        Bind(DozerBladeDown, stick, Axis(JoyAxis.RightY, 1), Key(Godot.Key.K));
        Bind(DozerTiltLeft, 0.5f, Btn(JoyButton.LeftShoulder), Key(Godot.Key.J));
        Bind(DozerTiltRight, 0.5f, Btn(JoyButton.RightShoulder), Key(Godot.Key.L));

        // Global
        Bind(ModeToggle, 0.5f, Btn(JoyButton.Y), Key(Godot.Key.Tab));
        Bind(Pause, 0.5f, Btn(JoyButton.Start), Key(Godot.Key.Escape));

        // Debug console. Touchpad click toggles; L3+R3 chord is handled in DebugConsole as a fallback.
        Bind(DbgToggle, 0.5f, Btn(JoyButton.Touchpad), Key(Godot.Key.Quoteleft), Key(Godot.Key.F1));
        Bind(DbgUp, 0.5f, Btn(JoyButton.DpadUp), Axis(JoyAxis.LeftY, -1), Key(Godot.Key.Up));
        Bind(DbgDown, 0.5f, Btn(JoyButton.DpadDown), Axis(JoyAxis.LeftY, 1), Key(Godot.Key.Down));
        Bind(DbgLeft, 0.5f, Btn(JoyButton.DpadLeft), Axis(JoyAxis.LeftX, -1), Key(Godot.Key.Left));
        Bind(DbgRight, 0.5f, Btn(JoyButton.DpadRight), Axis(JoyAxis.LeftX, 1), Key(Godot.Key.Right));
        Bind(DbgAccept, 0.5f, Btn(JoyButton.A), Key(Godot.Key.Enter), Key(Godot.Key.KpEnter));
        Bind(DbgBack, 0.5f, Btn(JoyButton.B), Key(Godot.Key.Escape));
        Bind(DbgTabPrev, 0.5f, Btn(JoyButton.LeftShoulder), Key(Godot.Key.Pageup));
        Bind(DbgTabNext, 0.5f, Btn(JoyButton.RightShoulder), Key(Godot.Key.Pagedown));
        Bind(DbgFine, 0.5f, Btn(JoyButton.X), Key(Godot.Key.Shift));
        Bind(DbgPauseGame, 0.5f, Btn(JoyButton.Y), Key(Godot.Key.F2));
    }

    private static void Bind(string action, float deadzone, params InputEvent[] events)
    {
        if (InputMap.HasAction(action)) InputMap.EraseAction(action);
        InputMap.AddAction(action, deadzone);
        foreach (var ev in events) InputMap.ActionAddEvent(action, ev);
    }

    private static InputEvent Key(Key k) => new InputEventKey { PhysicalKeycode = k };
    private static InputEvent Btn(JoyButton b) => new InputEventJoypadButton { ButtonIndex = b, Device = -1 };
    private static InputEvent Axis(JoyAxis a, float dir) => new InputEventJoypadMotion { Axis = a, AxisValue = dir, Device = -1 };
    private static InputEvent Mouse(MouseButton b) => new InputEventMouseButton { ButtonIndex = b };
}
