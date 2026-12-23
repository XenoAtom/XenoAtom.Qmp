// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;

namespace XenoAtom.Qmp.Tests;

[TestClass]
public sealed class QmpInputEventsTests
{
    [TestMethod]
    public async Task SendInputEvents_SerializesAllEventKindsCorrectly()
    {
        JsonElement? capturedArgs = null;

        await using var server = new MockQmpServer(async (conn, cmd, id, args, ct) =>
        {
            if (cmd == "input-send-event")
            {
                capturedArgs = args;
            }

            await conn.SendReturnAsync(id, "{}", ct);
        });

        await using var client = await QmpClient.ConnectAsync(server.EndPoint);

        var (absX, absY) = QmpAbsEvent.FromPixelCoordinates(640, 360, 1280, 720);
        QmpInputEvent[] events =
        [
            QmpKeyEvent.FromQCode("a", down: true),
            QmpKeyEvent.FromNumber(30, down: false),
            absX,
            absY,
            new QmpRelEvent(QmpInputAxis.X, -12),
            new QmpButtonEvent(QmpInputButton.Left, down: true),
            new QmpButtonEvent(QmpInputButton.WheelDown, down: true),
            new QmpButtonEvent(QmpInputButton.WheelLeft, down: true),
        ];

        await client.SendInputEventsAsync(events, device: "tablet0", head: 0);

        Assert.IsTrue(capturedArgs.HasValue);
        JsonElement root = capturedArgs.Value;
        Assert.AreEqual("tablet0", root.GetProperty("device").GetString());
        Assert.AreEqual(0, root.GetProperty("head").GetInt32());

        JsonElement list = root.GetProperty("events");
        Assert.AreEqual(8, list.GetArrayLength());

        // 0: key qcode
        Assert.AreEqual("key", list[0].GetProperty("type").GetString());
        Assert.IsTrue(list[0].GetProperty("data").GetProperty("down").GetBoolean());
        Assert.AreEqual("qcode", list[0].GetProperty("data").GetProperty("key").GetProperty("type").GetString());
        Assert.AreEqual("a", list[0].GetProperty("data").GetProperty("key").GetProperty("data").GetString());

        // 1: key number
        Assert.AreEqual("number", list[1].GetProperty("data").GetProperty("key").GetProperty("type").GetString());
        Assert.AreEqual(30, list[1].GetProperty("data").GetProperty("key").GetProperty("data").GetInt32());
        Assert.IsFalse(list[1].GetProperty("data").GetProperty("down").GetBoolean());

        // 2 & 3: abs x/y
        Assert.AreEqual("abs", list[2].GetProperty("type").GetString());
        Assert.AreEqual("x", list[2].GetProperty("data").GetProperty("axis").GetString());
        Assert.AreEqual(QmpAbsEvent.ScalePixelToAbs(640, 1280), list[2].GetProperty("data").GetProperty("value").GetInt32());
        Assert.AreEqual("y", list[3].GetProperty("data").GetProperty("axis").GetString());

        // 4: rel
        Assert.AreEqual("rel", list[4].GetProperty("type").GetString());
        Assert.AreEqual(-12, list[4].GetProperty("data").GetProperty("value").GetInt32());

        // 5 & 6: btn
        Assert.AreEqual("btn", list[5].GetProperty("type").GetString());
        Assert.AreEqual("left", list[5].GetProperty("data").GetProperty("button").GetString());
        Assert.AreEqual("wheel-down", list[6].GetProperty("data").GetProperty("button").GetString());
        Assert.AreEqual("wheel-left", list[7].GetProperty("data").GetProperty("button").GetString());
    }

    [TestMethod]
    public void QmpAbsEvent_ScalingAndBoundsValidation()
    {
        // Outside of the screen is its edge.
        Assert.AreEqual(QmpAbsEvent.ScalePixelToAbs(0, 1920), QmpAbsEvent.ScalePixelToAbs(-10, 1920));
        Assert.AreEqual(QmpAbsEvent.ScalePixelToAbs(1919, 1920), QmpAbsEvent.ScalePixelToAbs(5000, 1920));
        Assert.AreEqual(QmpAbsEvent.MaxValue / 2, QmpAbsEvent.ScalePixelToAbs(0, 1));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpAbsEvent(QmpInputAxis.X, -1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpAbsEvent(QmpInputAxis.Y, 32768));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => QmpAbsEvent.ScalePixelToAbs(0, 0));
        Assert.AreEqual(QmpAbsEvent.MaxValue - 1, QmpAbsEvent.ScalePixelToAbs(int.MaxValue, int.MaxValue));
        Assert.AreEqual(0, QmpAbsEvent.ScalePixelToAbs(int.MinValue, int.MaxValue));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpAbsEvent((QmpInputAxis)99, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpRelEvent((QmpInputAxis)99, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpButtonEvent((QmpInputButton)99, true));
    }

