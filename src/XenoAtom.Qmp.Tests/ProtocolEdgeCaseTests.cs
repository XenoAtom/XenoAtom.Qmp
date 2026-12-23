// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Qmp.Tests;

[TestClass]
public sealed class ProtocolEdgeCaseTests
{
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(8192)]
    public async Task LineReader_ExactLimitCrLfGrowthAndCompaction(int chunkSize)
    {
        string payload = new('x', 16384);
        using var stream = new ChunkedStream(Encoding.UTF8.GetBytes("a\n" + payload + "\r\nb\n"), chunkSize);
        var reader = new BoundedLineReader(stream, payload.Length);
        Assert.AreEqual("a", Encoding.UTF8.GetString((await reader.ReadLineAsync(default))!.Value.Span));
        Assert.AreEqual(payload, Encoding.UTF8.GetString((await reader.ReadLineAsync(default))!.Value.Span));
        Assert.AreEqual("b", Encoding.UTF8.GetString((await reader.ReadLineAsync(default))!.Value.Span));
        Assert.IsNull(await reader.ReadLineAsync(default));
    }

    [TestMethod]
    public async Task LineReader_RejectsOversizeAndUnterminatedFrames()
    {
        foreach (string text in new[] { "xxxx\n", "xxxx\r\n" }) await Assert.ThrowsExactlyAsync<QmpProtocolException>(() => ReadAsync(text), text);
        foreach (string text in new[] { "xxx\r", " ", "xx" }) await Assert.ThrowsExactlyAsync<QmpConnectionException>(() => ReadAsync(text), text);

        static async Task ReadAsync(string text)
        {
            using var stream = new ChunkedStream(Encoding.UTF8.GetBytes(text), 1);
            await new BoundedLineReader(stream, 3).ReadLineAsync(default);
        }
    }

    [TestMethod]
    public void Options_RejectOverflowingBounds()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpClientOptions { MaxMessageBytes = int.MaxValue });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpClientOptions { DefaultCommandTimeout = TimeSpan.MaxValue });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpClientOptions { ConnectTimeout = TimeSpan.MaxValue });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpClientOptions { EventQueueCapacity = 0 });
    }

    [TestMethod]
    public async Task InvalidSerialization_DoesNotLeavePendingCommand()
    {
        await using var server = new MockQmpServer((conn, _, id, _, ct) => conn.SendReturnAsync(id, "{}", ct));
        await using var client = await QmpClient.ConnectAsync(server.EndPoint);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => client.SendInputEventsAsync(new QmpInputEvent[] { null! }));
        Assert.AreEqual(0, client.PendingCommandCount);
        await client.ExecuteAsync("ping");
        Assert.AreEqual(0, client.PendingCommandCount);
    }

    [TestMethod]
    public async Task MissingResponseId_IsNotAssignedToAnUnrelatedCommand()
    {
        await using var server = new MockQmpServer((conn, _, _, _, ct) => conn.SendReturnAsync(null, "{}", ct));
        await using var client = await QmpClient.ConnectAsync(server.EndPoint);
        await Assert.ThrowsExactlyAsync<QmpProtocolException>(() => client.ExecuteAsync("ping"));
    }

    [TestMethod]
    public async Task FullEventQueue_KeepsTheNewestEventAndDoesNotBlockCommands()
    {
        await using var server = new MockQmpServer(async (conn, _, id, _, ct) =>
        {
            for (int i = 0; i < 10; i++) await conn.SendEventAsync($"E{i}", null, ct);
            await conn.SendReturnAsync(id, "{}", ct);
        });
        await using var client = await QmpClient.ConnectAsync(server.EndPoint, new QmpClientOptions { EventQueueCapacity = 1 });
        await client.ExecuteAsync("ping").WaitAsync(TestTime.Limit);
        Assert.AreEqual(9, client.DroppedEventCount);
        using var cts = new CancellationTokenSource(TestTime.Limit);
        await using var events = client.ReadEventsAsync(cts.Token).GetAsyncEnumerator();
        Assert.IsTrue(await events.MoveNextAsync());
        Assert.AreEqual("E9", events.Current.Name);
    }

    [TestMethod]
    public async Task Dispose_FailsAllConcurrentInfiniteTimeoutCommands()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new MockQmpServer((_, _, _, _, _) =>
        {
            received.TrySetResult();
            return Task.CompletedTask;
        });
        var client = await QmpClient.ConnectAsync(server.EndPoint, new QmpClientOptions { DefaultCommandTimeout = Timeout.InfiniteTimeSpan });
        Task[] commands = Enumerable.Range(0, 100).Select(async _ =>
        {
            try { await client.ExecuteAsync("pending"); Assert.Fail("Command unexpectedly completed."); }
            catch (Exception ex) when (ex is ObjectDisposedException or QmpProtocolException) { }
        }).ToArray();
        await received.Task.WaitAsync(TestTime.Limit);
        await client.DisposeAsync().AsTask().WaitAsync(TestTime.Limit);
        await Task.WhenAll(commands).WaitAsync(TestTime.Limit);
        Assert.AreEqual(0, client.PendingCommandCount);
    }

    private sealed class ChunkedStream(byte[] data, int chunkSize) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(chunkSize, buffer.Length)], cancellationToken);
    }

    [TestMethod]
    [DataRow("""{"QMP":{"version":{"package":""},"capabilities":[]}}""")]
    [DataRow("""{"QMP":{"version":{"qemu":{"major":"11","minor":0,"micro":0},"package":""},"capabilities":[]}}""")]
    [DataRow("""{"QMP":{"version":{"qemu":{"major":-1,"minor":0,"micro":0},"package":""},"capabilities":[]}}""")]
    [DataRow("""{"QMP":{"version":{"qemu":{"major":11,"minor":0,"micro":0},"package":""},"capabilities":[42]}}""")]
    public async Task InvalidGreeting_ThrowsProtocolExceptionAndHonorsLeaveOpen(string greeting)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(greeting + "\r\n"));
        await Assert.ThrowsExactlyAsync<QmpProtocolException>(() => QmpClient.ConnectAsync(stream, leaveOpen: true));
        Assert.IsTrue(stream.CanRead);
    }

    [TestMethod]
    public async Task CapabilityRejectionAndConnectTimeout_AreReported()
    {
        await using var reject = new MockQmpServer(
            (conn, _, id, _, ct) => conn.SendErrorAsync(id, "GenericError", "rejected", ct),
            negotiateCapabilities: false);
        var error = await Assert.ThrowsExactlyAsync<QmpCommandException>(() => QmpClient.ConnectAsync(reject.EndPoint));
        Assert.AreEqual("qmp_capabilities", error.CommandName);
        await using var silent = new MockQmpServer((_, _, _, _, _) => Task.CompletedTask, negotiateCapabilities: false);
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => QmpClient.ConnectAsync(silent.EndPoint,
            new QmpClientOptions { ConnectTimeout = TimeSpan.FromMilliseconds(100) }));
        await using var noGreeting = new MockQmpServer((_, _, _, _, _) => Task.CompletedTask, greetingJson: "");
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => QmpClient.ConnectAsync(noGreeting.EndPoint,
            new QmpClientOptions { ConnectTimeout = TimeSpan.FromMilliseconds(100) }));
    }

    [TestMethod]
    public async Task DisposeDuringWrite_CancelsWriterAndWaitingWriterWithoutClosingBorrowedStream()
    {
        var isWriting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = new FakeQemuStream { Writing = token =>
        {
            isWriting.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        } };
        var client = await QmpClient.ConnectAsync(stream,
            new QmpClientOptions { DefaultCommandTimeout = Timeout.InfiniteTimeSpan }, leaveOpen: true);
        Task first = client.ExecuteAsync("first");
        await isWriting.Task.WaitAsync(TestTime.Limit);
        Task second = client.ExecuteAsync("second");
        await client.DisposeAsync().AsTask().WaitAsync(TestTime.Limit);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => first);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => second);
        Assert.AreEqual(0, client.PendingCommandCount);
        Assert.IsFalse(stream.Disposed.IsCompleted);
    }
}
