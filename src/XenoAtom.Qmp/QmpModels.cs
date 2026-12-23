// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;

namespace XenoAtom.Qmp;

/// <summary>
/// Represents the QEMU version reported in the QMP greeting.
/// </summary>
/// <param name="Major">The QEMU major version.</param>
/// <param name="Minor">The QEMU minor version.</param>
/// <param name="Micro">The QEMU micro version.</param>
/// <param name="Package">The QEMU package version string.</param>
public sealed record QmpVersion(int Major, int Minor, int Micro, string Package);

/// <summary>
/// Represents the initial greeting message sent by a QMP server upon connection.
/// </summary>
/// <param name="Version">The QEMU version details.</param>
/// <param name="Capabilities">The capabilities advertised by the QMP server.</param>
public sealed record QmpGreeting(QmpVersion Version, IReadOnlyList<string> Capabilities);

/// <summary>
/// Represents the VM run-state returned by the QMP <c>query-status</c> command.
/// </summary>
/// <param name="Running">Whether the virtual CPUs are currently running.</param>
/// <param name="Singlestep">Whether the VM is in single-step mode (always <see langword="false"/> on newer QEMU versions where the field may be omitted).</param>
/// <param name="Status">The QMP run-state string (for example <c>running</c>, <c>paused</c>, <c>shutdown</c>, or <c>prelaunch</c>).</param>
public sealed record QmpVmStatus(bool Running, bool Singlestep, string Status);

/// <summary>
/// Represents a single QMP command descriptor returned by <c>query-commands</c>.
/// </summary>
/// <param name="Name">The QMP command name.</param>
public sealed record QmpCommandInfo(string Name);

/// <summary>
/// Represents the timestamp attached to an asynchronous QMP event.
/// </summary>
/// <param name="Seconds">Whole seconds since the Unix epoch.</param>
/// <param name="Microseconds">Sub-second microseconds component.</param>
public sealed record QmpTimestamp(long Seconds, long Microseconds)
{
    /// <summary>
    /// Converts this QMP timestamp into a UTC <see cref="DateTimeOffset"/>.
    /// </summary>
    public DateTimeOffset ToDateTimeOffset() => DateTimeOffset.FromUnixTimeSeconds(Seconds).AddMicroseconds(Microseconds);
}

/// <summary>
/// Represents an asynchronous event emitted by the QMP server.
/// </summary>
/// <param name="Event">The event name (for example <c>RESET</c>, <c>SHUTDOWN</c>, <c>STOP</c>, or <c>RESUME</c>).</param>
/// <param name="Timestamp">The optional event timestamp.</param>
/// <param name="Data">The optional JSON event payload.</param>
public sealed record QmpEvent(string Event, QmpTimestamp? Timestamp, JsonElement? Data);

/// <summary>
/// Image output format supported by the QMP <c>screendump</c> command.
/// </summary>
public enum QmpImageFormat
{
    /// <summary>
    /// Portable Pixmap binary format (<c>ppm</c>, P6).
    /// </summary>
    Ppm,

    /// <summary>
    /// Portable Network Graphics format (<c>png</c>).
    /// </summary>
    Png,
}
