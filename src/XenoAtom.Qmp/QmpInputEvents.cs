// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;

namespace XenoAtom.Qmp;

/// <summary>
/// Identifies a pointer input axis for QMP <c>input-send-event</c>.
/// </summary>
public enum QmpInputAxis
{
    /// <summary>
    /// Horizontal axis (<c>x</c>).
    /// </summary>
    X,

    /// <summary>
    /// Vertical axis (<c>y</c>).
    /// </summary>
    Y,
}

/// <summary>
/// Identifies a mouse or pointer button for QMP <c>input-send-event</c>.
/// </summary>
public enum QmpInputButton
{
    /// <summary>
    /// Left mouse button (<c>left</c>).
    /// </summary>
    Left,

    /// <summary>
    /// Middle mouse button (<c>middle</c>).
    /// </summary>
    Middle,

    /// <summary>
    /// Right mouse button (<c>right</c>).
    /// </summary>
    Right,

    /// <summary>
    /// One step of the wheel up (<c>wheel-up</c>). It is pressed and released like a button.
    /// </summary>
    WheelUp,

    /// <summary>
    /// One step of the wheel down (<c>wheel-down</c>).
    /// </summary>
    WheelDown,

    /// <summary>
    /// Side mouse button, which many programs use for "back" (<c>side</c>).
    /// </summary>
    Side,

    /// <summary>
    /// Extra mouse button, which many programs use for "forward" (<c>extra</c>).
    /// </summary>
    Extra,

    /// <summary>
    /// One step of the wheel to the left (<c>wheel-left</c>).
    /// </summary>
    WheelLeft,

    /// <summary>
    /// One step of the wheel to the right (<c>wheel-right</c>).
    /// </summary>
    WheelRight,
}

/// <summary>
/// Identifies how a <see cref="QmpKeyValue"/> encodes a keyboard key.
/// </summary>
public enum QmpKeyValueKind
{
    /// <summary>
    /// Symbolic QEMU <c>QKeyCode</c> name (for example <c>a</c>, <c>ret</c>, <c>shift</c>).
    /// </summary>
    QCode,

    /// <summary>
    /// Raw numeric keycode.
    /// </summary>
    Number,
}

/// <summary>
/// Represents a key identifier for <see cref="QmpKeyEvent"/>.
/// </summary>
public readonly record struct QmpKeyValue
{
    private QmpKeyValue(QmpKeyValueKind kind, string? qcode, int number)
    {
        Kind = kind;
        QCode = qcode;
        Number = number;
    }

    /// <summary>
    /// Gets the key encoding kind.
    /// </summary>
    public QmpKeyValueKind Kind { get; }

    /// <summary>
    /// Gets the symbolic QEMU <c>QKeyCode</c> name when <see cref="Kind"/> is <see cref="QmpKeyValueKind.QCode"/>.
    /// </summary>
    public string? QCode { get; }

    /// <summary>
    /// Gets the numeric keycode when <see cref="Kind"/> is <see cref="QmpKeyValueKind.Number"/>.
    /// </summary>
    public int Number { get; }

    /// <summary>
    /// Creates a key value from a symbolic QEMU <c>QKeyCode</c> name.
    /// </summary>
    /// <param name="qcode">The QEMU <c>QKeyCode</c> string (non-empty).</param>
    /// <returns>A <see cref="QmpKeyValue"/> representing the key.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="qcode"/> is null, empty, or whitespace.</exception>
    public static QmpKeyValue FromQCode(string qcode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(qcode);
        return new QmpKeyValue(QmpKeyValueKind.QCode, qcode, 0);
    }

    /// <summary>
    /// Creates a key value from a numeric keycode.
    /// </summary>
    /// <param name="number">The numeric keycode.</param>
    /// <returns>A <see cref="QmpKeyValue"/> representing the key.</returns>
    public static QmpKeyValue FromNumber(int number)
    {
        return new QmpKeyValue(QmpKeyValueKind.Number, null, number);
    }
}

/// <summary>
/// The base of what <see cref="QmpClient.SendInputEventsAsync"/> sends: a <see cref="QmpKeyEvent"/>, <see cref="QmpButtonEvent"/>, <see cref="QmpAbsEvent"/> or <see cref="QmpRelEvent"/>.
/// </summary>
public abstract class QmpInputEvent
{
    private protected QmpInputEvent()
    {
    }

    /// <summary>Writes the event as JSON.</summary>
    internal void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("type"u8, Type);
        writer.WriteStartObject("data"u8);
        WriteData(writer);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private protected abstract ReadOnlySpan<byte> Type { get; }

    private protected abstract void WriteData(Utf8JsonWriter writer);

