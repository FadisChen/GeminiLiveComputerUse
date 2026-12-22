namespace LiveAgent.Core.Agent;

/// <summary>Key combos as "ctrl+shift+s": lower case, modifiers first, known key names only.</summary>
public static class KeyCombo
{
    public static readonly string[] Modifiers = ["ctrl", "alt", "shift", "win"];

    private static readonly HashSet<string> Keys = new(StringComparer.Ordinal)
    {
        "enter", "tab", "esc", "space", "backspace", "delete", "insert", "home", "end", "pageup", "pagedown",
        "up", "down", "left", "right", "printscreen", "apps",
    };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["control"] = "ctrl", ["escape"] = "esc", ["return"] = "enter", ["del"] = "delete", ["windows"] = "win",
        ["meta"] = "win", ["pgup"] = "pageup", ["pgdn"] = "pagedown", ["arrowup"] = "up", ["arrowdown"] = "down",
        ["arrowleft"] = "left", ["arrowright"] = "right", ["menu"] = "apps",
    };

    public static string? Normalize(string? combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return null;
        var parts = combo.Replace(" ", "").ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => Aliases.GetValueOrDefault(p, p)).ToList();
        if (parts.Count is 0 or > 4 || parts.Distinct().Count() != parts.Count) return null;

        var mods = parts.Where(p => Modifiers.Contains(p)).OrderBy(p => Array.IndexOf(Modifiers, p)).ToList();
        var main = parts.Where(p => !Modifiers.Contains(p)).ToList();
        if (main.Count > 1) return null;
        if (main.Count == 1 && !IsKey(main[0])) return null;
        if (main.Count == 0 && mods.Count != 1) return null; // a lone modifier ("win") is fine, "ctrl+alt" is not
        return string.Join('+', mods.Concat(main));
    }

    private static bool IsKey(string k) =>
        Keys.Contains(k) ||
        (k.Length == 1 && char.IsAsciiLetterOrDigit(k[0])) ||
        (k.Length is 2 or 3 && k[0] == 'f' && int.TryParse(k[1..], out var n) && n is >= 1 and <= 12) ||
        k is "," or "." or "/" or ";" or "'" or "[" or "]" or "-" or "=" or "`" or "\\";
}
