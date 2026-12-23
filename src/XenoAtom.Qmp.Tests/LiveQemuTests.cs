// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace XenoAtom.Qmp.Tests;

/// <summary>What this library and its documents say about QEMU, checked with a real one.</summary>
[TestClass]
public sealed class LiveQemuTests
{
    [TestMethod]
    public async Task Tcp_port_serves_one_client_at_a_time()
    {
        var (qemu, port) = await LiveQemu.ListenTcpAsync();
        await using var _ = qemu;
        await using (var client = await QmpClient.ConnectTcpAsync("127.0.0.1", port))
        {
            Assert.IsGreaterThan(0, client.Greeting.Version.Major);
            Assert.AreEqual("running", (await client.QueryStatusAsync()).Status);
            var error = await Assert.ThrowsExactlyAsync<TimeoutException>(() => QmpClient.ConnectTcpAsync("127.0.0.1", port, new QmpClientOptions { ConnectTimeout = TimeSpan.FromMilliseconds(500) }));
            Assert.Contains("one client at a time", error.Message);
            Assert.IsTrue((await client.QueryStatusAsync()).Running);
        }

        // The place is free as soon as the client is disposed.
        await using var next = await QmpClient.ConnectTcpAsync("localhost", port);
        await next.QuitAsync();
        Assert.AreEqual((0, ""), await qemu.WaitForExitAsync());
    }

