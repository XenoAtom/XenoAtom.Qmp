// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace XenoAtom.Qmp;

/// <summary>
/// The events that wait for their reader. When there are too many, or when they are too long together, the oldest ones are dropped, so an event that nobody reads never stops the answers.
/// </summary>
/// <param name="maxCount">How many events can wait.</param>
/// <param name="maxLength">How many bytes of messages can wait. One event always fits.</param>
internal sealed class EventQueue(int maxCount, int maxLength)
{
    private readonly Channel<(QmpEvent Event, int Length)> _channel = Channel.CreateUnbounded<(QmpEvent, int)>(new UnboundedChannelOptions { SingleWriter = true });
    private long _length;
    private long _droppedCount;
    private bool _hasReader;

    /// <summary>Gets how many events nobody has read in time.</summary>
    internal long DroppedCount => Interlocked.Read(ref _droppedCount);

    /// <summary>Adds an event. One thread at a time does it.</summary>
    /// <param name="item">The event.</param>
    /// <param name="length">The length of its message in bytes.</param>
    internal void Add(QmpEvent item, int length)
    {
        Interlocked.Add(ref _length, length);
        _channel.Writer.TryWrite((item, length));
        while ((_channel.Reader.Count > maxCount || Interlocked.Read(ref _length) > maxLength) && TryTake(out _)) Interlocked.Increment(ref _droppedCount);
    }

    /// <summary>Says that no event follows. The reader still gets those that wait.</summary>
    /// <param name="error">What the reader gets at the end, or <see langword="null"/> for a normal end.</param>
    internal void Complete(Exception? error) => _channel.Writer.TryComplete(error);

    /// <summary>Reads until the end.</summary>
    internal async IAsyncEnumerable<QmpEvent> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _hasReader, true)) throw new InvalidOperationException("Another reader has the events. Only one can read them at a time.");
        try
        {
            while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (TryTake(out var item))
                {
                    yield return item;
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
        }
        finally
        {
            Volatile.Write(ref _hasReader, false);
        }
    }

    private bool TryTake([MaybeNullWhen(false)] out QmpEvent item)
    {
        var isTaken = _channel.Reader.TryRead(out var first);
        Interlocked.Add(ref _length, -first.Length);
        item = first.Event;
        return isTaken;
    }
}
