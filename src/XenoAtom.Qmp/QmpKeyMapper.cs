// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Qmp;

/// <summary>
/// Creates the events that type a text or press some keys together, for <see cref="QmpClient.SendInputEventsAsync"/>.
/// </summary>
/// <remarks>The events are keys and not characters: a guest whose keyboard is not a US one sees other characters.</remarks>
public static class QmpKeyMapper
{
    /// <summary>
    /// Attempts to map a US ASCII character to a QEMU <c>QKeyCode</c> and shift requirement.
    /// </summary>
    /// <param name="character">The character to map.</param>
    /// <param name="qcode">When successful, receives the QEMU <c>QKeyCode</c> name.</param>
    /// <param name="requiresShift">When successful, indicates whether <c>shift</c> must be held.</param>
    /// <returns><see langword="true"/> if the character has a US ASCII mapping; otherwise <see langword="false"/>.</returns>
    public static bool TryMapAsciiChar(char character, out string qcode, out bool requiresShift)
    {
        if (character is >= 'a' and <= 'z')
        {
            qcode = character.ToString();
            requiresShift = false;
            return true;
        }

        if (character is >= 'A' and <= 'Z')
        {
            qcode = char.ToLowerInvariant(character).ToString();
            requiresShift = true;
            return true;
        }

        if (character is >= '0' and <= '9')
        {
            qcode = character.ToString();
            requiresShift = false;
            return true;
        }

        switch (character)
        {
            case ' ': qcode = "spc"; requiresShift = false; return true;
            case '\n':
            case '\r': qcode = "ret"; requiresShift = false; return true;
            case '\t': qcode = "tab"; requiresShift = false; return true;
            case '\b': qcode = "backspace"; requiresShift = false; return true;
            case '-': qcode = "minus"; requiresShift = false; return true;
            case '_': qcode = "minus"; requiresShift = true; return true;
            case '=': qcode = "equal"; requiresShift = false; return true;
            case '+': qcode = "equal"; requiresShift = true; return true;
            case '[': qcode = "bracket_left"; requiresShift = false; return true;
            case '{': qcode = "bracket_left"; requiresShift = true; return true;
            case ']': qcode = "bracket_right"; requiresShift = false; return true;
            case '}': qcode = "bracket_right"; requiresShift = true; return true;
            case '\\': qcode = "backslash"; requiresShift = false; return true;
            case '|': qcode = "backslash"; requiresShift = true; return true;
            case ';': qcode = "semicolon"; requiresShift = false; return true;
            case ':': qcode = "semicolon"; requiresShift = true; return true;
            case '\'': qcode = "apostrophe"; requiresShift = false; return true;
            case '"': qcode = "apostrophe"; requiresShift = true; return true;
            case '`': qcode = "grave_accent"; requiresShift = false; return true;
            case '~': qcode = "grave_accent"; requiresShift = true; return true;
            case ',': qcode = "comma"; requiresShift = false; return true;
            case '<': qcode = "comma"; requiresShift = true; return true;
            case '.': qcode = "dot"; requiresShift = false; return true;
            case '>': qcode = "dot"; requiresShift = true; return true;
            case '/': qcode = "slash"; requiresShift = false; return true;
            case '?': qcode = "slash"; requiresShift = true; return true;
            case '!': qcode = "1"; requiresShift = true; return true;
            case '@': qcode = "2"; requiresShift = true; return true;
            case '#': qcode = "3"; requiresShift = true; return true;
            case '$': qcode = "4"; requiresShift = true; return true;
            case '%': qcode = "5"; requiresShift = true; return true;
            case '^': qcode = "6"; requiresShift = true; return true;
            case '&': qcode = "7"; requiresShift = true; return true;
            case '*': qcode = "8"; requiresShift = true; return true;
            case '(': qcode = "9"; requiresShift = true; return true;
            case ')': qcode = "0"; requiresShift = true; return true;
            default:
                qcode = string.Empty;
                requiresShift = false;
                return false;
        }
    }

