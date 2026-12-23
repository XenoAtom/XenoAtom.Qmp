// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XenoAtom.Qmp.Tests;

[TestClass]
public sealed class QmpClientTests
{
    [TestMethod]
    public async Task Connect_GreetingNegotiation_AndHighLevelCommands()
    {
        var receivedCommands = new ConcurrentQueue<string>();

        await using var server = new MockQmpServer(async (conn, cmd, id, args, ct) =>
        {
            receivedCommands.Enqueue(cmd);
            switch (cmd)
            {
                case "query-status":
                    await conn.SendReturnAsync(id, """{"running": true, "status": "running"}""", ct);
                    break;
                case "query-commands":
                    await conn.SendReturnAsync(id, """[{"name": "query-status"}, {"name": "quit"}]""", ct);
                    break;
                case "query-qmp-schema":
                    await conn.SendReturnAsync(id, """[{"name": "query-status", "meta-type": "command"}]""", ct);
                    break;
                case "screendump":
                    Assert.IsTrue(args.HasValue);
                    Assert.AreEqual("/tmp/test.png", args.Value.GetProperty("filename").GetString());
                    Assert.AreEqual("png", args.Value.GetProperty("format").GetString());
                    Assert.AreEqual("gpu0", args.Value.GetProperty("device").GetString());
                    Assert.AreEqual(0, args.Value.GetProperty("head").GetInt32());
                    await conn.SendReturnAsync(id, "{}", ct);
                    break;
                case "custom-echo":
                    Assert.IsTrue(args.HasValue);
                    await conn.SendReturnAsync(id, args.Value.GetRawText(), ct);
                    break;
                default:
                    await conn.SendReturnAsync(id, "{}", ct);
                    break;
            }
        });

        await using var client = await QmpClient.ConnectAsync(server.EndPoint);
        Assert.IsTrue(server.CapabilitiesNegotiated);
        Assert.IsTrue(client.IsConnected);
        Assert.AreEqual(11, client.Greeting.Version.Major);
        Assert.AreEqual("mock-qemu", client.Greeting.Package);
        CollectionAssert.Contains(client.Greeting.Capabilities.ToList(), "oob");

        QmpVmStatus status = await client.QueryStatusAsync();
        Assert.IsTrue(status.Running);
        Assert.AreEqual("running", status.Status);

        IReadOnlyList<string> commands = await client.QueryCommandsAsync();
        Assert.AreSequenceEqual(["query-status", "quit"], commands);

        JsonElement schema = await client.QueryQmpSchemaAsync();
        Assert.AreEqual(JsonValueKind.Array, schema.ValueKind);
        Assert.AreEqual(1, schema.GetArrayLength());

        await client.SystemResetAsync();
        await client.SystemPowerdownAsync();
        await client.StopAsync();
        await client.ContAsync();
        await client.ScreendumpAsync("/tmp/test.png", QmpImageFormat.Png, device: "gpu0", head: 0);

        using var customArgsDoc = JsonDocument.Parse("""{"hello":"world","n":42}""");
        foreach (JsonElement echo in new[]
        {
            await client.ExecuteAsync("custom-echo", customArgsDoc.RootElement),
            await client.ExecuteAsync("custom-echo", new JsonObject { ["hello"] = "world", ["n"] = 42 }),
        })
        {
            Assert.AreEqual("world", echo.GetProperty("hello").GetString());
            Assert.AreEqual(42, echo.GetProperty("n").GetInt32());
        }

        await client.QuitAsync();
    }

    [TestMethod]
    public async Task CommandError_ThrowsQmpCommandException()
    {
        await using var server = new MockQmpServer(async (conn, cmd, id, _, ct) =>
        {
            await conn.SendErrorAsync(id, "CommandNotFound", $"The command {cmd} has not been found", ct);
        });

        await using var client = await QmpClient.ConnectAsync(server.EndPoint);

        var ex = await Assert.ThrowsExactlyAsync<QmpCommandException>(() => client.ExecuteAsync("does-not-exist"));
        Assert.AreEqual("CommandNotFound", ex.ErrorClass);
        Assert.AreEqual("does-not-exist", ex.CommandName);
        StringAssert.Contains(ex.ErrorDescription, "does-not-exist");
        Assert.IsTrue(client.IsConnected);
    }

