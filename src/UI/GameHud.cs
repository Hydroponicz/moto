using Godot;
using Moto.Bike;
using Moto.Build;
using Moto.Core;

namespace Moto.UI;

/// <summary>Player-facing HUD (not debug): speed/gear in ride mode, tool info in build mode, prompts, pause.</summary>
public partial class GameHud : CanvasLayer
{
    public DirtBike Bike;
    public TerraformTool Build;
    public Excavator Excavator;
    public Bulldozer Dozer;
    public System.Func<Seat> CurrentSeat;

    private Label _mode, _main, _hint, _center, _paused;
    private ProgressBar _rpm;
    private double _centerTimer;

    public override void _Ready()
    {
        Layer = 10;
        ProcessMode = ProcessModeEnum.Always; // handles unpausing

        var root = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(root);

        _mode = MakeLabel(26, new Color(1f, 0.75f, 0.35f));
        _mode.Position = new Vector2(24, 18);
        root.AddChild(_mode);

        var bottom = new VBoxContainer();
        bottom.SetAnchorsPreset(Control.LayoutPreset.BottomLeft);
        bottom.GrowVertical = Control.GrowDirection.Begin;
        bottom.OffsetLeft = 24; bottom.OffsetBottom = -20;
        root.AddChild(bottom);
        _main = MakeLabel(30, Colors.White);
        bottom.AddChild(_main);
        _rpm = new ProgressBar { MinValue = 0, MaxValue = 1, CustomMinimumSize = new Vector2(320, 12), ShowPercentage = false };
        bottom.AddChild(_rpm);
        _hint = MakeLabel(15, new Color(0.85f, 0.85f, 0.85f));
        bottom.AddChild(_hint);

        _center = MakeLabel(44, new Color(1f, 0.85f, 0.3f));
        _center.SetAnchorsPreset(Control.LayoutPreset.CenterTop);
        _center.HorizontalAlignment = HorizontalAlignment.Center;
        _center.GrowHorizontal = Control.GrowDirection.Both;
        _center.OffsetTop = 120;
        root.AddChild(_center);

        _paused = MakeLabel(64, Colors.White);
        _paused.Text = "PAUSED";
        _paused.SetAnchorsPreset(Control.LayoutPreset.Center);
        _paused.GrowHorizontal = Control.GrowDirection.Both;
        _paused.GrowVertical = Control.GrowDirection.Both;
        root.AddChild(_paused);
    }

    private static Label MakeLabel(int size, Color c)
    {
        var l = new Label { MouseFilter = Control.MouseFilterEnum.Ignore };
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", c);
        l.AddThemeColorOverride("font_outline_color", Colors.Black);
        l.AddThemeConstantOverride("outline_size", 6);
        return l;
    }

    public void Flash(string text, double seconds = 1.6)
    {
        _center.Text = text;
        _centerTimer = seconds;
    }