    /// <summary>
    /// Converts US ASCII text into a sequence of QMP key press and release events with shift handling.
    /// CRLF (<c>\r\n</c>) is normalized to a single <c>ret</c> keypress.
    /// </summary>
    /// <remarks>Each key has two events, and one with <c>shift</c> has four. A keyboard keeps only about 16 of them, so send a long text in small parts.</remarks>
    /// <param name="text">The US ASCII text to translate.</param>
    /// <returns>The ordered array of <see cref="QmpInputEvent"/> instances.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="text"/> contains a character without a US ASCII <c>QKeyCode</c> mapping.</exception>
    public static QmpInputEvent[] FromAsciiText(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return [];
        }

        var events = new List<QmpInputEvent>(text.Length * 2);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                i++;
                c = '\n';
            }

            if (!TryMapAsciiChar(c, out var qcode, out var requiresShift))
            {
                throw new ArgumentException($"Character U+{(int)c:X4} cannot be mapped to a US ASCII QEMU QKeyCode.", nameof(text));
            }

            if (requiresShift)
            {
                events.Add(QmpKeyEvent.FromQCode("shift", down: true));
            }

            events.Add(QmpKeyEvent.FromQCode(qcode, down: true));
            events.Add(QmpKeyEvent.FromQCode(qcode, down: false));

            if (requiresShift)
            {
                events.Add(QmpKeyEvent.FromQCode("shift", down: false));
            }
        }

        return [.. events];
    }

    /// <summary>
    /// Normalizes common friendly key aliases (such as <c>enter</c>, <c>escape</c>, <c>space</c>, <c>super</c>)
    /// to canonical QEMU <c>QKeyCode</c> names.
    /// </summary>
    /// <param name="key">The key name or alias.</param>
    /// <returns>The canonical lowercase QEMU <c>QKeyCode</c> name.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is null, whitespace, or contains invalid characters.</exception>
    public static string NormalizeKeyName(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var trimmed = key.Trim().ToLowerInvariant();

        string normalized = trimmed switch
        {
            "enter" or "return" => "ret",
            "escape" => "esc",
            "space" or "spacebar" => "spc",
            "bksp" => "backspace",
            "del" => "delete",
            "ins" => "insert",
            "pageup" or "page_up" => "pgup",
            "pagedown" or "page_down" => "pgdn",
            "control" or "lctrl" or "ctrl_l" or "left_ctrl" => "ctrl",
            "rctrl" or "right_ctrl" => "ctrl_r",
            "lalt" or "alt_l" or "left_alt" => "alt",
            "ralt" or "right_alt" => "alt_r",
            "lshift" or "shift_l" or "left_shift" => "shift",
            "rshift" or "right_shift" => "shift_r",
            "super" or "meta" or "win" or "cmd" or "super_l" => "meta_l",
            "super_r" or "meta_r" => "meta_r",
            "capslock" => "caps_lock",
            "numlock" => "num_lock",
            "scrolllock" => "scroll_lock",
            "printscreen" or "prtsc" => "print",
            _ => trimmed,
        };

        foreach (char c in normalized)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-'))
            {
                throw new ArgumentException($"Invalid QEMU QKeyCode name '{key}'.", nameof(key));
            }
        }

        return normalized;
    }

    /// <summary>
    /// Creates an event sequence that presses every key in <paramref name="keys"/> in order
    /// and then releases them in reverse order.
    /// </summary>
    /// <param name="keys">The key names or aliases to press together.</param>
    /// <returns>The ordered array of <see cref="QmpInputEvent"/> instances.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="keys"/> is empty or contains an invalid key name. Whether a valid name is a key is known only to QEMU.</exception>
    public static QmpInputEvent[] CreateKeyCombo(params ReadOnlySpan<string> keys)
    {
        if (keys.IsEmpty)
        {
            throw new ArgumentException("At least one key must be specified.", nameof(keys));
        }

        var normalized = new string[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            normalized[i] = NormalizeKeyName(keys[i]);
        }

        var events = new QmpInputEvent[normalized.Length * 2];
        for (int i = 0; i < normalized.Length; i++)
        {
            events[i] = QmpKeyEvent.FromQCode(normalized[i], down: true);
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            events[normalized.Length + i] = QmpKeyEvent.FromQCode(normalized[normalized.Length - 1 - i], down: false);
        }

        return events;
    }
}