    [TestMethod]
    public async Task InterleavedEvents_AndOutOfOrderCorrelatedResponses()
    {
        var firstCommandSeen = new TaskCompletionSource<(MockQmpConnection Conn, string Id)>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockQmpServer(async (conn, cmd, id, _, ct) =>
        {
            if (cmd == "slow-first")
            {
                await conn.SendEventAsync("STOP", null, ct);
                firstCommandSeen.TrySetResult((conn, id!));
                // Defer response until second command finishes to test out-of-order ID correlation.
                return;
            }

            if (cmd == "fast-second")
            {
                await conn.SendEventAsync("RESET", """{"guest": true}""", ct);
                await conn.SendReturnAsync(id, """{"which": "second"}""", ct);

                var (firstConn, firstId) = await firstCommandSeen.Task.WaitAsync(ct);
                await firstConn.SendReturnAsync(firstId, """{"which": "first"}""", ct);
            }
        });

        await using var client = await QmpClient.ConnectAsync(server.EndPoint);

        Task<JsonElement> firstTask = client.ExecuteAsync("slow-first");
        await firstCommandSeen.Task.WaitAsync(TestTime.Limit);
        Task<JsonElement> secondTask = client.ExecuteAsync("fast-second");

        JsonElement secondResult = await secondTask;
        JsonElement firstResult = await firstTask;

        Assert.AreEqual("second", secondResult.GetProperty("which").GetString());
        Assert.AreEqual("first", firstResult.GetProperty("which").GetString());

        // Read both interleaved events from the async event stream.
        var streamedEvents = new List<QmpEvent>();
        using var cts = new CancellationTokenSource(TestTime.Limit);
        await foreach (QmpEvent evt in client.ReadEventsAsync(cts.Token))
        {
            streamedEvents.Add(evt);
            if (streamedEvents.Count == 2)
            {
                break;
            }
        }

        Assert.AreEqual("STOP", streamedEvents[0].Name);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1700000000).AddMicroseconds(123456), streamedEvents[0].Timestamp);
        Assert.AreEqual("RESET", streamedEvents[1].Name);
        Assert.IsTrue(streamedEvents[1].Data.HasValue);
        Assert.IsTrue(streamedEvents[1].Data!.Value.GetProperty("guest").GetBoolean());
    }

    [TestMethod]
    public async Task FragmentedTcpReads_ThreeBytesAtATime_AndCoalescedMultiMessageChunks()
    {
        await using var server = new MockQmpServer(
            async (conn, cmd, id, _, ct) =>
            {
                if (cmd == "coalesced")
                {
                    // Send two events and the response in a single write buffer (coalesced TCP chunk).
                    string combined =
                        """{"event": "RTC_CHANGE", "timestamp": {"seconds": 1, "microseconds": 2}}""" + "\n" +
                        """{"event": "RESUME", "timestamp": {"seconds": 1, "microseconds": 3}}""" + "\r\n" +
                        $"{{\"id\": {JsonSerializer.Serialize(id)}, \"return\": {{\"ok\": true}}}}\r\n";
                    await conn.SendRawBytesAsync(Encoding.UTF8.GetBytes(combined), ct);
                }
            },
            writeChunkSize: 3); // Trickle every server message 3 bytes at a time!

        await using var client = await QmpClient.ConnectAsync(server.EndPoint);
        JsonElement result = await client.ExecuteAsync("coalesced");
        Assert.IsTrue(result.GetProperty("ok").GetBoolean());

        var events = new List<string>();
        using var cts = new CancellationTokenSource(TestTime.Limit);
        await foreach (QmpEvent evt in client.ReadEventsAsync(cts.Token))
        {
            events.Add(evt.Name);
            if (events.Count == 2)
            {
                break;
            }
        }

        CollectionAssert.AreEqual(new[] { "RTC_CHANGE", "RESUME" }, events);
    }

    [TestMethod]
    public async Task OversizedFrame_IsRejectedWithProtocolException()
    {
        await using var server = new MockQmpServer(async (conn, _, id, _, ct) =>
        {
            string oversized = new string('x', 4096);
            await conn.SendReturnAsync(id, $"{{\"blob\": \"{oversized}\"}}", ct);
        });

        var options = new QmpClientOptions { MaxMessageBytes = 1024 };
        await using var client = await QmpClient.ConnectAsync(server.EndPoint, options);

        var ex = await Assert.ThrowsExactlyAsync<QmpProtocolException>(() => client.ExecuteAsync("huge"));
        StringAssert.Contains(ex.Message, "1024 bytes");
        Assert.IsFalse(client.IsConnected);
    }

    [TestMethod]
    public async Task TimeoutAndCancellation_CleanlyAbortPendingCommand()
    {
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockQmpServer(async (conn, cmd, id, _, ct) =>
        {
            if (cmd == "hang")
            {
                await unblock.Task.WaitAsync(ct);
                await conn.SendReturnAsync(id, "{}", ct);
            }
            else if (cmd == "ping")
            {
                await conn.SendReturnAsync(id, """{"pong": true}""", ct);
            }
        });

        var options = new QmpClientOptions { DefaultCommandTimeout = TimeSpan.FromMilliseconds(200) };
        await using var client = await QmpClient.ConnectAsync(server.EndPoint, options);

        await Assert.ThrowsExactlyAsync<TimeoutException>(() => client.ExecuteAsync("hang"));

        // Without a timeout of its own, so that only the caller can end this one, also on a busy computer.
        using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => client.ExecuteAsync("hang", null, Timeout.InfiniteTimeSpan, callerCts.Token));

        // Client must still be connected and functional after timeouts/cancellations.
        unblock.TrySetResult();
        JsonElement pong = await client.ExecuteAsync("ping", null, TestTime.Limit);
        Assert.IsTrue(pong.GetProperty("pong").GetBoolean());
    }

    [TestMethod]
    public async Task CleanDisconnect_FailsInFlightCommandAndCompletesEvents()
    {
        await using var server = new MockQmpServer((conn, cmd, _, _, _) =>
        {
            if (cmd == "drop")
            {
                conn.CloseAbruptly();
            }

            return Task.CompletedTask;
        });

        await using var client = await QmpClient.ConnectAsync(server.EndPoint);

        await Assert.ThrowsExactlyAsync<QmpConnectionException>(() => client.ExecuteAsync("drop"));
        Assert.IsFalse(client.IsConnected);

        // Event stream completes cleanly without hanging.
        int count = 0;
        using var cts = new CancellationTokenSource(TestTime.Limit);
        await foreach (QmpEvent _ in client.ReadEventsAsync(cts.Token))
        {
            count++;
        }

        Assert.AreEqual(0, count);
    }

    [TestMethod]
    public async Task ConnectUnixAsync_WorksOverUnixDomainSocket()
    {
        string sockPath = Path.Combine(Path.GetTempPath(), $"qmp-test-{Guid.NewGuid():N}.sock");
        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(sockPath));
            listener.Listen(1);

            Task serverTask = Task.Run(async () =>
            {
                using Socket accepted = await listener.AcceptAsync();
                await using var stream = new NetworkStream(accepted, ownsSocket: false);
                var conn = new MockQmpConnection(stream, writeChunkSize: 0);
                await conn.SendRawLineAsync("""{"QMP": {"version": {"qemu": {"micro": 1, "minor": 2, "major": 9}, "package": "unix-mock"}, "capabilities": []}}""", CancellationToken.None);

                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                string? line1 = await reader.ReadLineAsync();
                Assert.IsNotNull(line1);
                using (var doc = JsonDocument.Parse(line1))
                {
                    await conn.SendReturnAsync(doc.RootElement.GetProperty("id").GetString(), "{}", CancellationToken.None);
                }

                string? line2 = await reader.ReadLineAsync();
                Assert.IsNotNull(line2);
                using (var doc = JsonDocument.Parse(line2))
                {
                    await conn.SendReturnAsync(doc.RootElement.GetProperty("id").GetString(), """{"running": false, "status": "paused"}""", CancellationToken.None);
                }

                // Wait for the client to finish reading and close its end so Windows AF_UNIX doesn't reset the unread response.
                accepted.Shutdown(SocketShutdown.Send);
                _ = await reader.ReadLineAsync();
            });

            await using (var client = await QmpClient.ConnectUnixAsync(sockPath))
            {
                Assert.AreEqual(9, client.Greeting.Version.Major);
                QmpVmStatus status = await client.QueryStatusAsync();
                Assert.IsFalse(status.Running);
                Assert.AreEqual("paused", status.Status);
            }

            await serverTask.WaitAsync(TestTime.Limit);
        }
        finally
        {
            if (File.Exists(sockPath))
            {
                File.Delete(sockPath);
            }
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_ReturnsValidResponse_WhenPeerClosesImmediatelyAfterReply()
    {
        // Regression test: when a peer (such as QEMU handling 'quit') sends a valid reply and
        // immediately sends EOF, ExecuteAsync must deliver the reply instead of racing with
        // lifetime cancellation on transport EOF.
        for (int iteration = 0; iteration < 25; iteration++)
        {
            await using var server = new MockQmpServer(async (conn, cmd, id, _, ct) =>
            {
                await conn.SendReturnAsync(id, """{"running": false, "status": "shutdown"}""", ct);
                // Immediately half-close the server send direction after flushing the response line.
                conn.Stream.Socket.Shutdown(SocketShutdown.Send);
            });

            await using var client = await QmpClient.ConnectAsync(server.EndPoint);
            QmpVmStatus status = await client.QueryStatusAsync();
            Assert.IsFalse(status.Running);
            Assert.AreEqual("shutdown", status.Status);
        }
    }
}
