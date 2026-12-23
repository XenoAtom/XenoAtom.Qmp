// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.Json;
using System.Threading.Channels;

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
        foreach (string text in new[] { "xxxx\n", "xxxx\r\n", "xxx\r", " ", "xx" })
        {
            using var stream = new ChunkedStream(Encoding.UTF8.GetBytes(text), 1);
            var reader = new BoundedLineReader(stream, 3);
            await Assert.ThrowsExactlyAsync<QmpProtocolException>(async () => await reader.ReadLineAsync(default), text);
        }
    }

    [TestMethod]
    public void Options_RejectOverflowingBoundsAndBlockingEventQueue()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpClientOptions { MaxMessageBytes = int.MaxValue });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpClientOptions { DefaultCommandTimeout = TimeSpan.MaxValue });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpClientOptions { HandshakeTimeout = TimeSpan.MaxValue });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QmpClientOptions { EventQueueFullMode = BoundedChannelFullMode.Wait });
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
    public async Task FullEventQueueAndThrowingSubscriber_DoNotBlockCommandsOrOtherSubscribers()
    {
        await using var server = new MockQmpServer(async (conn, _, id, _, ct) =>
        {
            for (int i = 0; i < 10; i++) await conn.SendEventAsync("RESET", null, ct);
            await conn.SendReturnAsync(id, "{}", ct);
        });
        await using var client = await QmpClient.ConnectAsync(server.EndPoint, new QmpClientOptions { EventQueueCapacity = 1 });
        int seen = 0;
        client.EventReceived += _ => throw new InvalidOperationException("subscriber failure");
        client.EventReceived += _ => Interlocked.Increment(ref seen);
        await client.ExecuteAsync("ping").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(10, seen);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var events = client.ReadEventsAsync(cts.Token).GetAsyncEnumerator();
        Assert.IsTrue(await events.MoveNextAsync());
        Assert.AreEqual("RESET", events.Current.Event);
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
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Task.WhenAll(commands).WaitAsync(TimeSpan.FromSeconds(5));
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
    public async Task CapabilityRejectionAndHandshakeTimeout_AreReported()
    {
        await using var reject = new MockQmpServer(
            (conn, _, id, _, ct) => conn.SendErrorAsync(id, "GenericError", "rejected", ct),
            negotiateCapabilities: false);
        var error = await Assert.ThrowsExactlyAsync<QmpCommandException>(() => QmpClient.ConnectAsync(reject.EndPoint));
        Assert.AreEqual("qmp_capabilities", error.CommandName);
        await using var silent = new MockQmpServer((_, _, _, _, _) => Task.CompletedTask, negotiateCapabilities: false);
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => QmpClient.ConnectAsync(silent.EndPoint,
            new QmpClientOptions { HandshakeTimeout = TimeSpan.FromMilliseconds(100) }));
        await using var noGreeting = new MockQmpServer((_, _, _, _, _) => Task.CompletedTask, greetingJson: "");
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => QmpClient.ConnectAsync(noGreeting.EndPoint,
            new QmpClientOptions { HandshakeTimeout = TimeSpan.FromMilliseconds(100) }));
    }

    [TestMethod]
    public async Task TimeoutDuringWrite_DisconnectsAndRemovesPendingCommand()
    {
        using var stream = new BlockedWriteStream();
        await using var client = await QmpClient.ConnectAsync(stream,
            new QmpClientOptions { DefaultCommandTimeout = TimeSpan.FromMilliseconds(100) }, leaveOpen: true);
        await Assert.ThrowsExactlyAsync<TimeoutException>(() => client.ExecuteAsync("blocked"));
        Assert.IsFalse(client.IsConnected);
        Assert.AreEqual(0, client.PendingCommandCount);
    }

    [TestMethod]
    public async Task DisposeDuringWrite_CancelsWriterAndWaitingWriterWithoutClosingBorrowedStream()
    {
        using var stream = new BlockedWriteStream();
        var client = await QmpClient.ConnectAsync(stream,
            new QmpClientOptions { DefaultCommandTimeout = Timeout.InfiniteTimeSpan }, leaveOpen: true);
        Task first = client.ExecuteAsync("first");
        await stream.Writing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task second = client.ExecuteAsync("second");
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => first);
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => second);
        Assert.AreEqual(0, client.PendingCommandCount);
        Assert.IsTrue(stream.CanRead);
    }

    private sealed class BlockedWriteStream : MemoryStream
    {
        private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();
        private byte[]? _current;
        private int _offset;
        private int _writes;
        public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockedWriteStream()
        {
            _replies.Writer.TryWrite(Encoding.UTF8.GetBytes("""{"QMP":{"version":{"qemu":{"major":11,"minor":0,"micro":0},"package":""},"capabilities":[]}}""" + "\r\n"));
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_current is null)
            {
                _current = await _replies.Reader.ReadAsync(cancellationToken);
                _offset = 0;
            }
            int count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            if (_offset == _current.Length) _current = null;
            return count;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_writes == 1)
            {
                using var doc = JsonDocument.Parse(buffer);
                string id = doc.RootElement.GetProperty("id").GetString()!;
                _replies.Writer.TryWrite(Encoding.UTF8.GetBytes($"{{\"id\":\"{id}\",\"return\":{{}}}}\r\n"));
                return;
            }
            Writing.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }
}
