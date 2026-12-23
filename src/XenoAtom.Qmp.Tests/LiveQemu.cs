// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace XenoAtom.Qmp.Tests;

/// <summary>A real QEMU with a machine that has a screen, a keyboard and a tablet, but no disk. It ends with the test.</summary>
internal sealed class LiveQemu : IAsyncDisposable
{
    private static readonly Lazy<(string? Path, string[] Objects)> s_program = new(FindProgram);

    private readonly Process _process;
    private readonly Task<string> _errors;

    private LiveQemu(string folder, Process process)
    {
        Folder = folder;
        _process = process;
        _errors = process.StandardError.ReadToEndAsync();
        process.OutputDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
    }

    /// <summary>Gets a folder that only this QEMU uses.</summary>
    public string Folder { get; }

    /// <summary>Starts QEMU, which connects to the test by itself. So there is no port that somebody else could take, and no moment at which nobody listens yet.</summary>
    public static async Task<(LiveQemu Qemu, QmpClient Client)> ConnectAsync(QmpClientOptions? options = null)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        var qemu = Start(CreateFolder(), $"socket,id=qmp0,host=127.0.0.1,port={((IPEndPoint)listener.LocalEndpoint).Port}");
        try
        {
            var socket = await qemu.WaitAsync(listener.AcceptSocketAsync());
            return (qemu, await QmpClient.ConnectAsync(new NetworkStream(socket, ownsSocket: true), options));
        }
        catch
        {
            await qemu.DisposeAsync();
            throw;
        }
    }

    /// <summary>Starts QEMU, which listens at a TCP port.</summary>
    public static async Task<(LiveQemu Qemu, int Port)> ListenTcpAsync()
    {
        while (true)
        {
            int port;
            using (var listener = new TcpListener(IPAddress.Loopback, 0))
            {
                listener.Start();
                port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }

            // Another program can take the port in this moment. QEMU ends then, before it reads its first command.
            var qemu = Start(CreateFolder(), $"socket,id=qmp0,host=127.0.0.1,port={port},server=on,wait=off");
            try
            {
                await using var client = await qemu.ConnectWhenReadyAsync(() => QmpClient.ConnectTcpAsync("127.0.0.1", port));
                await client.QueryStatusAsync();
                return (qemu, port);
            }
            catch (InvalidOperationException exception) when (exception.Message.Contains("find an available port", StringComparison.Ordinal) || exception.Message.Contains("bind socket", StringComparison.Ordinal))
            {
                await qemu.DisposeAsync();
            }
            catch
            {
                await qemu.DisposeAsync();
                throw;
            }
        }
    }

    /// <summary>Starts QEMU, which listens at a Unix domain socket.</summary>
    public static (LiveQemu Qemu, string Path) ListenUnix()
    {
        var folder = CreateFolder();
        var path = Path.Combine(folder, "qmp.sock");
        return (Start(folder, $"socket,id=qmp0,path={path},server=on,wait=off"), path);
    }

    /// <summary>Starts QEMU, which listens at a named pipe of Windows.</summary>
    public static (LiveQemu Qemu, string Name) ListenPipe()
    {
        var folder = CreateFolder();
        var name = Path.GetFileName(folder);
        return (Start(folder, $"pipe,id=qmp0,path={name}"), name);
    }

    /// <summary>Connects as soon as QEMU listens.</summary>
    public async Task<QmpClient> ConnectWhenReadyAsync(Func<Task<QmpClient>> connect)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return await WaitAsync(connect());
            }
            catch (QmpConnectionException) when (clock.Elapsed < TestTime.Limit)
            {
                await Task.Delay(10); // Only so that it does not ask without a pause
            }
        }
    }

    /// <summary>Waits until the process has ended by itself.</summary>
    /// <returns>Its exit code, and what it has written about errors.</returns>
    public async Task<(int ExitCode, string Errors)> WaitForExitAsync()
    {
        await _process.WaitForExitAsync().WaitAsync(TestTime.Limit);
        return (_process.ExitCode, await _errors.WaitAsync(TestTime.Limit));
    }

    /// <summary>Ends the process at once.</summary>
    public void Kill() => _process.Kill();

    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.Kill();
        }
        catch (InvalidOperationException)
        {
            // It has ended already.
        }
        await _process.WaitForExitAsync().WaitAsync(TestTime.Limit);
        _process.Dispose();
        for (var clock = Stopwatch.StartNew(); Directory.Exists(Folder);)
        {
            try
            {
                Directory.Delete(Folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && clock.Elapsed < TestTime.Limit)
            {
                await Task.Delay(10); // Windows can tell the end of a process a moment before its files are free.
            }
        }
    }

    /// <summary>Waits for something that does not come when QEMU has ended.</summary>
    private async Task<T> WaitAsync<T>(Task<T> task)
    {
        var exit = _process.WaitForExitAsync();
        if (await Task.WhenAny(task, exit).WaitAsync(TestTime.Limit) == task) return await task;
        _ = task.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        throw new InvalidOperationException($"QEMU has ended with {_process.ExitCode}: {await _errors}");
    }

    private static string CreateFolder() => Directory.CreateTempSubdirectory("qmp-").FullName;

    private static LiveQemu Start(string folder, string connection)
    {
        var (path, objects) = s_program.Value;
        if (path is null)
        {
            Directory.Delete(folder);
            const string missing = "There is no qemu-system-x86_64 on this computer.";
            if (Environment.GetEnvironmentVariable("QMP_LIVE_TESTS") == "1") Assert.Fail(missing);
            Assert.Inconclusive(missing);
        }

        // Without acceleration, so that it is the same everywhere.
        string[] arguments =
        [
            "-M", "q35", "-accel", "tcg", "-m", "64", "-display", "none", "-nodefaults", "-no-user-config", "-device", "VGA", "-device", "virtio-tablet-pci", "-chardev", connection,
            // Since QEMU 11.2, "-mon" writes a warning.
            .. objects.Contains("monitor-qmp") ? (string[])["-object", "monitor-qmp,id=monitor0,chardev=qmp0"] : ["-mon", "chardev=qmp0,mode=control"],
        ];
        return new LiveQemu(folder, Process.Start(new ProcessStartInfo(path, arguments) { WorkingDirectory = folder, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true })!);
    }

    private static (string? Path, string[] Objects) FindProgram()
    {
        var name = OperatingSystem.IsWindows() ? "qemu-system-x86_64.exe" : "qemu-system-x86_64";
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (OperatingSystem.IsWindows()) folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "qemu"));
        if (folders.Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists) is not { } path) return (null, []);

        using var process = Process.Start(new ProcessStartInfo(path, ["-object", "help"]) { RedirectStandardOutput = true, CreateNoWindow = true })!;
        return (path, process.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries));
    }
}