    public override void _Process(double delta)
    {
        if (GameInput.Pressed(GameInput.Pause)) GetTree().Paused = !GetTree().Paused;
        _paused.Visible = GetTree().Paused;

        _centerTimer -= delta;
        _center.Visible = _centerTimer > 0;

        bool pad = GameInput.UsingGamepad;
        Seat seat = CurrentSeat?.Invoke() ?? Seat.Bike;
        if (seat == Seat.Excavator && Excavator != null)
        {
            var ex = Excavator;
            _mode.Text = "EXCAVATOR";
            string stock = Build.InfiniteDirt ? "∞" : $"{Build.Stockpile:0}/{Build.StockpileCapacity:0} m³";
            string op = ex.CurrentOp switch
            {
                ExcavatorOp.None => "",
                ExcavatorOp.Dig => "   ·   DIG",
                ExcavatorOp.Dump => "   ·   DUMP",
                ExcavatorOp.Level => $"   ·   LEVEL to {ex.LevelHeight:0.0} m",
                _ => $"   ·   {ex.CurrentOp.ToString().ToUpper()}",
            };
            _main.Text = $"Bucket {ex.Load:0.0}/{ex.BucketCapacity:0.0} m³" + (ex.UseStockpile ? $"   ·   Stockpile {stock}" : "") + $"   ·   Ø {ex.Spread * 2:0.0} m" + op
                         + (ex.ClimbBlocked ? "   ·   TOO STEEP" : "");
            if (Build.StockWarning != "") Flash(Build.StockWarning, 0.3);
            _rpm.Visible = true;
            _rpm.Value = ex.BucketCapacity > 0 ? ex.Load / ex.BucketCapacity : 0;
            _hint.Text = pad
                ? "L-stick drive · R-stick swing / reach · R2 dig · L2 dump · R1/L1 raise/lower · ✕ level · ○ tamp · □ smooth · D-pad ←→ size ↑↓ zoom · L3 brush tools · △ bulldozer (hold: bike)"
                : "WASD drive · J/L swing · I/K reach · LMB dig · RMB dump · R/F raise/lower · 2 level · 3 tamp · 1 smooth · [ ] size · Z/X zoom · B brush tools · Tab bulldozer (hold: bike)";
        }
        else if (seat == Seat.Dozer && Dozer != null)
        {
            var dz = Dozer;
            _mode.Text = "BULLDOZER";
            string op = dz.CurrentOp switch
            {
                DozerOp.Cut => $"   ·   CUT {dz.CutDepth * 100f:0} cm",
                DozerOp.Spread => "   ·   SPREAD",
                DozerOp.GradeLock => $"   ·   GRADE LOCK {dz.GradeY:0.00} m",
                _ => "",
            };
            float edge = dz.EdgeAboveGround * 100f;
            string blade = edge > 150f ? "raised" : edge < -2f ? $"{-edge:0} cm deep" : edge > 2f ? $"{edge:0} cm up" : "on the ground";
            _main.Text = $"Blade {blade}" + (Mathf.Abs(dz.TiltDeg) > 0.5f ? $"   ·   tilt {dz.TiltDeg:+0;-0}°" : "") + $"   ·   pushing {dz.Heap:0.0} m³" + op
                         + (dz.ClimbBlocked ? "   ·   TOO STEEP" : "");
            if (Build.StockWarning != "") Flash(Build.StockWarning, 0.3);
            _rpm.Visible = true;
            _rpm.Value = dz.BladeCapacity > 0 ? Mathf.Clamp(dz.Heap / dz.BladeCapacity, 0f, 1f) : 0;
            _hint.Text = pad
                ? "L-stick drive · R-stick blade ↑↓ · R2 cut · L2 spread · L1/R1 tilt · ✕ grade lock · ○ blade reset · D-pad ↑↓ zoom · L3 brush tools · △ bike"
                : "WASD drive · I/K blade · LMB cut · RMB spread · J/L tilt · 2 grade lock · 3 blade reset · Z/X zoom · B brush tools · Tab bike";
        }
        else if (seat == Seat.Brush && Build != null)
        {
            _mode.Text = "BUILD";
            string stock = Build.InfiniteDirt ? "∞" : $"{Build.Stockpile:0.0}/{Build.StockpileCapacity:0} m³";
            _main.Text = $"Dirt {stock}   ·   Ø {Build.Radius * 2:0.0} m   ·   power {Build.Strength:0.0}x" + (Build.CurrentOp != TerraformOp.None ? $"   ·   {Build.CurrentOp.ToString().ToUpper()}" : "");
            if (Build.StockWarning != "") Flash(Build.StockWarning, 0.3);
            _rpm.Visible = false;
            _hint.Text = pad
                ? "L-stick move · R-stick orbit · L1/R1 zoom · R2 dig (+dirt) · L2 dump (−dirt) · □ smooth · ✕ flatten · ○ pack · D-pad size/power · L3 back to the machine · △ bike"
                : "Mouse aim · WASD move · MMB/QE orbit · wheel zoom · LMB dig (+dirt) · RMB dump (−dirt) · 1 smooth · 2 flatten · 3 pack · [ ] size · -/= power · B back to the machine · Tab bike";
        }
        else if (Bike != null)
        {
            _mode.Text = "RIDE";
            _main.Text = Bike.Crashed ? "BAIL!" : $"{Mathf.Abs(Bike.SpeedMs) * 3.6f:0} km/h   G{Bike.Gear}";
            _rpm.Visible = true;
            _rpm.Value = Bike.Rpm / Bike.T.Redline;
            _hint.Text = pad
                ? "R2 throttle · L2 brake · ○ rear brake · L-stick steer/lean · R-stick look · R3 camera · Create reset · △ excavator · touchpad debug"
                : "W throttle · S brake · Space rear brake · A/D steer · I/K lean · C camera · R reset · Tab excavator · ` debug";
        }
    }
}
