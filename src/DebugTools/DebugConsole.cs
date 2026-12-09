using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Moto.Core;

namespace Moto.DebugTools;

/// <summary>
/// Autoload. Trainer-style debug menu + text console, usable entirely from a controller.
///
///  Open/close : touchpad click, L3+R3, ` (backtick) or F1
///  Controller : L1/R1 tab · D-pad/left stick select · D-pad left/right adjust (hold Square for fine)
///               Cross activate/toggle · Triangle pause game · Circle close
///  Keyboard   : type a command (Tab completes, Up/Down history) · PgUp/PgDn tabs · Esc close
///
/// Everything shown here comes from <see cref="Dbg"/>; features never touch this class directly.
/// </summary>
public partial class DebugConsole : CanvasLayer
{
    public static DebugConsole Instance { get; private set; }
    public bool IsOpen { get; private set; }

    // Settings (also exposed as cvars)
    public bool PauseWhenOpen;
    public bool ShowWatches = true;
    public float Opacity = 0.88f;

    private Control _root;
    private PanelContainer _panel;
    private HBoxContainer _tabBar;
    private ScrollContainer _scroll;
    private VBoxContainer _list;
    private Label _helpLabel;
    private RichTextLabel _log;
    private LineEdit _input;
    private Label _footer;
    private Label _watchLabel;
    private PanelContainer _watchPanel;
    private Font _mono;

    private List<string> _tabs = new();
    private int _tabIndex;
    private int _sel;
    private readonly List<DebugEntry> _visible = new();
    private readonly List<(PanelContainer row, Label name, Label value)> _rows = new();
    private bool _listDirty = true;

    private readonly List<string> _history = new();
    private int _historyPos = -1;
    private List<string> _completions;
    private int _completionIndex;

    // D-pad auto-repeat
    private string _repeatAction;
    private double _repeatTimer;
    private int _repeatCount;
    private ulong _closedOnFrame;
    private bool _pausedByConsole;
    private double _watchTimer;

    private static readonly Color SelColor = new(0.95f, 0.55f, 0.15f, 0.9f);
    private static readonly Color RowColor = new(1, 1, 1, 0.04f);

    public override void _EnterTree()
    {
        Instance = this;
        Layer = 128;
        ProcessMode = ProcessModeEnum.Always;
    }

    public override void _Ready()
    {
        _mono = new SystemFont { FontNames = new[] { "JetBrains Mono", "Consolas", "DejaVu Sans Mono", "monospace" } };
        BuildUi();
        SetOpen(false);

        Dbg.Changed += () => _listDirty = true;
        Dbg.Logged += OnLogged;
        foreach (var (text, level) in Dbg.LogHistory) AppendLog(text, level);

        Dbg.Bool("console.pause_on_open", "Pause when open", () => PauseWhenOpen, v => PauseWhenOpen = v, "Pause the game whenever the console is opened.", this, persist: true);
        Dbg.Bool("hud.watches", "Watch HUD", () => ShowWatches, v => ShowWatches = v, "Show live debug values top-right.", this, persist: true);
        Dbg.Float("console.opacity", "Console opacity", () => Opacity, v => { Opacity = v; ApplyOpacity(); }, 0.3f, 1f, 0.05f, null, this, persist: true);
        Dbg.Command("clear", "", "Clear the console log.", _ => { Dbg.ClearLog(); _log.Clear(); }, this);
        Dbg.Command("console.close", "", "Close the console.", _ => SetOpen(false), this);
        Dbg.Command("console.open", "[tab]", "Open the console, optionally on a tab (e.g. 'console.open Bike').", a =>
        {
            SetOpen(true);
            if (a.Length > 0)
            {
                RebuildList();
                int i = _tabs.FindIndex(t => t.Equals(string.Join(" ", a), StringComparison.OrdinalIgnoreCase));
                if (i >= 0) { _tabIndex = i; _sel = 0; _listDirty = true; }
            }
        }, this);
        Dbg.Command("after", "<seconds> <command…>", "Run a command after a delay (game time, ignores pause). Chain with ';' inside quotes.", a =>
        {
            if (a.Length < 2) throw new ArgumentException("usage: after <seconds> <command…>");
            float sec = Dbg.ParseFloat(a[0]);
            string cmd = string.Join(" ", a.Skip(1));
            GetTree().CreateTimer(sec, true, false, true).Timeout += () => Dbg.Execute(cmd);
        }, this);

        // Load tuning saved from a previous session (quietly; file may not exist yet).
        CallDeferred(MethodName.LoadSavedCvars);
    }