    private protected static ReadOnlySpan<byte> GetName(QmpInputAxis axis) => axis == QmpInputAxis.X ? "x"u8 : "y"u8;
}

/// <summary>
/// Represents a keyboard press or release event for QMP <c>input-send-event</c>.
/// </summary>
public sealed class QmpKeyEvent : QmpInputEvent
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QmpKeyEvent"/> class.
    /// </summary>
    /// <param name="key">The key identifier.</param>
    /// <param name="down"><see langword="true"/> for key press; <see langword="false"/> for key release.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="key"/> is an uninitialized <see cref="QmpKeyValueKind.QCode"/> without a code.</exception>
    public QmpKeyEvent(QmpKeyValue key, bool down)
    {
        if (key.Kind == QmpKeyValueKind.QCode && string.IsNullOrWhiteSpace(key.QCode))
        {
            throw new ArgumentException("A QCode key event requires a non-empty QCode.", nameof(key));
        }

        Key = key;
        Down = down;
    }

    /// <summary>
    /// Gets the key identifier.
    /// </summary>
    public QmpKeyValue Key { get; }

    /// <summary>
    /// Gets a value indicating whether the key is pressed (<see langword="true"/>) or released (<see langword="false"/>).
    /// </summary>
    public bool Down { get; }

    /// <summary>
    /// Creates a keyboard event using a symbolic QEMU <c>QKeyCode</c>.
    /// </summary>
    /// <param name="qcode">The QEMU <c>QKeyCode</c> string.</param>
    /// <param name="down"><see langword="true"/> for key press; <see langword="false"/> for key release.</param>
    public static QmpKeyEvent FromQCode(string qcode, bool down) => new(QmpKeyValue.FromQCode(qcode), down);

    /// <summary>
    /// Creates a keyboard event using a numeric keycode.
    /// </summary>
    /// <param name="number">The numeric keycode.</param>
    /// <param name="down"><see langword="true"/> for key press; <see langword="false"/> for key release.</param>
    public static QmpKeyEvent FromNumber(int number, bool down) => new(QmpKeyValue.FromNumber(number), down);

    private protected override ReadOnlySpan<byte> Type => "key"u8;

    private protected override void WriteData(Utf8JsonWriter writer)
    {
        writer.WriteBoolean("down"u8, Down);
        writer.WriteStartObject("key"u8);
        if (Key.Kind == QmpKeyValueKind.QCode)
        {
            writer.WriteString("type"u8, "qcode"u8);
            writer.WriteString("data"u8, Key.QCode);
        }
        else
        {
            writer.WriteString("type"u8, "number"u8);
            writer.WriteNumber("data"u8, Key.Number);
        }
        writer.WriteEndObject();
    }
}

/// <summary>
/// Represents a mouse or pointer button event for QMP <c>input-send-event</c>.
/// </summary>
public sealed class QmpButtonEvent : QmpInputEvent
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QmpButtonEvent"/> class.
    /// </summary>
    /// <param name="button">The pointer button.</param>
    /// <param name="down"><see langword="true"/> for press; <see langword="false"/> for release.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown for an undefined button.</exception>
    public QmpButtonEvent(QmpInputButton button, bool down)
    {
        if (button is < QmpInputButton.Left or > QmpInputButton.WheelRight)
            throw new ArgumentOutOfRangeException(nameof(button));
        Button = button;
        Down = down;
    }

    /// <summary>
    /// Gets the pointer button.
    /// </summary>
    public QmpInputButton Button { get; }

    /// <summary>
    /// Gets a value indicating whether the button is pressed (<see langword="true"/>) or released (<see langword="false"/>).
    /// </summary>
    public bool Down { get; }

    private protected override ReadOnlySpan<byte> Type => "btn"u8;

    private protected override void WriteData(Utf8JsonWriter writer)
    {
        writer.WriteBoolean("down"u8, Down);
        writer.WriteString("button"u8, Button switch
        {
            QmpInputButton.Left => "left"u8,
            QmpInputButton.Middle => "middle"u8,
            QmpInputButton.Right => "right"u8,
            QmpInputButton.WheelUp => "wheel-up"u8,
            QmpInputButton.WheelDown => "wheel-down"u8,
            QmpInputButton.WheelLeft => "wheel-left"u8,
            QmpInputButton.WheelRight => "wheel-right"u8,
            QmpInputButton.Side => "side"u8,
            _ => "extra"u8,
        });
    }
}

