using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Godot;

namespace Moto.DebugTools;

public enum LogLevel { Info, Warn, Error, Command }

/// <summary>
/// Central registry for every debug command, tweakable variable (cvar) and watch.
///
/// One registration gives you three things at once:
///   * a console command   ("bike.engine_torque 60")
///   * a trainer entry      (category tab "Bike", adjustable with the D-pad)
///   * optional persistence (cvars.save / cvars.load)
///
/// Category is derived from the name prefix: "bike.reset" lives in the "Bike" tab.
/// Pass an owner (usually the registering node) and call <see cref="RemoveOwner"/>
/// from _ExitTree so entries disappear when the feature is unloaded.
/// </summary>
public static class Dbg
{
    private static readonly List<DebugEntry> _entries = new();
    private static readonly Dictionary<string, DebugEntry> _byName = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<DebugWatch> _watches = new();
    private static readonly List<(string text, LogLevel level)> _log = new();
    private const int MaxLogLines = 600;

    /// <summary>Raised whenever entries are added or removed (trainer rebuilds its lists).</summary>
    public static event Action Changed;
    public static event Action<string, LogLevel> Logged;

    public static IReadOnlyList<DebugEntry> Entries => _entries;
    public static IReadOnlyList<DebugWatch> Watches => _watches;
    public static IReadOnlyList<(string text, LogLevel level)> LogHistory => _log;

    public const string DefaultCvarFile = "user://debug_cvars.cfg";

    static Dbg()
    {
        RegisterBuiltins();
    }

    // ------------------------------------------------------------------ registration

    public static DebugAction Action(string name, string label, Action fn, string help = null, object owner = null, string category = null)
        => Add(new DebugAction(_ => fn()) { Name = name, Label = label, Help = help, Owner = owner, Category = category });

    /// <summary>A console-first command that takes arguments. Shown in the trainer only if <paramref name="trainer"/> is true.</summary>
    public static DebugAction Command(string name, string argsHint, string help, Action<string[]> fn, object owner = null, bool trainer = false, string label = null, string category = null)
        => Add(new DebugAction(fn) { Name = name, Label = label ?? name, Help = help, ArgsHint = argsHint, Owner = owner, ShowInTrainer = trainer, Category = category });

    public static DebugBool Bool(string name, string label, Func<bool> get, Action<bool> set, string help = null, object owner = null, bool persist = false, string category = null)
        => Add(new DebugBool(get, set) { Name = name, Label = label, Help = help, Owner = owner, Persist = persist, Category = category });

    public static DebugFloat Float(string name, string label, Func<float> get, Action<float> set, float min, float max, float step, string help = null, object owner = null, bool persist = false, string format = "0.###", string category = null)
        => Add(new DebugFloat(get, set, min, max, step) { Name = name, Label = label, Help = help, Owner = owner, Persist = persist, Format = format, Category = category });

    public static DebugInt Int(string name, string label, Func<int> get, Action<int> set, int min, int max, int step = 1, string help = null, object owner = null, bool persist = false, string category = null)
        => Add(new DebugInt(get, set, min, max, step) { Name = name, Label = label, Help = help, Owner = owner, Persist = persist, Category = category });

    public static DebugEnum Enum(string name, string label, string[] options, Func<int> get, Action<int> set, string help = null, object owner = null, bool persist = false, string category = null)
        => Add(new DebugEnum(options, get, set) { Name = name, Label = label, Help = help, Owner = owner, Persist = persist, Category = category });

