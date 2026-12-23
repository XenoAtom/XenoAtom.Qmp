// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace XenoAtom.Qmp;

/// <summary>Reads and writes the messages of the protocol. Each one is a JSON object in a line.</summary>
internal static class QmpMessage
{
    /// <summary>QEMU itself reads JSON that is this deep. A disk with many snapshots has a deep description, and the 64 of the JSON reader are too few for it.</summary>
    private static readonly JsonDocumentOptions s_options = new() { MaxDepth = 1024 };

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
        CheckText(buffer.WrittenSpan);
        buffer.Write("\r\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Reads a line.</summary>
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
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        throw new QmpProtocolException("QEMU has sent JSON that is not an object.");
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

    /// <summary>Gets whether a line has only white space, which is allowed between two messages.</summary>
    internal static bool IsBlank(ReadOnlySpan<byte> line) => !line.ContainsAnyExcept(" \t\r\n"u8);

    extension(JsonElement element)
    {
        /// <summary>Gets a text, or <see langword="null"/> when it is something else or not valid UTF-8.</summary>
        internal string? TryGetString()
        {
            if (element.ValueKind != JsonValueKind.String) return null;
            try
            {
                return element.GetString();
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        /// <summary>Gets a text of an object, or <see langword="null"/> when there is none.</summary>
        internal string? TryGetString(ReadOnlySpan<byte> name) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value.TryGetString() : null;

        /// <summary>Gets an object of an object, or <see langword="null"/> when there is none.</summary>
        internal JsonElement? TryGetObject(ReadOnlySpan<byte> name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;
    }

    /// <summary>
    /// Refuses the noncharacters of Unicode: U+FDD0 to U+FDEF, and the last two of each plane. QEMU answers to them with an error that does not say for which command, so nobody would know whose call has failed.
    /// </summary>
    private static void CheckText(ReadOnlySpan<byte> json)
    {
        // The JSON writer has escaped all that is not ASCII, so only the escapes can have one. A character of a higher plane has two of them.
        var previous = '\0';
        while (json.IndexOf((byte)'\\') is >= 0 and var index)
        {
            if (json[index + 1] != 'u')
            {
                json = json[(index + 2)..];
                continue;
            }
            var current = (char)ushort.Parse(json.Slice(index + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            json = json[(index + 6)..];
            int character = char.IsSurrogatePair(previous, current) ? char.ConvertToUtf32(previous, current) : current;
            if (character is >= 0xFDD0 and <= 0xFDEF || (character & 0xFFFE) == 0xFFFE) throw new ArgumentException($"A text has the character U+{character:X4}, which QEMU cannot read.");
            previous = current;
        }
    }
}