/// <summary>
/// Represents a relative pointer motion event for QMP <c>input-send-event</c>.
/// </summary>
public sealed class QmpRelEvent : QmpInputEvent
{
    /// <summary>
    /// Initializes a new instance of the <see cref="QmpRelEvent"/> class.
    /// </summary>
    /// <param name="axis">The motion axis.</param>
    /// <param name="value">The relative delta along the axis.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown for an undefined axis.</exception>
    public QmpRelEvent(QmpInputAxis axis, int value)
    {
        if (axis is not (QmpInputAxis.X or QmpInputAxis.Y))
            throw new ArgumentOutOfRangeException(nameof(axis));
        Axis = axis;
        Value = value;
    }

    /// <summary>
    /// Gets the motion axis.
    /// </summary>
    public QmpInputAxis Axis { get; }

    /// <summary>
    /// Gets the relative movement delta.
    /// </summary>
    public int Value { get; }

    private protected override ReadOnlySpan<byte> Type => "rel"u8;

    private protected override void WriteData(Utf8JsonWriter writer)
    {
        writer.WriteString("axis"u8, GetName(Axis));
        writer.WriteNumber("value"u8, Value);
    }
}

/// <summary>
/// Represents an absolute pointer position event for QMP <c>input-send-event</c>.
/// Coordinates are normalized to the QEMU absolute input range <c>[0, 32767]</c>.
/// </summary>
public sealed class QmpAbsEvent : QmpInputEvent
{
    /// <summary>
    /// Minimum QMP absolute axis coordinate (<c>0</c>).
    /// </summary>
    public const int MinValue = 0;

    /// <summary>
    /// Maximum QMP absolute axis coordinate (<c>32767</c>).
    /// </summary>
    public const int MaxValue = 32767;

    /// <summary>
    /// Initializes a new instance of the <see cref="QmpAbsEvent"/> class.
    /// </summary>
    /// <param name="axis">The pointer axis.</param>
    /// <param name="value">The absolute coordinate in <c>[0, 32767]</c>.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown for an undefined axis or a value outside <c>[0, 32767]</c>.</exception>
    public QmpAbsEvent(QmpInputAxis axis, int value)
    {
        if (axis is not (QmpInputAxis.X or QmpInputAxis.Y))
            throw new ArgumentOutOfRangeException(nameof(axis));
        if (value is < MinValue or > MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Absolute coordinate must be between {MinValue} and {MaxValue}.");
        }

        Axis = axis;
        Value = value;
    }

    /// <summary>
    /// Gets the pointer axis.
    /// </summary>
    public QmpInputAxis Axis { get; }

    /// <summary>
    /// Gets the absolute coordinate in <c>[0, 32767]</c>.
    /// </summary>
    public int Value { get; }

    /// <summary>
    /// Scales a pixel of the screen to the absolute range <c>[0, 32767]</c>. The value is the middle of the pixel, so that the guest does not round it to the one beside it.
    /// </summary>
    /// <param name="pixel">The 0-based pixel coordinate (clamped to <c>[0, displayDimension - 1]</c>).</param>
    /// <param name="displayDimension">The display width or height in pixels (must be greater than 0).</param>
    /// <returns>The scaled QMP absolute coordinate in <c>[0, 32767]</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="displayDimension"/> is less than or equal to 0.</exception>
    public static int ScalePixelToAbs(int pixel, int displayDimension)
    {
        if (displayDimension <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(displayDimension), displayDimension, "Display dimension must be greater than zero.");
        }

        pixel = Math.Clamp(pixel, 0, displayDimension - 1);
        return (int)((2L * pixel + 1) * MaxValue / (2L * displayDimension));
    }

    /// <summary>
    /// Creates the two events that move the pointer to a pixel of the screen. Send both together.
    /// </summary>
    /// <param name="x">The 0-based X pixel coordinate.</param>
    /// <param name="y">The 0-based Y pixel coordinate.</param>
    /// <param name="displayWidth">The display width in pixels.</param>
    /// <param name="displayHeight">The display height in pixels.</param>
    /// <returns>A tuple containing the scaled X and Y absolute events.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="displayWidth"/> or <paramref name="displayHeight"/> is less than or equal to 0.</exception>
    public static (QmpAbsEvent X, QmpAbsEvent Y) FromPixelCoordinates(int x, int y, int displayWidth, int displayHeight)
    {
        var absX = new QmpAbsEvent(QmpInputAxis.X, ScalePixelToAbs(x, displayWidth));
        var absY = new QmpAbsEvent(QmpInputAxis.Y, ScalePixelToAbs(y, displayHeight));
        return (absX, absY);
    }

    private protected override ReadOnlySpan<byte> Type => "abs"u8;

    private protected override void WriteData(Utf8JsonWriter writer)
    {
        writer.WriteString("axis"u8, GetName(Axis));
        writer.WriteNumber("value"u8, Value);
    }
}
