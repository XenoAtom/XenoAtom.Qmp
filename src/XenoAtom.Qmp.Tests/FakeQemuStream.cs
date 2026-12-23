// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace XenoAtom.Qmp.Tests;

/// <summary>
/// The connection to a QEMU that does only what the test says, moment by moment: when it answers, when a write ends, and how the connection breaks.
/// It answers <c>qmp_capabilities</c> by itself.
/// </summary>
internal sealed class FakeQemuStream : Stream
{
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<string> _commands = Channel.CreateUnbounded<string>();
    private readonly TaskCompletionSource _disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ReadOnlyMemory<byte> _rest;

    public FakeQemuStream() => Send("""{"QMP":{"version":{"qemu":{"major":11,"minor":2,"micro":0},"package":"fake"},"capabilities":[]}}""");

    /// <summary>What a write does after the one of <c>qmp_capabilities</c>. By default it ends at once.</summary>
    public Func<CancellationToken, Task>? Writing { get; set; }

    /// <summary>What happens when the stream is disposed.</summary>
    public Func<Task>? Disposing { get; set; }

    /// <summary>Ends when the stream is disposed.</summary>
    public Task Disposed => _disposing.Task;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>Sends a line to the client.</summary>
    public void Send(string line) => Send(Encoding.UTF8.GetBytes(line + "\r\n"));

    /// <summary>Sends bytes to the client.</summary>
    public void Send(byte[] bytes) => _incoming.Writer.TryWrite(bytes);

    /// <summary>Answers a command.</summary>
    public void Answer(string id, string result = "{}") => Send($$"""{"return": {{result}}, "id": "{{id}}"}""");

    /// <summary>Ends what the client reads: normally, or with an error.</summary>
    public void EndReading(Exception? error = null) => _incoming.Writer.TryComplete(error);

    /// <summary>Waits for the next command that was written completely, and gets its number.</summary>
    public async Task<string> ReadCommandAsync(string expected)
    {
        using var document = JsonDocument.Parse(await _commands.Reader.ReadAsync().AsTask().WaitAsync(TestTime.Limit));
        Assert.AreEqual(expected, document.RootElement.GetProperty("execute").GetString());
        return document.RootElement.GetProperty("id").GetString()!;
    }

    /// <summary>Gets whether a command waits that <see cref="ReadCommandAsync"/> has not read.</summary>
    public bool HasCommand => _commands.Reader.Count > 0;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_rest.IsEmpty)
        {
            byte[]? next;
            while (!_incoming.Reader.TryRead(out next))
            {
                if (!await _incoming.Reader.WaitToReadAsync(cancellationToken)) return 0;
            }
            _rest = next;
        }
        var count = Math.Min(buffer.Length, _rest.Length);
        _rest[..count].CopyTo(buffer);
        _rest = _rest[count..];
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var line = Encoding.UTF8.GetString(buffer.Span);
        using var document = JsonDocument.Parse(line);
        if (document.RootElement.GetProperty("execute").GetString() == "qmp_capabilities")
        {
            Answer(document.RootElement.GetProperty("id").GetString()!);
            return;
        }
        if (Writing is { } writing) await writing(cancellationToken);
        _commands.Writer.TryWrite(line);
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override void Flush() => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        _disposing.TrySetResult();
        if (Disposing is { } disposing) await disposing();
    }
}

internal static class TestTime
{
    /// <summary>Longer than anything takes, also on a busy PC. Only a test that fails waits for it.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
}