    [TestMethod]
    public void QmpKeyMapper_AsciiTextAndCombos()
    {
        QmpInputEvent[] events = QmpKeyMapper.FromAsciiText("Hi!\r\n");

        // 'H' => shift down, h down, h up, shift up (4)
        // 'i' => i down, i up (2)
        // '!' => shift down, 1 down, 1 up, shift up (4)
        // '\r\n' => ret down, ret up (2)
        Assert.AreEqual(12, events.Length);
        Assert.AreEqual("shift", ((QmpKeyEvent)events[0]).Key.QCode);
        Assert.IsTrue(((QmpKeyEvent)events[0]).Down);
        Assert.AreEqual("h", ((QmpKeyEvent)events[1]).Key.QCode);
        Assert.AreEqual("shift", ((QmpKeyEvent)events[3]).Key.QCode);
        Assert.IsFalse(((QmpKeyEvent)events[3]).Down);
        Assert.AreEqual("1", ((QmpKeyEvent)events[7]).Key.QCode);
        Assert.AreEqual("ret", ((QmpKeyEvent)events[10]).Key.QCode);

        // Non-ASCII character is rejected.
        Assert.ThrowsExactly<ArgumentException>(() => QmpKeyMapper.FromAsciiText("café"));

        // Key combo presses in order and releases in reverse order.
        QmpInputEvent[] combo = QmpKeyMapper.CreateKeyCombo("Ctrl", "Alt", "Enter");
        Assert.AreEqual(6, combo.Length);
        Assert.AreEqual(("ctrl", true), (((QmpKeyEvent)combo[0]).Key.QCode, ((QmpKeyEvent)combo[0]).Down));
        Assert.AreEqual(("alt", true), (((QmpKeyEvent)combo[1]).Key.QCode, ((QmpKeyEvent)combo[1]).Down));
        Assert.AreEqual(("ret", true), (((QmpKeyEvent)combo[2]).Key.QCode, ((QmpKeyEvent)combo[2]).Down));
        Assert.AreEqual(("ret", false), (((QmpKeyEvent)combo[3]).Key.QCode, ((QmpKeyEvent)combo[3]).Down));
        Assert.AreEqual(("alt", false), (((QmpKeyEvent)combo[4]).Key.QCode, ((QmpKeyEvent)combo[4]).Down));
        Assert.AreEqual(("ctrl", false), (((QmpKeyEvent)combo[5]).Key.QCode, ((QmpKeyEvent)combo[5]).Down));
    }

    /// <summary>A guest gets the value of a tablet, from 0 to 32767, and scales it to its screen. These are the formulas of libinput and of Windows.</summary>
    [TestMethod]
    [DataRow(1)]
    [DataRow(640)]
    [DataRow(1280)]
    [DataRow(1366)]
    [DataRow(1920)]
    [DataRow(2560)]
    [DataRow(3840)]
    [DataRow(7680)]
    public void Pixel_is_the_same_in_the_guest(int size)
    {
        for (var pixel = 0; pixel < size; pixel++)
        {
            var value = QmpAbsEvent.ScalePixelToAbs(pixel, size);
            Assert.AreEqual(pixel, (int)((long)value * size / 32768), "Linux");
            Assert.AreEqual(pixel, (int)((long)value * 65535 / 32767 * size / 65536), "Windows");
        }
    }

    [TestMethod]
    public async Task Head_needs_a_device()
    {
        // QEMU ignores a head without a device, so the input would go to another screen without a word.
        using var stream = new FakeQemuStream();
        await using var client = await QmpClient.ConnectAsync(stream);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await client.SendInputEventsAsync(QmpKeyMapper.FromAsciiText("a"), head: 1).WaitAsync(TestTime.Limit));
    }

    [TestMethod]
    public void Print_screen_is_the_key_that_a_keyboard_has() => Assert.AreEqual("print", QmpKeyMapper.NormalizeKeyName("PrintScreen"));
}