    /// <summary>A live value shown in the watch HUD (top-right). Grouped by name prefix.</summary>
    public static DebugWatch Watch(string name, Func<string> value, object owner = null)
    {
        _watches.RemoveAll(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase));
        var w = new DebugWatch { Name = name, Value = value, Owner = owner };
        _watches.Add(w);
        return w;
    }

    public static void RemoveOwner(object owner)
    {
        if (owner == null) return;
        int removed = _entries.RemoveAll(e => ReferenceEquals(e.Owner, owner));
        foreach (var key in _byName.Where(kv => ReferenceEquals(kv.Value.Owner, owner)).Select(kv => kv.Key).ToList())
            _byName.Remove(key);
        _watches.RemoveAll(w => ReferenceEquals(w.Owner, owner));
        if (removed > 0) Changed?.Invoke();
    }

    private static T Add<T>(T entry) where T : DebugEntry
    {
        entry.Category ??= CategoryFromName(entry.Name);
        entry.CaptureDefault();
        if (_byName.TryGetValue(entry.Name, out var existing))
            _entries.Remove(existing);
        _byName[entry.Name] = entry;
        _entries.Add(entry);
        Changed?.Invoke();
        return entry;
    }

    public static DebugEntry Find(string name) => _byName.TryGetValue(name, out var e) ? e : null;

    /// <summary>Categories in first-registered order, only those with trainer-visible entries.</summary>
    public static List<string> TrainerCategories()
    {
        var list = new List<string>();
        foreach (var e in _entries)
            if (e.ShowInTrainer && !list.Contains(e.Category)) list.Add(e.Category);
        return list;
    }

    public static string CategoryFromName(string name)
    {
        int dot = name.IndexOf('.');
        string prefix = dot > 0 ? name[..dot] : "General";
        return char.ToUpperInvariant(prefix[0]) + prefix[1..];
    }

    // ------------------------------------------------------------------ logging

    public static void Log(string msg) => Push(msg, LogLevel.Info);
    public static void Warn(string msg) => Push(msg, LogLevel.Warn);
    public static void Error(string msg) => Push(msg, LogLevel.Error);

    private static void Push(string msg, LogLevel level)
    {
        _log.Add((msg, level));
        if (_log.Count > MaxLogLines) _log.RemoveRange(0, _log.Count - MaxLogLines);
        switch (level)
        {
            case LogLevel.Warn: GD.PushWarning(msg); GD.Print("[warn] " + msg); break;
            case LogLevel.Error: GD.PushError(msg); GD.PrintErr(msg); break;
            default: GD.Print(msg); break;
        }
        Logged?.Invoke(msg, level);
    }

    public static void ClearLog() => _log.Clear();

    // ------------------------------------------------------------------ execution

    /// <summary>Execute a console line. Multiple commands can be separated with ';'.</summary>
    public static void Execute(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        foreach (var part in SplitStatements(line))
        {
            var tokens = Tokenize(part);
            if (tokens.Count == 0) continue;
            Push("> " + part.Trim(), LogLevel.Command);
            var entry = Find(tokens[0]);
            if (entry == null)
            {
                var suggestions = Complete(tokens[0]).Take(6).ToList();
                Error($"Unknown command '{tokens[0]}'." + (suggestions.Count > 0 ? " Did you mean: " + string.Join(", ", suggestions) : " Type 'help'."));
                continue;
            }
            try
            {
                string result = entry.Execute(tokens.Skip(1).ToArray());
                if (!string.IsNullOrEmpty(result)) Log(result);
            }
            catch (Exception ex)
            {
                Error($"{entry.Name}: {ex.Message}");
            }
        }
    }

    public static IEnumerable<string> Complete(string prefix)
    {
        prefix ??= "";
        return _byName.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || (prefix.Length > 2 && k.Contains(prefix, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(k => k, StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> SplitStatements(string line)
    {
        var sb = new StringBuilder();
        bool quoted = false;
        foreach (char c in line)
        {
            if (c == '"') quoted = !quoted;
            if (c == ';' && !quoted) { yield return sb.ToString(); sb.Clear(); }
            else sb.Append(c);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    public static List<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        foreach (char c in line)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens;
    }

    // ------------------------------------------------------------------ parse helpers (used by commands)

    public static float ParseFloat(string s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
    public static int ParseInt(string s) => int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture);
    public static bool TryParseFloat(string s, out float v) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);

    public static bool ParseBool(string s, bool current)
    {
        switch (s.ToLowerInvariant())
        {
            case "1": case "true": case "on": case "yes": return true;
            case "0": case "false": case "off": case "no": return false;
            case "toggle": case "t": case "!": return !current;
            default: throw new FormatException($"'{s}' is not a bool (use 1/0/on/off/toggle)");
        }
    }

    public static string F(float v, string fmt = "0.##") => v.ToString(fmt, CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ persistence

    public static int SaveCvars(string path = DefaultCvarFile, string prefix = null)
    {
        var cfg = new ConfigFile();
        cfg.Load(path); // keep values for features not currently loaded
        int n = 0;
        foreach (var e in _entries)
        {
            if (!e.Persist || e is DebugAction) continue;
            if (prefix != null && !e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            cfg.SetValue("cvars", e.Name, e.ValueText);
            n++;
        }
        var err = cfg.Save(path);
        if (err != Godot.Error.Ok) throw new Exception($"Could not save {path}: {err}");
        return n;
    }

    public static int LoadCvars(string path = DefaultCvarFile, string prefix = null, bool quiet = false)
    {
        var cfg = new ConfigFile();
        if (cfg.Load(path) != Godot.Error.Ok)
        {
            if (!quiet) Warn($"No cvar file at {path}");
            return 0;
        }
        if (!cfg.HasSection("cvars")) return 0;
        int n = 0;
        // Presets reset a whole group, so they load before the individual values they cover.
        foreach (var key in cfg.GetSectionKeys("cvars").OrderBy(k => k.EndsWith(".preset", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            if (prefix != null && !key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var e = Find(key);
            if (e == null || !e.Persist) continue;
            try { e.Execute(new[] { cfg.GetValue("cvars", key).AsString() }); n++; }
            catch (Exception ex) { Warn($"cvar {key}: {ex.Message}"); }
        }
        return n;
    }

    // ------------------------------------------------------------------ built-in commands

    private static void RegisterBuiltins()
    {
        Command("help", "[filter]", "List commands (optionally filtered).", args =>
        {
            string filter = args.Length > 0 ? args[0] : null;
            var sb = new StringBuilder();
            foreach (var e in _entries.OrderBy(e => e.Name))
            {
                if (filter != null && !e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append("  ").Append(e.Name);
                if (e is DebugAction a && !string.IsNullOrEmpty(a.ArgsHint)) sb.Append(' ').Append(a.ArgsHint);
                else if (e is not DebugAction) sb.Append(" = ").Append(e.ValueText);
                if (!string.IsNullOrEmpty(e.Help)) sb.Append("   -- ").Append(e.Help);
                sb.Append('\n');
            }
            Log(sb.Length == 0 ? "No matches." : sb.ToString().TrimEnd());
        });

        Command("echo", "<text>", "Print text.", args => Log(string.Join(" ", args)));

        Command("watch.list", "", "List all registered watches and their values.", _ =>
        {
            foreach (var w in _watches) Log($"  {w.Name} = {w.SafeValue()}");
        });

        Command("cvars.save", "[prefix]", $"Save persistent cvars (tuning) to {DefaultCvarFile}.", args =>
        {
            int n = SaveCvars(DefaultCvarFile, args.Length > 0 ? args[0] : null);
            Log($"Saved {n} cvars to {ProjectSettings.GlobalizePath(DefaultCvarFile)}");
        }, trainer: true, label: "Save tuning cvars", category: "Game");

        Command("cvars.load", "[prefix]", "Load persistent cvars.", args =>
        {
            int n = LoadCvars(DefaultCvarFile, args.Length > 0 ? args[0] : null);
            Log($"Loaded {n} cvars.");
        }, trainer: true, label: "Load tuning cvars", category: "Game");

        Command("cvars.reset", "[prefix]", "Reset cvars to their default values (e.g. 'cvars.reset bike.').", args =>
        {
            string prefix = args.Length > 0 ? args[0] : null;
            int n = 0;
            foreach (var e in _entries)
            {
                if (e is DebugAction) continue;
                if (prefix != null && !e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (e.ResetToDefault()) n++;
            }
            Log($"Reset {n} cvars.");
        });

        Command("cvars.diff", "[prefix]", "Show cvars that differ from their defaults (handy for copying tuning into code).", args =>
        {
            string prefix = args.Length > 0 ? args[0] : null;
            int n = 0;
            foreach (var e in _entries)
            {
                if (e is DebugAction || e.DefaultText == null) continue;
                if (prefix != null && !e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (e.ValueText != e.DefaultText) { Log($"  {e.Name} {e.ValueText}   (default {e.DefaultText})"); n++; }
            }
            if (n == 0) Log("Everything is at default.");
        });
    }
}

// ====================================================================== entry types

public abstract class DebugEntry
{
    public string Name;
    public string Label;
    public string Category;
    public string Help;
    public object Owner;
    public bool ShowInTrainer = true;
    public bool Persist;
    public string DefaultText { get; private set; }

    public abstract string ValueText { get; }
    /// <summary>Cross / Enter in the trainer.</summary>
    public virtual void Activate() { }
    /// <summary>D-pad left/right in the trainer. fine = small steps (Square held).</summary>
    public virtual void Adjust(int dir, bool fine) { }
    /// <summary>Console execution. Return text to print, or null.</summary>
    public abstract string Execute(string[] args);

    internal void CaptureDefault()
    {
        if (this is DebugAction) return;
        try { DefaultText = ValueText; } catch { DefaultText = null; }
    }

    internal bool ResetToDefault()
    {
        if (DefaultText == null || DefaultText == ValueText) return false;
        Execute(new[] { DefaultText });
        return true;
    }
}

public sealed class DebugAction : DebugEntry
{
    private readonly Action<string[]> _fn;
    public string ArgsHint;
    public DebugAction(Action<string[]> fn) { _fn = fn; }
    public override string ValueText => "";
    public override void Activate() => _fn(Array.Empty<string>());
    public override string Execute(string[] args) { _fn(args); return null; }
}

public sealed class DebugBool : DebugEntry
{
    private readonly Func<bool> _get; private readonly Action<bool> _set;
    public DebugBool(Func<bool> get, Action<bool> set) { _get = get; _set = set; }
    public bool Value { get => _get(); set => _set(value); }
    public override string ValueText => _get() ? "1" : "0";
    public override void Activate() => Value = !Value;
    public override void Adjust(int dir, bool fine) => Value = dir > 0;
    public override string Execute(string[] args)
    {
        if (args.Length == 0) return $"{Name} = {(Value ? "on" : "off")}";
        Value = Dbg.ParseBool(args[0], Value);
        return $"{Name} = {(Value ? "on" : "off")}";
    }
}

public sealed class DebugFloat : DebugEntry
{
    private readonly Func<float> _get; private readonly Action<float> _set;
    public float Min, Max, Step;
    public string Format = "0.###";
    public DebugFloat(Func<float> get, Action<float> set, float min, float max, float step) { _get = get; _set = set; Min = min; Max = max; Step = step; }
    public float Value { get => _get(); set => _set(Mathf.Clamp(value, Min, Max)); }
    public override string ValueText => _get().ToString("0.#####", CultureInfo.InvariantCulture);
    public override void Adjust(int dir, bool fine)
    {
        float step = fine ? Step * 0.1f : Step;
        // snap to the step grid so values stay tidy
        float v = Mathf.Round((Value + dir * step) / step) * step;
        Value = v;
    }
    public override string Execute(string[] args)
    {
        if (args.Length == 0) return $"{Name} = {Value.ToString(Format, CultureInfo.InvariantCulture)}  [{Min}..{Max}]";
        string a = args[0];
        if (a.StartsWith("+=") || a.StartsWith("-="))
            Value = Value + (a[0] == '-' ? -1 : 1) * Dbg.ParseFloat(a[2..]);
        else if (a.StartsWith("*="))
            Value = Value * Dbg.ParseFloat(a[2..]);
        else
            Value = Dbg.ParseFloat(a);
        return $"{Name} = {Value.ToString(Format, CultureInfo.InvariantCulture)}";
    }
}

public sealed class DebugInt : DebugEntry
{
    private readonly Func<int> _get; private readonly Action<int> _set;
    public int Min, Max, Step;
    public DebugInt(Func<int> get, Action<int> set, int min, int max, int step) { _get = get; _set = set; Min = min; Max = max; Step = Math.Max(1, step); }
    public int Value { get => _get(); set => _set(Math.Clamp(value, Min, Max)); }
    public override string ValueText => _get().ToString(CultureInfo.InvariantCulture);
    public override void Adjust(int dir, bool fine) => Value += dir * Step;
    public override string Execute(string[] args)
    {
        if (args.Length == 0) return $"{Name} = {Value}  [{Min}..{Max}]";
        Value = Dbg.ParseInt(args[0]);
        return $"{Name} = {Value}";
    }
}

public sealed class DebugEnum : DebugEntry
{
    private readonly Func<int> _get; private readonly Action<int> _set;
    public readonly string[] Options;
    public DebugEnum(string[] options, Func<int> get, Action<int> set) { Options = options; _get = get; _set = set; }
    public int Index { get => _get(); set => _set(((value % Options.Length) + Options.Length) % Options.Length); }
    public override string ValueText => Options[Math.Clamp(_get(), 0, Options.Length - 1)];
    public override void Activate() => Index += 1;
    public override void Adjust(int dir, bool fine) => Index += dir;
    public override string Execute(string[] args)
    {
        if (args.Length == 0) return $"{Name} = {ValueText}   options: {string.Join(" | ", Options)}";
        int idx = Array.FindIndex(Options, o => string.Equals(o, args[0], StringComparison.OrdinalIgnoreCase));
        if (idx < 0 && int.TryParse(args[0], out int n)) idx = n;
        if (idx < 0 || idx >= Options.Length) throw new FormatException($"options: {string.Join(" | ", Options)}");
        Index = idx;
        return $"{Name} = {ValueText}";
    }
}

public sealed class DebugWatch
{
    public string Name;
    public Func<string> Value;
    public object Owner;
    public string SafeValue()
    {
        try { return Value(); } catch (Exception e) { return "<" + e.GetType().Name + ">"; }
    }
}
