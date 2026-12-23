// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace XenoAtom.Qmp;

/// <summary>Reads and writes the messages of the protocol. Each one is a JSON object in a line.</summary>
internal static class QmpMessage
{
    /// <summary>QEMU itself reads JSON that is this deep. A disk with many snapshots has a deep description, and the 64 of the JSON reader are too few for it.</summary>
    private static readonly JsonDocumentOptions s_options = new() { MaxDepth = 1024 };

    /// <summary>ASCII without the backslash. Only what is not in here can be a fault.</summary>
    private static readonly SearchValues<byte> s_plain = SearchValues.Create([.. Enumerable.Range(0, 128).Where(static value => value != '\\').Select(static value => (byte)value)]);

    /// <summary>Writes a command.</summary>
    /// <exception cref="ArgumentException">A text has a character that QEMU cannot read.</exception>
    internal static byte[] WriteCommand(string command, string id, Action<Utf8JsonWriter>? writeArguments)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("execute"u8, command);
            writer.WriteString("id"u8, id);
            writeArguments?.Invoke(writer);
            writer.WriteEndObject();
        }
        // QEMU answers to such a text with an error that does not say for which command, so nobody would know whose call has failed.
        if (FindFault(buffer.WrittenSpan, isForQemu: true) is { } fault) throw new ArgumentException($"A text has {fault}, which QEMU cannot read.");
        buffer.Write("\r\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Reads a line. All of its texts can be read, too.</summary>
    /// <exception cref="QmpProtocolException">It is no JSON object.</exception>
    internal static JsonDocument Parse(ReadOnlyMemory<byte> line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line, s_options);
        }
        catch (JsonException exception)
        {
            throw new QmpProtocolException($"QEMU has sent something that is not JSON: {exception.Message}", exception);
        }
        // The JSON reader finds a broken text only when somebody asks for it, which would be in the program.
        var fault = document.RootElement.ValueKind == JsonValueKind.Object ? FindFault(line.Span, isForQemu: false) : "JSON that is not an object";
        if (fault is null) return document;
        document.Dispose();
        throw new QmpProtocolException($"QEMU has sent {fault}.");
    }

    /// <summary>Reads the first message of QEMU.</summary>
    /// <exception cref="QmpProtocolException">It is something else.</exception>
    internal static QmpGreeting ReadGreeting(ReadOnlyMemory<byte> line)
    {
        using var document = Parse(line);
        if (document.RootElement.TryGetObject("QMP"u8) is { } qmp && qmp.TryGetObject("version"u8) is { } version && version.TryGetObject("qemu"u8) is { } qemu &&
            GetNumber(qemu, "major"u8) is { } major && GetNumber(qemu, "minor"u8) is { } minor && GetNumber(qemu, "micro"u8) is { } micro &&
            version.TryGetString("package"u8) is { } package && qmp.TryGetProperty("capabilities"u8, out var list) && list.ValueKind == JsonValueKind.Array)
        {
            var capabilities = new List<string>();
            foreach (var item in list.EnumerateArray()) capabilities.Add(item.TryGetString() ?? throw CreateException());
            return new QmpGreeting(new Version(major, minor, micro), package, capabilities.AsReadOnly());
        }
        throw CreateException();

        static int? GetNumber(JsonElement version, ReadOnlySpan<byte> name)
            => version.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 0 ? number : null;

        static QmpProtocolException CreateException() => new("The other side does not begin with the greeting of QMP.");
    }

    /// <summary>Reads the answer to <c>query-commands</c>.</summary>
    /// <exception cref="QmpProtocolException">It has another form.</exception>
    internal static IReadOnlyList<string> ReadCommandNames(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array) throw new QmpProtocolException("The answer to 'query-commands' is no list.");
        var names = new List<string>(result.GetArrayLength());
        foreach (var command in result.EnumerateArray()) names.Add(command.TryGetString("name"u8) ?? throw new QmpProtocolException("The answer to 'query-commands' has a command without a name."));
        return names;
    }

    /// <summary>Gets whether a line has only white space, which is allowed between two messages.</summary>
    internal static bool IsBlank(ReadOnlySpan<byte> line) => !line.ContainsAnyExcept(" \t\r\n"u8);

    extension(JsonElement element)
    {
        /// <summary>Gets a text, or <see langword="null"/> when it is something else.</summary>
        internal string? TryGetString() => element.ValueKind == JsonValueKind.String ? element.GetString() : null;

        /// <summary>Gets a text of an object, or <see langword="null"/> when there is none.</summary>
        internal string? TryGetString(ReadOnlySpan<byte> name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value.TryGetString() : null;

        /// <summary>Gets an object of an object, or <see langword="null"/> when there is none.</summary>
        internal JsonElement? TryGetObject(ReadOnlySpan<byte> name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;
    }

    /// <summary>Looks for the first thing in the texts of a message that is no character.</summary>
    /// <param name="json">The message, which is valid JSON.</param>
    /// <param name="isForQemu"><see langword="true"/> to find also the noncharacters of Unicode, which QEMU refuses: U+FDD0 to U+FDEF, and the last two of each plane.</param>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    internal static string? FindFault(ReadOnlySpan<byte> json, bool isForQemu)
    {
        while (json.IndexOfAnyExcept(s_plain) is >= 0 and var index)
        {
            json = json[index..];
            int character;
            if (json[0] != '\\')
            {
                if (Rune.DecodeFromUtf8(json, out var rune, out var length) != OperationStatus.Done) return "bytes that are not UTF-8";
                character = rune.Value;
                json = json[length..];
            }
            else if (json[1] != 'u')
            {
                json = json[2..];
                continue;
            }
            else
            {
                var first = ReadEscape(json);
                json = json[6..];
                character = first;
                if (char.IsSurrogate(first))
                {
                    if (!json.StartsWith("\\u"u8) || !char.IsSurrogatePair(first, ReadEscape(json))) return "half of a surrogate pair";
                    character = char.ConvertToUtf32(first, ReadEscape(json));
                    json = json[6..];
                }
            }
            if (isForQemu && (character is >= 0xFDD0 and <= 0xFDEF || (character & 0xFFFE) == 0xFFFE)) return $"the character U+{character:X4}";
        }
        return null;

        static char ReadEscape(ReadOnlySpan<byte> escape) => (char)ushort.Parse(escape.Slice(2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
    }
}