    [TestMethod]
    public async Task Unix_socket_works_too()
    {
        var (qemu, path) = LiveQemu.ListenUnix();
        await using var _ = qemu;
        await using var client = await qemu.ConnectWhenReadyAsync(() => QmpClient.ConnectUnixAsync(path));
        Assert.IsTrue((await client.QueryStatusAsync()).Running);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public async Task Named_pipe_works_too()
    {
        var (qemu, name) = LiveQemu.ListenPipe();
        await using var _ = qemu;
        await using var client = await qemu.ConnectWhenReadyAsync(async () =>
        {
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(TestTime.Limit, CancellationToken.None);
            return await QmpClient.ConnectAsync(pipe);
        });
        Assert.IsTrue((await client.QueryStatusAsync()).Running);
    }

    [TestMethod]
    public async Task Events_tell_what_happens_to_the_machine()
    {
        var (qemu, client) = await LiveQemu.ConnectAsync();
        await using var _ = qemu;
        await using var __ = client;
        var start = DateTimeOffset.UtcNow;
        await client.StopAsync();
        Assert.AreEqual(new QmpVmStatus(false, "paused"), await client.QueryStatusAsync());
        await client.ContAsync();
        await client.SystemResetAsync();
        await client.SystemPowerdownAsync();
        await client.QuitAsync();

        var events = new List<QmpEvent>();
        await foreach (var item in client.ReadEventsAsync())
        {
            // The firmware answers a reset with one of its own, when it had the time to begin before.
            if (item.Name == "RESET" && item.Data!.Value.GetProperty("guest").GetBoolean()) continue;
            if (item.Name is "STOP" or "RESUME" or "RESET" or "POWERDOWN" or "SHUTDOWN") events.Add(item);
        }
        Assert.AreSequenceEqual(["STOP", "RESUME", "RESET", "POWERDOWN", "SHUTDOWN"], events.Select(static item => item.Name));
        foreach (var item in events) Assert.IsLessThan(TestTime.Limit, (item.Timestamp!.Value - start).Duration());
        Assert.AreEqual(0, client.DroppedEventCount);
        Assert.IsFalse(client.IsConnected);
        Assert.AreEqual((0, ""), await qemu.WaitForExitAsync());
    }

    [TestMethod]
    public async Task Qemu_that_is_killed_ends_all_that_waits()
    {
        var (qemu, client) = await LiveQemu.ConnectAsync();
        await using var _ = qemu;
        await using var __ = client;
        var reading = Task.Run(async () =>
        {
            await foreach (var ___ in client.ReadEventsAsync()) { }
        });
        qemu.Kill();
        await reading.WaitAsync(TestTime.Limit);
        await Assert.ThrowsExactlyAsync<QmpConnectionException>(() => client.QueryStatusAsync());
    }

    [TestMethod]
    public async Task Picture_of_the_screen_is_the_same_in_both_formats()
    {
        var (qemu, client) = await LiveQemu.ConnectAsync();
        await using var _ = qemu;
        await using var __ = client;
        string ppm = Path.Combine(qemu.Folder, "screen.ppm"), png = Path.Combine(qemu.Folder, "screen.png");
        byte[] converted, convertedPixels;
        int width, height;
        var clock = Stopwatch.StartNew();
        do
        {
            // The firmware clears the screen before it writes something. A picture with one color would prove nothing.
            Assert.IsLessThan(TestTime.Limit, clock.Elapsed);
            await client.ContAsync();
            await client.StopAsync(); // The picture does not change any more
            await client.ScreendumpAsync(ppm);
            converted = PpmToPngConverter.Convert(await File.ReadAllBytesAsync(ppm));
            Assert.IsTrue(PpmToPngConverter.TryReadPngDimensions(converted, out width, out height));
            convertedPixels = DecodePng(converted, width, height);
        }
        while (!convertedPixels.AsSpan().ContainsAnyExcept(convertedPixels[0]));

        await client.ScreendumpAsync(png, QmpImageFormat.Png);
        var original = await File.ReadAllBytesAsync(png);
        Assert.IsTrue(PpmToPngConverter.TryReadPngDimensions(original, out var pngWidth, out var pngHeight));
        Assert.AreEqual((pngWidth, pngHeight), (width, height));
        Assert.IsTrue(convertedPixels.AsSpan().SequenceEqual(DecodePng(original, width, height)));

        await Assert.ThrowsExactlyAsync<QmpCommandException>(() => client.ScreendumpAsync(ppm, device: "nothing", head: 0));
        // A path that is not complete begins at the folder of QEMU.
        await client.ScreendumpAsync("other.ppm");
        Assert.IsTrue(File.Exists(Path.Combine(qemu.Folder, "other.ppm")));
    }

    [TestMethod]
    public async Task Text_is_refused_exactly_when_QEMU_cannot_read_it()
    {
        var (qemu, port) = await LiveQemu.ListenTcpAsync();
        await using var _ = qemu;
        using var peer = new TcpClient();
        await peer.ConnectAsync("127.0.0.1", port);
        using var reader = new StreamReader(peer.GetStream());
        await reader.ReadLineAsync().WaitAsync(TestTime.Limit);

        string[] texts =
        [
            "a", "\u00E9", "\uFFFD", "\U0001F600", "\uFDCF", "\uFDD0", "\uFDEF", "\uFDF0", "\uFFFE", "\uFFFF", "\U0001FFFE", "\U0010FFFF", "\U0010FFFD",
            @"\u0000", @"\\ud800", @"\ud83d\ude00", @"\ud83f\udfff", @"\ud800", @"\udc00", @"\ud800a", @"\ud800\u0061", @"\ud800\ud83d\ude00", @"\uffff", @"\ufdd0", @"\\\uffff",
        ];
        foreach (var text in texts)
        {
            // It is refused as an unknown command, or before that without a number.
            var message = Encoding.UTF8.GetBytes($$"""{"execute": "{{text}}", "id": "1"}""");
            await peer.GetStream().WriteAsync((byte[])[.. message, (byte)'\n']);
            var answer = JsonNode.Parse((await reader.ReadLineAsync().WaitAsync(TestTime.Limit))!)!;
            Assert.AreEqual(answer["id"] is null, QmpMessage.FindFault(message, isForQemu: true) is not null, $"{text} {answer}");
        }
    }

    [TestMethod]
    public async Task Input_is_accepted_and_all_keys_are_known()
    {
        var (qemu, client) = await LiveQemu.ConnectAsync();
        await using var _ = qemu;
        await using var __ = client;
        var (x, y) = QmpAbsEvent.FromPixelCoordinates(10, 20, 640, 480);
        await client.SendInputEventsAsync([x, y]);
        foreach (var button in Enum.GetValues<QmpInputButton>()) await client.SendInputEventsAsync([new QmpButtonEvent(button, down: true), new QmpButtonEvent(button, down: false)]);
        await client.SendInputEventsAsync(QmpKeyMapper.CreateKeyCombo("ctrl", "alt", "delete"));
        await client.SendInputEventsAsync([QmpKeyEvent.FromNumber(30, down: true), QmpKeyEvent.FromNumber(30, down: false)]);

        // QEMU refuses all events of a call when it does not know one of them.
        for (var c = ' '; c <= '~'; c++) await client.SendInputEventsAsync(QmpKeyMapper.FromAsciiText([c]));
        string[] names =
        [
            "enter", "return", "escape", "space", "spacebar", "bksp", "del", "ins", "pageup", "page_up", "pagedown", "page_down", "control", "lctrl", "ctrl_l", "left_ctrl", "rctrl", "right_ctrl",
            "lalt", "alt_l", "left_alt", "ralt", "right_alt", "lshift", "shift_l", "left_shift", "rshift", "right_shift", "super", "meta", "win", "cmd", "super_l", "super_r", "meta_r",
            "capslock", "numlock", "scrolllock", "printscreen", "prtsc", "f12", "home", "kp_enter",
        ];
        foreach (var name in names) await client.SendInputEventsAsync(QmpKeyMapper.CreateKeyCombo(name));
        await Assert.ThrowsExactlyAsync<QmpCommandException>(() => client.SendInputEventsAsync(QmpKeyMapper.CreateKeyCombo("nothing")));

        await client.StopAsync();
        await Assert.ThrowsExactlyAsync<QmpCommandException>(() => client.SendInputEventsAsync(QmpKeyMapper.CreateKeyCombo("a")));
    }

    [TestMethod]
    public async Task Commands_and_their_errors_come_from_QEMU()
    {
        var (qemu, client) = await LiveQemu.ConnectAsync();
        await using var _ = qemu;
        await using var __ = client;
        Assert.Contains("screendump", await client.QueryCommandsAsync());
        Assert.IsGreaterThan(100, (await client.QueryQmpSchemaAsync()).GetArrayLength());

        var error = await Assert.ThrowsExactlyAsync<QmpCommandException>(() => client.ExecuteAsync("no-such-command"));
        Assert.AreEqual(("CommandNotFound", "no-such-command"), (error.ErrorClass, error.CommandName));
        error = await Assert.ThrowsExactlyAsync<QmpCommandException>(() => client.ExecuteAsync("set_link", new JsonObject { ["name"] = "net0", ["up"] = false }));
        Assert.AreEqual("DeviceNotFound", error.ErrorClass);
        var registers = await client.ExecuteAsync("human-monitor-command", new JsonObject { ["command-line"] = "info registers" }, TimeSpan.FromMinutes(1));
        Assert.Contains("CPL=", registers.GetString()!);

        // Text that is not ASCII arrives as it is.
        error = await Assert.ThrowsExactlyAsync<QmpCommandException>(() => client.ExecuteAsync("é\0🙂"));
        Assert.Contains("é\0🙂", error.ErrorDescription);

        // Each call gets its own answer.
        var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(i => client.ExecuteAsync("human-monitor-command", new JsonObject { ["command-line"] = $"print/d {i}" })));
        for (var i = 0; i < results.Length; i++) Assert.AreEqual(i.ToString(), results[i].GetString()!.Trim());
        Assert.IsTrue(client.IsConnected);
    }

