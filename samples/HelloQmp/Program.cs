// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

// Starts a virtual machine, takes a picture of its screen, restarts it with Ctrl+Alt+Delete, and ends it.
//
//   HelloQmp <path of qemu-system-x86_64> [<other arguments for QEMU> ...]
//
// Without other arguments the machine has no disk, and the picture shows its firmware, which looks for one.

using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using XenoAtom.Qmp;

if (args is not [var program, .. var arguments])
{
    Console.WriteLine("HelloQmp <path of qemu-system-x86_64> [<other arguments for QEMU> ...]");
    return 1;
}

// QEMU connects to this program, and not this program to QEMU: so it needs no free port, and nobody has to try until QEMU listens.
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();

// With -S the machine waits until it is told to go on.
Process qemu;
try
{
    qemu = Process.Start(program, ["-S", "-display", "none", "-qmp", $"tcp:127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}", .. arguments]);
}
catch (Win32Exception exception)
{
    Console.WriteLine(exception.Message);
    return 1;
}

using (qemu)
{
    using var ended = new CancellationTokenSource();
    qemu.Exited += (_, _) => ended.Cancel();
    qemu.EnableRaisingEvents = true;
    try
    {
        var socket = await listener.AcceptSocketAsync(ended.Token);
        await using var client = await QmpClient.ConnectAsync(new NetworkStream(socket, ownsSocket: true));
        Console.WriteLine($"QEMU {client.Greeting.Version}, the machine is {(await client.QueryStatusAsync()).Status}");

        await client.ContAsync();
        await Task.Delay(TimeSpan.FromSeconds(3)); // The firmware needs a moment until there is something to see
        var picture = Path.GetFullPath("HelloQmp.png");
        await client.ScreendumpAsync(picture, QmpImageFormat.Png);
        Console.WriteLine($"The picture of the screen is {picture}");

        // The firmware restarts the machine then.
        await client.SendInputEventsAsync(QmpKeyMapper.CreateKeyCombo("ctrl", "alt", "delete"));

        // It begins with what has happened until now.
        await foreach (var item in client.ReadEventsAsync())
        {
            Print(item);
            if (item.Name == "RESET") break;
        }
        await client.QuitAsync();

        // The next loop goes on where the last one has stopped, and ends with the connection.
        await foreach (var item in client.ReadEventsAsync()) Print(item);
        await qemu.WaitForExitAsync();
        return 0;
    }
    catch (OperationCanceledException) when (ended.IsCancellationRequested)
    {
        Console.WriteLine($"QEMU has ended with {qemu.ExitCode}");
        return 1;
    }
    catch (QmpException exception)
    {
        Console.WriteLine(exception.Message);
        return 1;
    }
    finally
    {
        if (!qemu.HasExited) qemu.Kill();
    }
}

static void Print(QmpEvent item) => Console.WriteLine($"{item.Timestamp:HH:mm:ss.fff} {item.Name} {item.Data}");
