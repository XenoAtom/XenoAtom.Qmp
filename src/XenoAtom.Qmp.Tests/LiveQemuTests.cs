// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace XenoAtom.Qmp.Tests;

[TestClass]
public sealed class LiveQemuTests
{
    [TestMethod]
    public async Task LiveQemu_ConnectQueryStatusCommandsSchemaAndQuit()
    {
        string? qemuBinary = FindQemuBinary();
        if (qemuBinary is null)
        {
            Assert.Inconclusive("qemu-system-x86_64 not found on this machine; skipping live QEMU smoke test.");
            return;
        }

        int qmpPort = AllocateLoopbackPort();
        var psi = new ProcessStartInfo
        {
            FileName = qemuBinary,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };

        psi.ArgumentList.Add("-M");
        psi.ArgumentList.Add("none");
        psi.ArgumentList.Add("-display");
        psi.ArgumentList.Add("none");
        psi.ArgumentList.Add("-nodefaults");
        psi.ArgumentList.Add("-no-user-config");
        psi.ArgumentList.Add("-chardev");
        psi.ArgumentList.Add($"socket,id=qmp0,host=127.0.0.1,port={qmpPort},server=on,wait=off");
        if (SupportsMonitorQmpObject(qemuBinary))
        {
            psi.ArgumentList.Add("-object");
            psi.ArgumentList.Add("monitor-qmp,id=qmp-mon0,chardev=qmp0");
        }
        else
        {
            psi.ArgumentList.Add("-mon");
            psi.ArgumentList.Add("chardev=qmp0,mode=control");
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start QEMU process.");
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await using QmpClient client = await ConnectWithRetryAsync(qmpPort, process, TimeSpan.FromSeconds(15));

            Assert.IsTrue(client.IsConnected);
            Assert.IsGreaterThan(0, client.Greeting.Version.Major);

            QmpVmStatus status = await client.QueryStatusAsync();
            Assert.IsFalse(string.IsNullOrWhiteSpace(status.Status));

            IReadOnlyList<QmpCommandInfo> commands = await client.QueryCommandsAsync();
            var commandNames = commands.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            Assert.IsTrue(commandNames.Contains("query-status"), "Expected 'query-status' in QMP commands.");
            Assert.IsTrue(commandNames.Contains("quit"), "Expected 'quit' in QMP commands.");
            Assert.IsTrue(commandNames.Contains("screendump"), "Expected 'screendump' in QMP commands.");
            Assert.IsTrue(commandNames.Contains("input-send-event"), "Expected 'input-send-event' in QMP commands.");

            JsonElement schema = await client.QueryQmpSchemaAsync();
            Assert.AreEqual(JsonValueKind.Array, schema.ValueKind);
            Assert.IsGreaterThan(0, schema.GetArrayLength());
            // QEMU may anonymize QAPI type names in the introspection schema.
            JsonElement keyCodeSchema = schema.EnumerateArray().Single(type =>
                type.GetProperty("meta-type").GetString() == "enum" &&
                type.GetProperty("members").EnumerateArray().Any(member => member.GetProperty("name").GetString() == "grave_accent"));
            var supportedKeys = keyCodeSchema.GetProperty("members").EnumerateArray()
                .Select(member => member.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
            for (char c = ' '; c <= '~'; c++)
            {
                Assert.IsTrue(QmpKeyMapper.TryMapAsciiChar(c, out string qcode, out _));
                Assert.IsTrue(supportedKeys.Contains(qcode), $"Unsupported QKeyCode mapping for '{c}': {qcode}");
            }

            await client.QuitAsync();

            using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await process.WaitForExitAsync(exitCts.Token);
            Assert.AreEqual(0, process.ExitCode);
            string stderr = await stderrTask;
            Assert.IsFalse(stderr.Contains("'-mon' is deprecated", StringComparison.OrdinalIgnoreCase),
                $"Unexpected QEMU -mon deprecation warning on stderr: {stderr}");
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }
            }
        }
    }

    private static bool SupportsMonitorQmpObject(string qemuBinary)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = qemuBinary,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-object");
            psi.ArgumentList.Add("help");
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            string combined = outTask.GetAwaiter().GetResult() + "\n" + errTask.GetAwaiter().GetResult();
            return combined.Split('\n').Any(line => string.Equals(line.Trim(), "monitor-qmp", StringComparison.Ordinal));
        }
        catch
        {
            return false;
        }
    }

    private static async Task<QmpClient> ConnectWithRetryAsync(int port, Process process, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        Exception? lastError = null;
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                string stderr = await process.StandardError.ReadToEndAsync();
                Assert.Fail($"QEMU exited prematurely with code {process.ExitCode}: {stderr}");
            }

            try
            {
                return await QmpClient.ConnectTcpAsync("127.0.0.1", port);
            }
            catch (SocketException ex)
            {
                lastError = ex;
                await Task.Delay(50);
            }
            catch (IOException ex)
            {
                lastError = ex;
                await Task.Delay(50);
            }
        }

        throw new TimeoutException($"Timed out connecting to live QEMU QMP port {port}.", lastError);
    }

    private static string? FindQemuBinary()
    {
        string exeName = OperatingSystem.IsWindows() ? "qemu-system-x86_64.exe" : "qemu-system-x86_64";
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            const string defaultPath = @"C:\Program Files\qemu\qemu-system-x86_64.exe";
            if (File.Exists(defaultPath))
            {
                return defaultPath;
            }
        }

        return null;
    }

    private static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
