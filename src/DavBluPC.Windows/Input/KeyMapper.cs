using System.Diagnostics.CodeAnalysis;
using DavBluPC.Windows.Native;

namespace DavBluPC.Windows.Input;

/// <summary>Maps readable key names (case-insensitive) to Windows virtual-key codes.</summary>
public static class KeyMapper
{
    private static readonly Dictionary<string, (ushort VirtualKey, bool IsExtended)> Keys = CreateKeys();

    /// <exception cref="ArgumentException">The key name is unknown.</exception>
    public static (ushort VirtualKey, bool IsExtended) Map(string key) =>
        TryMap(key, out var mapping) ? mapping : throw new ArgumentException($"Unknown key '{key}'.", nameof(key));

    public static bool TryMap([NotNullWhen(true)] string? key, out (ushort VirtualKey, bool IsExtended) mapping)
    {
        mapping = default;
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        // A literal space is a valid key, so only trim when something else remains.
        var name = key.Trim() is { Length: > 0 } trimmed ? trimmed : key;
        return Keys.TryGetValue(name, out mapping) || (name.Length == 1 && TryMapFromLayout(name[0], out mapping));
    }

    /// <summary>Handles characters such as 'é' or 'ф' that have their own key in the foreground keyboard layout.</summary>
    private static bool TryMapFromLayout(char c, out (ushort VirtualKey, bool IsExtended) mapping)
    {
        var thread = Win32Api.GetWindowThreadProcessId(Win32Api.GetForegroundWindow(), out _);
        var result = Win32Api.VkKeyScanEx(char.ToLowerInvariant(c), Win32Api.GetKeyboardLayout(thread));

        // The high byte holds the modifiers needed to type the character (or -1 if it cannot be typed). Only
        // unmodified keys are accepted, as callers list the modifiers they want explicitly.
        var isPlainKey = (result & 0xFF00) == 0;
        mapping = isPlainKey ? ((ushort)result, false) : default;
        return isPlainKey;
    }

    private static Dictionary<string, (ushort VirtualKey, bool IsExtended)> CreateKeys()
    {
        var keys = new Dictionary<string, (ushort VirtualKey, bool IsExtended)>(StringComparer.OrdinalIgnoreCase);

        void Add(ushort virtualKey, params ReadOnlySpan<string> names)
        {
            foreach (var name in names)
            {
                keys.Add(name, (virtualKey, false));
            }
        }

        void AddExtended(ushort virtualKey, params ReadOnlySpan<string> names)
        {
            foreach (var name in names)
            {
                keys.Add(name, (virtualKey, true));
            }
        }

        // Modifiers
        Add(0xA2, "ctrl", "control", "lctrl");
        AddExtended(0xA3, "rctrl");
        Add(0xA4, "alt", "menu", "lalt");
        AddExtended(0xA5, "ralt");
        Add(0xA0, "shift", "lshift");
        Add(0xA1, "rshift");
        AddExtended(0x5B, "win", "windows", "meta", "super", "lwin");
        AddExtended(0x5C, "rwin");

        // Navigation and editing
        Add(0x0D, "enter", "return");
        Add(0x09, "tab");
        Add(0x1B, "escape", "esc");
        Add(0x20, "space", " ");
        Add(0x08, "backspace", "bs");
        AddExtended(0x2E, "delete", "del");
        AddExtended(0x2D, "insert", "ins");
        AddExtended(0x24, "home");
        AddExtended(0x23, "end");
        AddExtended(0x21, "pageup", "pgup");
        AddExtended(0x22, "pagedown", "pgdn");
        AddExtended(0x26, "up", "arrowup");
        AddExtended(0x28, "down", "arrowdown");
        AddExtended(0x25, "left", "arrowleft");
        AddExtended(0x27, "right", "arrowright");

        // Locks and system keys
        Add(0x14, "capslock");
        AddExtended(0x90, "numlock");
        Add(0x91, "scrolllock");
        AddExtended(0x2C, "printscreen", "prtsc");
        Add(0x13, "pause");
        AddExtended(0x5D, "apps", "contextmenu");

        // Punctuation, by its position on a US keyboard
        Add(0xBD, "-", "minus");
        Add(0xBB, "=", "equals");
        Add(0xDB, "[");
        Add(0xDD, "]");
        Add(0xDC, "\\");
        Add(0xBA, ";");
        Add(0xDE, "'");
        Add(0xBC, ",");
        Add(0xBE, ".");
        Add(0xBF, "/");
        Add(0xC0, "`");

        // '+' has no unshifted key on the main block of a US keyboard, so use the numpad one.
        Add(0x6B, "+", "plus");

        // Media keys
        AddExtended(0xAD, "volumemute");
        AddExtended(0xAE, "volumedown");
        AddExtended(0xAF, "volumeup");
        AddExtended(0xB0, "medianext");
        AddExtended(0xB1, "mediaprev");
        AddExtended(0xB3, "mediaplaypause");

        for (var c = 'A'; c <= 'Z'; c++)
        {
            Add(c, c.ToString());
        }

        for (var digit = 0; digit <= 9; digit++)
        {
            Add((ushort)('0' + digit), $"{digit}");
            Add((ushort)(0x60 + digit), $"num{digit}");
        }

        for (var number = 1; number <= 24; number++)
        {
            Add((ushort)(0x70 + number - 1), $"f{number}");
        }

        return keys;
    }
}