    private void LoadSavedCvars()
    {
        var args = OS.GetCmdlineUserArgs();
        if (Array.IndexOf(args, "--no-cvars") < 0)
        {
            int n = Dbg.LoadCvars(Dbg.DefaultCvarFile, null, quiet: true);
            if (n > 0) Dbg.Log($"Loaded {n} saved cvars from {Dbg.DefaultCvarFile} (cvars.reset to undo).");
        }
        // Launch-time commands:  godot --path . -- --exec "bike.grip 1.4; terrain.view Grip"
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--exec") Dbg.Execute(args[i + 1]);
    }

    // ================================================================== UI construction

    private void BuildUi()
    {
        _root = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        _root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        AddChild(_root);

        _panel = new PanelContainer();
        _panel.SetAnchorsPreset(Control.LayoutPreset.LeftWide);
        _panel.OffsetRight = 640;
        _root.AddChild(_panel);
        ApplyOpacity();

        var margin = new MarginContainer();
        foreach (var side in new[] { "left", "right", "top", "bottom" }) margin.AddThemeConstantOverride("margin_" + side, 10);
        _panel.AddChild(margin);

        var v = new VBoxContainer();
        v.AddThemeConstantOverride("separation", 6);
        margin.AddChild(v);

        var title = MakeLabel("MOTO CLUB  ·  DEBUG TRAINER", 18, new Color(1f, 0.7f, 0.3f));
        v.AddChild(title);

        _tabBar = new HBoxContainer();
        _tabBar.AddThemeConstantOverride("separation", 4);
        var tabScroll = new ScrollContainer { HorizontalScrollMode = ScrollContainer.ScrollMode.ShowNever, VerticalScrollMode = ScrollContainer.ScrollMode.Disabled, CustomMinimumSize = new Vector2(0, 30) };
        tabScroll.AddChild(_tabBar);
        v.AddChild(tabScroll);

        _scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1.6f, HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _list = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _list.AddThemeConstantOverride("separation", 2);
        _scroll.AddChild(_list);
        v.AddChild(_scroll);

        _helpLabel = MakeLabel("", 13, new Color(0.75f, 0.75f, 0.75f));
        _helpLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _helpLabel.CustomMinimumSize = new Vector2(0, 36);
        v.AddChild(_helpLabel);

        v.AddChild(new HSeparator());

        _log = new RichTextLabel
        {
            BbcodeEnabled = true,
            ScrollFollowing = true,
            SelectionEnabled = true,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            FocusMode = Control.FocusModeEnum.None,
        };
        _log.AddThemeFontOverride("normal_font", _mono);
        _log.AddThemeFontSizeOverride("normal_font_size", 13);
        v.AddChild(_log);

        _input = new LineEdit
        {
            PlaceholderText = "command…  (Tab: complete · ↑↓: history · 'help')",
            FocusMode = Control.FocusModeEnum.Click,
            CaretBlink = true,
        };
        _input.AddThemeFontOverride("font", _mono);
        _input.TextSubmitted += OnSubmit;
        _input.TextChanged += _ => _completions = null;
        v.AddChild(_input);

        _footer = MakeLabel("", 12, new Color(0.6f, 0.6f, 0.6f));
        _footer.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        v.AddChild(_footer);

        // Watch HUD (visible even when the console is closed)
        _watchPanel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _watchPanel.SetAnchorsPreset(Control.LayoutPreset.TopRight);
        _watchPanel.GrowHorizontal = Control.GrowDirection.Begin;
        _watchPanel.OffsetLeft = -10; _watchPanel.OffsetTop = 10; _watchPanel.OffsetRight = -10;
        _watchPanel.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0, 0, 0, 0.45f), ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 6, ContentMarginBottom = 6, CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4, CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4 });
        _watchLabel = MakeLabel("", 13, new Color(0.85f, 1f, 0.85f));
        _watchPanel.AddChild(_watchLabel);
        _root.AddChild(_watchPanel);
    }

    private Label MakeLabel(string text, int size, Color color)
    {
        var l = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore };
        l.AddThemeFontOverride("font", _mono);
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", color);
        return l;
    }

    private void ApplyOpacity()
    {
        if (_panel == null) return;
        _panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.06f, 0.06f, 0.08f, Opacity) });
    }

    // ================================================================== open / close

    public void Toggle() => SetOpen(!IsOpen);

    public void SetOpen(bool open)
    {
        IsOpen = open;
        _panel.Visible = open;
        if (open)
        {
            GameInput.Blocked = true;
            _listDirty = true;
            if (PauseWhenOpen && !GetTree().Paused) { GetTree().Paused = true; _pausedByConsole = true; }
            if (!GameInput.UsingGamepad) _input.CallDeferred(Control.MethodName.GrabFocus);
        }
        else
        {
            // Keep gameplay blocked until next frame so the closing button press
            // (Circle/Esc) isn't also seen as a gameplay "just pressed".
            _closedOnFrame = Engine.GetProcessFrames();
            _input.ReleaseFocus();
            if (_pausedByConsole) { GetTree().Paused = false; _pausedByConsole = false; }
        }
    }

    // ================================================================== input

    public override void _Input(InputEvent e)
    {
        // Toggle works everywhere.
        if (e.IsActionPressed(GameInput.DbgToggle, false) || IsStickChord(e))
        {
            Toggle();
            GetViewport().SetInputAsHandled();
            return;
        }
        if (!IsOpen) return;

        bool typing = _input.HasFocus();

        if (typing)
        {
            if (e is InputEventKey { Pressed: true } k)
            {
                switch (k.Keycode)
                {
                    case Key.Up: HistoryStep(-1); Handled(); return;
                    case Key.Down: HistoryStep(+1); Handled(); return;
                    case Key.Tab: AutoComplete(k.ShiftPressed ? -1 : 1); Handled(); return;
                    case Key.Escape:
                        if (_input.Text.Length > 0) _input.Clear(); else _input.ReleaseFocus();
                        Handled(); return;
                    case Key.Pageup: SwitchTab(-1); Handled(); return;
                    case Key.Pagedown: SwitchTab(1); Handled(); return;
                }
            }
            // Gamepad input while typing: drop keyboard focus and navigate instead.
            if (e is InputEventJoypadButton { Pressed: true }) _input.ReleaseFocus();
            else return;
        }

        // Start typing on any printable key.
        if (e is InputEventKey { Pressed: true } key && key.Unicode > 31 && key.Unicode != '`')
        {
            _input.GrabFocus();
            return; // let the LineEdit receive it
        }

        if (e.IsActionPressed(GameInput.DbgBack, false)) { SetOpen(false); Handled(); return; }
        if (e.IsActionPressed(GameInput.DbgAccept, false)) { ActivateSelected(); Handled(); return; }
        if (e.IsActionPressed(GameInput.DbgTabPrev, false)) { SwitchTab(-1); Handled(); return; }
        if (e.IsActionPressed(GameInput.DbgTabNext, false)) { SwitchTab(1); Handled(); return; }
        if (e.IsActionPressed(GameInput.DbgPauseGame, false))
        {
            GetTree().Paused = !GetTree().Paused;
            _pausedByConsole = false;
            Dbg.Log(GetTree().Paused ? "Game paused" : "Game resumed");
            Handled(); return;
        }

        foreach (var dir in new[] { GameInput.DbgUp, GameInput.DbgDown, GameInput.DbgLeft, GameInput.DbgRight })
        {
            if (e.IsActionPressed(dir, false))
            {
                Navigate(dir);
                _repeatAction = dir; _repeatTimer = 0.35; _repeatCount = 0;
                Handled(); return;
            }
        }

        // Swallow other gamepad input while open.
        if (e is InputEventJoypadButton or InputEventJoypadMotion) Handled();
    }

    private bool IsStickChord(InputEvent e)
    {
        if (e is not InputEventJoypadButton { Pressed: true } jb) return false;
        return (jb.ButtonIndex == JoyButton.LeftStick && Input.IsJoyButtonPressed(jb.Device, JoyButton.RightStick))
            || (jb.ButtonIndex == JoyButton.RightStick && Input.IsJoyButtonPressed(jb.Device, JoyButton.LeftStick));
    }

    private void Handled() => GetViewport().SetInputAsHandled();

    public override void _Process(double delta)
    {
        if (!IsOpen && GameInput.Blocked && Engine.GetProcessFrames() > _closedOnFrame)
            GameInput.Blocked = false;

        UpdateWatches(delta);
        if (!IsOpen) return;

        if (_listDirty) RebuildList();
        RefreshValues();
        UpdateRepeat(delta);
        _footer.Text = GameInput.UsingGamepad
            ? "L1/R1 tab · ↕ select · ↔ adjust (hold □ fine) · ✕ activate · △ pause game · ○ close"
            : "PgUp/PgDn tab · ↑↓ select · ←→ adjust (Shift fine) · Enter activate · F2 pause · Esc close · type to run commands";
    }

    private void UpdateRepeat(double delta)
    {
        if (_repeatAction == null || _input.HasFocus()) return;
        if (!Input.IsActionPressed(_repeatAction)) { _repeatAction = null; return; }
        _repeatTimer -= delta;
        if (_repeatTimer > 0) return;
        _repeatCount++;
        // accelerate the longer you hold
        _repeatTimer = _repeatCount > 20 ? 0.02 : _repeatCount > 8 ? 0.045 : 0.08;
        Navigate(_repeatAction);
    }

    private void Navigate(string dir)
    {
        if (_visible.Count == 0) return;
        bool fine = Input.IsActionPressed(GameInput.DbgFine);
        switch (dir)
        {
            case GameInput.DbgUp: Select(_sel - 1); break;
            case GameInput.DbgDown: Select(_sel + 1); break;
            case GameInput.DbgLeft: AdjustSelected(-1, fine); break;
            case GameInput.DbgRight: AdjustSelected(1, fine); break;
        }
    }

    // ================================================================== trainer list

    private void RebuildList()
    {
        _listDirty = false;
        string currentTab = _tabs.Count > 0 && _tabIndex < _tabs.Count ? _tabs[_tabIndex] : null;
        _tabs = Dbg.TrainerCategories();
        _tabIndex = currentTab != null ? Math.Max(0, _tabs.IndexOf(currentTab)) : 0;

        foreach (var c in _tabBar.GetChildren()) c.QueueFree();
        for (int i = 0; i < _tabs.Count; i++)
        {
            bool active = i == _tabIndex;
            var tab = new PanelContainer();
            tab.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = active ? SelColor : new Color(1, 1, 1, 0.08f),
                ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 2, ContentMarginBottom = 2,
                CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4,
            });
            tab.AddChild(MakeLabel(_tabs[i], 14, active ? Colors.Black : Colors.White));
            int idx = i;
            tab.GuiInput += ev => { if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left }) { _tabIndex = idx; _sel = 0; _listDirty = true; } };
            _tabBar.AddChild(tab);
        }

        foreach (var c in _list.GetChildren()) c.QueueFree();
        _rows.Clear();
        _visible.Clear();
        if (_tabs.Count == 0) return;
        string cat = _tabs[_tabIndex];
        _visible.AddRange(Dbg.Entries.Where(e => e.ShowInTrainer && e.Category == cat));

        for (int i = 0; i < _visible.Count; i++)
        {
            var row = new PanelContainer();
            var h = new HBoxContainer();
            var name = MakeLabel(_visible[i].Label, 15, Colors.White);
            name.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            name.ClipText = true;
            var value = MakeLabel("", 15, new Color(0.6f, 0.9f, 1f));
            value.HorizontalAlignment = HorizontalAlignment.Right;
            h.AddChild(name); h.AddChild(value);
            row.AddChild(h);
            int idx = i;
            row.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton { Pressed: true } mb)
                {
                    Select(idx);
                    if (mb.ButtonIndex == MouseButton.Left) ActivateSelected();
                    else if (mb.ButtonIndex == MouseButton.WheelUp) AdjustSelected(1, Input.IsKeyPressed(Key.Shift));
                    else if (mb.ButtonIndex == MouseButton.WheelDown) AdjustSelected(-1, Input.IsKeyPressed(Key.Shift));
                }
            };
            _list.AddChild(row);
            _rows.Add((row, name, value));
        }
        Select(Math.Clamp(_sel, 0, Math.Max(0, _visible.Count - 1)));
    }

    private void RefreshValues()
    {
        for (int i = 0; i < _rows.Count && i < _visible.Count; i++)
        {
            var e = _visible[i];
            _rows[i].value.Text = e switch
            {
                DebugAction => "▶",
                DebugBool b => b.Value ? "[ ON  ]" : "[ off ]",
                DebugFloat f => $"‹ {f.Value.ToString(f.Format, System.Globalization.CultureInfo.InvariantCulture)} ›",
                DebugInt n => $"‹ {n.Value} ›",
                DebugEnum en => $"‹ {en.ValueText} ›",
                _ => e.ValueText,
            };
        }
    }

    private void Select(int index)
    {
        if (_visible.Count == 0) { _helpLabel.Text = ""; return; }
        _sel = (index + _visible.Count) % _visible.Count;
        for (int i = 0; i < _rows.Count; i++)
        {
            _rows[i].row.AddThemeStyleboxOverride("panel", new StyleBoxFlat
            {
                BgColor = i == _sel ? SelColor : (i % 2 == 0 ? RowColor : Colors.Transparent),
                ContentMarginLeft = 6, ContentMarginRight = 6, ContentMarginTop = 1, ContentMarginBottom = 1,
            });
            _rows[i].name.AddThemeColorOverride("font_color", i == _sel ? Colors.Black : Colors.White);
            _rows[i].value.AddThemeColorOverride("font_color", i == _sel ? Colors.Black : new Color(0.6f, 0.9f, 1f));
        }
        var e = _visible[_sel];
        _helpLabel.Text = $"{e.Name}" + (string.IsNullOrEmpty(e.Help) ? "" : "  —  " + e.Help);
        if (_sel < _rows.Count) _scroll.CallDeferred(ScrollContainer.MethodName.EnsureControlVisible, _rows[_sel].row);
    }

    private void SwitchTab(int dir)
    {
        if (_tabs.Count == 0) return;
        _tabIndex = (_tabIndex + dir + _tabs.Count) % _tabs.Count;
        _sel = 0;
        _listDirty = true;
    }

    private void ActivateSelected()
    {
        if (_sel >= _visible.Count) return;
        var e = _visible[_sel];
        try
        {
            e.Activate();
            if (e is DebugAction) Dbg.Log($"» {e.Label}");
            else Dbg.Log($"{e.Name} = {e.ValueText}");
        }
        catch (Exception ex) { Dbg.Error($"{e.Name}: {ex.Message}"); }
    }

    private void AdjustSelected(int dir, bool fine)
    {
        if (_sel >= _visible.Count) return;
        try { _visible[_sel].Adjust(dir, fine); }
        catch (Exception ex) { Dbg.Error($"{_visible[_sel].Name}: {ex.Message}"); }
    }

    // ================================================================== text console

    private void OnSubmit(string text)
    {
        text = text.Trim();
        _input.Clear();
        _completions = null;
        if (text.Length == 0) return;
        if (_history.Count == 0 || _history[^1] != text) _history.Add(text);
        _historyPos = -1;
        Dbg.Execute(text);
        _input.CallDeferred(Control.MethodName.GrabFocus);
    }

    private void HistoryStep(int dir)
    {
        if (_history.Count == 0) return;
        if (_historyPos < 0) _historyPos = _history.Count;
        _historyPos = Math.Clamp(_historyPos + dir, 0, _history.Count);
        _input.Text = _historyPos < _history.Count ? _history[_historyPos] : "";
        _input.CaretColumn = _input.Text.Length;
    }

    private void AutoComplete(int dir)
    {
        string text = _input.Text;
        if (_completions == null)
        {
            string token = text.Split(' ')[0];
            _completions = Dbg.Complete(token).ToList();
            _completionIndex = -1;
            if (_completions.Count == 0) return;
            if (_completions.Count > 1)
                Dbg.Log(string.Join("   ", _completions.Take(30)) + (_completions.Count > 30 ? $"   …(+{_completions.Count - 30})" : ""));
        }
        if (_completions.Count == 0) return;
        _completionIndex = (_completionIndex + dir + _completions.Count) % _completions.Count;
        var list = _completions; // TextChanged resets _completions; keep ours
        _input.Text = list[_completionIndex] + " ";
        _completions = list;
        _input.CaretColumn = _input.Text.Length;
    }

    private void OnLogged(string text, LogLevel level) => AppendLog(text, level);

    private void AppendLog(string text, LogLevel level)
    {
        if (_log == null) return;
        string color = level switch
        {
            LogLevel.Warn => "#ffcc55",
            LogLevel.Error => "#ff6666",
            LogLevel.Command => "#88bbff",
            _ => "#dddddd",
        };
        _log.AppendText($"[color={color}]{EscapeBb(text)}[/color]\n");
    }

    private static string EscapeBb(string s) => s.Replace("[", "[lb]");

    // ================================================================== watches

    private void UpdateWatches(double delta)
    {
        _watchPanel.Visible = ShowWatches && Dbg.Watches.Count > 0;
        if (!_watchPanel.Visible) return;
        _watchTimer -= delta;
        if (_watchTimer > 0) return;
        _watchTimer = 0.1;

        var sb = new System.Text.StringBuilder();
        string lastGroup = null;
        foreach (var w in Dbg.Watches)
        {
            int dot = w.Name.IndexOf('.');
            string group = dot > 0 ? w.Name[..dot] : "";
            string key = dot > 0 ? w.Name[(dot + 1)..] : w.Name;
            if (group != lastGroup) { if (lastGroup != null) sb.Append('\n'); sb.Append('[').Append(group.ToUpperInvariant()).Append("]\n"); lastGroup = group; }
            sb.Append(' ').Append(key.PadRight(14)).Append(' ').Append(w.SafeValue()).Append('\n');
        }
        _watchLabel.Text = sb.ToString().TrimEnd();
    }
}
