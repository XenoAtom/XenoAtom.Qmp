// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO.Pipes;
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
        await client.StopAsync(); // The picture does not change any more
        string ppm = Path.Combine(qemu.Folder, "screen.ppm"), png = Path.Combine(qemu.Folder, "screen.png");
        await client.ScreendumpAsync(ppm);
        await client.ScreendumpAsync(png, QmpImageFormat.Png);
        var converted = PpmToPngConverter.Convert(await File.ReadAllBytesAsync(ppm));
        Assert.IsTrue(PpmToPngConverter.TryReadPngDimensions(converted, out var width, out var height));
        Assert.IsTrue(PpmToPngConverter.TryReadPngDimensions(await File.ReadAllBytesAsync(png), out var pngWidth, out var pngHeight));
        Assert.AreEqual((pngWidth, pngHeight), (width, height));
        Assert.IsGreaterThan(100, width);

        await Assert.ThrowsExactlyAsync<QmpCommandException>(() => client.ScreendumpAsync(ppm, device: "nothing", head: 0));
        // A path that is not complete begins at the folder of QEMU.
        await client.ScreendumpAsync("other.ppm");
        Assert.IsTrue(File.Exists(Path.Combine(qemu.Folder, "other.ppm")));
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
}
