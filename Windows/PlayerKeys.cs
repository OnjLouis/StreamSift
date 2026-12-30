using System.Runtime.InteropServices;

namespace StreamSift;

internal sealed class PlayerKeys
{
    internal static readonly string[] Names = ["Play or pause", "Previous", "Next", "Volume down", "Volume up", "Now Playing", "Show or hide StreamSift"];
    private readonly Dictionary<int, Keys> bindings = new();
    private const int FirstId = 0x5350;
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);

    internal static bool Valid(Keys keys)
    {
        var key = keys & Keys.KeyCode;
        var modifiers = keys & Keys.Modifiers;
        if (key is Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End)
            return modifiers == (Keys.Alt | Keys.Shift);
        if (key is not (>= Keys.A and <= Keys.Z or >= Keys.D0 and <= Keys.D9 or >= Keys.F1 and <= Keys.F11 or
            >= Keys.F13 and <= Keys.F24 or >= Keys.NumPad0 and <= Keys.NumPad9 or
            Keys.Add or Keys.Subtract or Keys.Multiply or Keys.Divide or Keys.Decimal or
            Keys.OemMinus or Keys.Oemplus or Keys.Oemcomma or Keys.OemPeriod or Keys.OemQuestion or
            Keys.OemSemicolon or Keys.OemQuotes or Keys.Oemtilde or Keys.OemOpenBrackets or
            Keys.OemCloseBrackets or Keys.OemPipe or Keys.OemBackslash)) return false;
        if (key == Keys.F4 && keys.HasFlag(Keys.Alt)) return false;
        if (modifiers is not ((Keys.Control | Keys.Alt) or (Keys.Control | Keys.Shift) or
            (Keys.Alt | Keys.Shift) or (Keys.Control | Keys.Alt | Keys.Shift))) return false;
        return keys is not ((Keys.Control | Keys.Shift | Keys.R)
            or (Keys.Control | Keys.Shift | Keys.N)
            or (Keys.Control | Keys.Shift | Keys.B) or (Keys.Control | Keys.Shift | Keys.E)
            or (Keys.Control | Keys.Shift | Keys.I) or (Keys.Control | Keys.Shift | Keys.D)
            or (Keys.Control | Keys.Shift | Keys.F) or (Keys.Control | Keys.Shift | Keys.O));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint MapVirtualKey(uint code, uint mapType);
    private const uint VirtualKeyToCharacter = 2;

    internal static string Display(Keys key)
    {
        if (key == Keys.None) return "Unassigned";
        var code = key & Keys.KeyCode;
        string name = code switch
        {
            Keys.PageUp => "Page Up",
            Keys.PageDown => "Page Down",
            Keys.Subtract => "NumPad Minus",
            Keys.Add => "NumPad Plus",
            Keys.Multiply => "NumPad Multiply",
            Keys.Divide => "NumPad Divide",
            Keys.Decimal => "NumPad Decimal",
            >= Keys.NumPad0 and <= Keys.NumPad9 => $"NumPad {code - Keys.NumPad0}",
            >= Keys.D0 and <= Keys.D9 => (code - Keys.D0).ToString(),
            >= Keys.OemSemicolon and <= Keys.OemBackslash => PunctuationName(code),
            _ => code.ToString()
        };
        return (key.HasFlag(Keys.Control) ? "Ctrl+" : "") + (key.HasFlag(Keys.Alt) ? "Alt+" : "") +
            (key.HasFlag(Keys.Shift) ? "Shift+" : "") + name;
    }

    private static string PunctuationName(Keys code)
    {
        // OEM key positions can produce different characters on different keyboard layouts.
        return (char)MapVirtualKey((uint)code, VirtualKeyToCharacter) switch
        {
            '-' => "Minus", '=' => "Equals", '+' => "Plus", ',' => "Comma", '.' => "Full stop",
            '/' => "Slash", '\\' => "Backslash", ';' => "Semicolon", '\'' => "Apostrophe",
            '[' => "Left bracket", ']' => "Right bracket", '`' => "Grave", '#' => "Hash",
            '\0' => code.ToString(), var other => other.ToString()
        };
    }
    internal static Keys Read(string[]? saved, int index) =>
        saved != null && index < saved.Length && Enum.TryParse<Keys>(saved[index], out var key) && Valid(key) ? key : Keys.None;

    internal bool Register(IntPtr handle, string[]? saved, out string? error)
    {
        error = null;
        var added = new Dictionary<int, Keys>();
        for (int i = 0; i < Names.Length; i++)
        {
            var key = Read(saved, i);
            if (key == Keys.None) continue;
            if (bindings.ContainsValue(key)) continue;
            int id = FirstId;
            while (bindings.ContainsKey(id) || added.ContainsKey(id)) id++;
            uint modifiers = (key.HasFlag(Keys.Control) ? 2u : 0) | (key.HasFlag(Keys.Alt) ? 1u : 0) |
                (key.HasFlag(Keys.Shift) ? 4u : 0) | (i is 3 or 4 ? 0u : 0x4000u);
            if (!RegisterHotKey(handle, id, modifiers, (uint)(key & Keys.KeyCode)))
            {
                foreach (int value in added.Keys) UnregisterHotKey(handle, value);
                error = $"{Display(key)} is unavailable. Choose another shortcut for {Names[i]}.";
                return false;
            }
            added.Add(id, key);
        }
        foreach (var pair in bindings.ToArray())
        {
            if (Enumerable.Range(0, Names.Length).Any(i => Read(saved, i) == pair.Value)) continue;
            UnregisterHotKey(handle, pair.Key);
            bindings.Remove(pair.Key);
        }
        foreach (var pair in added) bindings.Add(pair.Key, pair.Value);
        return true;
    }

    internal int Action(int id, string[]? saved)
    {
        if (!bindings.TryGetValue(id, out var key)) return -1;
        for (int i = 0; i < Names.Length; i++) if (Read(saved, i) == key) return i;
        return -1;
    }

    internal void Clear(IntPtr handle)
    {
        foreach (int id in bindings.Keys) UnregisterHotKey(handle, id);
        bindings.Clear();
    }
}

internal sealed class PlayerKeyField : TextBox
{
    internal Keys Binding { get; private set; }
    internal PlayerKeyField(int index, string[]? saved)
    {
        ReadOnly = true;
        AccessibleName = PlayerKeys.Names[index];
        Dock = DockStyle.Fill;
        Binding = PlayerKeys.Read(saved, index);
        Text = PlayerKeys.Display(Binding);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        var key = keyData & Keys.KeyCode;
        if (keyData == Keys.F1 || key is Keys.Tab or Keys.Enter or Keys.Escape or Keys.Up or Keys.Down or Keys.Left or Keys.Right ||
            keyData == (Keys.Alt | Keys.F4)) return base.ProcessCmdKey(ref msg, keyData);
        if (key is Keys.ShiftKey or Keys.ControlKey or Keys.Menu) return true;
        CaptureShortcut(keyData);
        return true;
    }

    internal void CaptureShortcut(Keys keyData)
    {
        if (keyData is Keys.Delete or Keys.Back) Binding = Keys.None;
        else if (PlayerKeys.Valid(keyData)) Binding = keyData;
        else
        {
            Text = "Shortcut not supported. Press F1 for help.";
            return;
        }
        Text = PlayerKeys.Display(Binding);
    }

    protected override void OnLeave(EventArgs e)
    {
        Text = PlayerKeys.Display(Binding);
        base.OnLeave(e);
    }
}