    /// <summary>Gets the pixels of a PNG with 24 bits for each one.</summary>
    private static byte[] DecodePng(byte[] png, int width, int height)
    {
        Assert.AreEqual((8, 2, 0), (png[24], png[25], png[28]), "Bits, color type and interlacing");
        using var packed = new MemoryStream();
        for (var i = 8; i < png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(i));
            if (png.AsSpan(i + 4, 4).SequenceEqual("IDAT"u8)) packed.Write(png, i + 8, length);
            i += length + 12;
        }
        packed.Position = 0;
        using var data = new ZLibStream(packed, CompressionMode.Decompress);

        var stride = width * 3;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            var filter = data.ReadByte();
            data.ReadExactly(pixels, y * stride, stride);
            for (var x = 0; x < stride; x++)
            {
                int left = x < 3 ? 0 : pixels[y * stride + x - 3], up = y == 0 ? 0 : pixels[(y - 1) * stride + x], corner = x < 3 || y == 0 ? 0 : pixels[(y - 1) * stride + x - 3];
                var guess = left + up - corner;
                pixels[y * stride + x] += (byte)(filter switch
                {
                    0 => 0,
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => Math.Abs(guess - left) <= Math.Abs(guess - up) && Math.Abs(guess - left) <= Math.Abs(guess - corner) ? left : Math.Abs(guess - up) <= Math.Abs(guess - corner) ? up : corner,
                    _ => throw new InvalidDataException($"The filter {filter} is unknown."),
                });
            }
        }
        return pixels;
    }
}
