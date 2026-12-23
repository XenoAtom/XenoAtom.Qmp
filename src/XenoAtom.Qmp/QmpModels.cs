// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;

namespace XenoAtom.Qmp;

/// <summary>
/// What QEMU says about itself when a client connects.
/// </summary>
/// <param name="Version">The version of QEMU, such as 11.2.0. It can be compared: <c>greeting.Version &gt;= new Version(8, 0)</c>.</param>
/// <param name="Package">What the distributor of QEMU has added to the version, such as <c>v11.2.0-12142-g6a538989ad</c>, or an empty text.</param>
/// <param name="Capabilities">The optional parts of the protocol that QEMU offers, such as <c>oob</c>. This library uses none of them.</param>
public sealed record QmpGreeting(Version Version, string Package, IReadOnlyList<string> Capabilities);

/// <summary>
/// The state of a virtual machine, as <see cref="QmpClient.QueryStatusAsync"/> tells it.
/// </summary>
/// <param name="Running">Whether its processors run.</param>
/// <param name="Status">The state in the words of QEMU, such as <c>running</c>, <c>paused</c>, <c>shutdown</c>, <c>suspended</c> or <c>io-error</c>. A newer QEMU can have others.</param>
public sealed record QmpVmStatus(bool Running, string Status)
{
    /// <summary>Reads the answer to <c>query-status</c>.</summary>
    /// <exception cref="QmpProtocolException">It has another form.</exception>
    internal static QmpVmStatus Read(JsonElement result)
        => result.TryGetString("status"u8) is { } status && result.TryGetProperty("running"u8, out var running) && running.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? new QmpVmStatus(running.GetBoolean(), status)
            : throw new QmpProtocolException("The answer to 'query-status' has no state.");
}

/// <summary>
/// Something that has happened in QEMU, as <see cref="QmpClient.ReadEventsAsync"/> gives it.
/// </summary>
/// <param name="Name">The name of the event, such as <c>SHUTDOWN</c>, <c>RESET</c>, <c>STOP</c> or <c>RESUME</c>.</param>
/// <param name="Timestamp">When it has happened, by the clock of the computer on which QEMU runs, or <see langword="null"/> when QEMU does not know it.</param>
/// <param name="Data">What the event tells, a JSON object that depends on its name, or <see langword="null"/>.</param>
public sealed record QmpEvent(string Name, DateTimeOffset? Timestamp, JsonElement? Data)
{
    /// <summary>Reads the message of an event.</summary>
    /// <exception cref="QmpProtocolException">It has no name.</exception>
    internal static QmpEvent Read(JsonElement message) => new(
        message.TryGetString("event"u8) ?? throw new QmpProtocolException("QEMU has sent an event without a name."),
        ReadTimestamp(message),
        message.TryGetProperty("data"u8, out var data) ? data.Clone() : null);

    private static DateTimeOffset? ReadTimestamp(JsonElement message)
    {
        // QEMU says -1 when it cannot read the clock. The largest value is the end of the year 9999.
        return message.TryGetObject("timestamp"u8) is { } time && GetNumber(time, "seconds"u8, 253402300799) is { } seconds && GetNumber(time, "microseconds"u8, 999999) is { } microseconds
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).AddMicroseconds(microseconds)
            : null;

        static long? GetNumber(JsonElement time, ReadOnlySpan<byte> name, long max)
            => time.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0 && number <= max ? number : null;
    }
}

/// <summary>
/// The format of a picture that <see cref="QmpClient.ScreendumpAsync"/> takes.
/// </summary>
public enum QmpImageFormat
{
    /// <summary>
    /// Pixels without compression (<c>ppm</c>). Every QEMU can write it.
    /// </summary>
    Ppm,

    /// <summary>
    /// A PNG file (<c>png</c>). It needs QEMU 7.1, built with PNG.
    /// </summary>
    Png,
}
