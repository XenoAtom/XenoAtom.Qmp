// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Threading.Channels;

namespace XenoAtom.Qmp;

/// <summary>
/// Configuration options for <see cref="QmpClient"/>.
/// </summary>
public sealed class QmpClientOptions
{
    /// <summary>
    /// Minimum allowed value for <see cref="MaxMessageBytes"/>.
    /// </summary>
    public const int MinMessageBytes = 1024;

    /// <summary>
    /// Default maximum size of a single newline-delimited QMP JSON frame (4 MiB).
    /// </summary>
    public const int DefaultMaxMessageBytes = 4 * 1024 * 1024;

    private int _maxMessageBytes = DefaultMaxMessageBytes;
    private int _eventQueueCapacity = 256;
    private TimeSpan _defaultCommandTimeout = TimeSpan.FromSeconds(30);
    private TimeSpan _handshakeTimeout = TimeSpan.FromSeconds(15);
    private BoundedChannelFullMode _eventQueueFullMode = BoundedChannelFullMode.DropOldest;

    /// <summary>
    /// Gets or sets the maximum size in bytes of a single QMP JSON message line.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when the value is outside <c>[MinMessageBytes, int.MaxValue - 2]</c>.</exception>
    public int MaxMessageBytes
    {
        get => _maxMessageBytes;
        set
        {
            if (value < MinMessageBytes || value > int.MaxValue - 2)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, $"MaxMessageBytes must be at least {MinMessageBytes}.");
            }

            _maxMessageBytes = value;
        }
    }

    /// <summary>
    /// Gets or sets the bounded capacity of the asynchronous QMP event queue.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when set to a value less than 1.</exception>
    public int EventQueueCapacity
    {
        get => _eventQueueCapacity;
        set
        {
            if (value < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "EventQueueCapacity must be at least 1.");
            }

            _eventQueueCapacity = value;
        }
    }

    /// <summary>
    /// Gets or sets the behavior when the bounded QMP event queue is full.
    /// Defaults to <see cref="BoundedChannelFullMode.DropOldest"/> so slow consumers never stall the protocol reader.
    /// Blocking mode is not supported because events and command responses share the same reader.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown for blocking or undefined modes.</exception>
    public BoundedChannelFullMode EventQueueFullMode
    {
        get => _eventQueueFullMode;
        set
        {
            if (value is not (BoundedChannelFullMode.DropOldest or BoundedChannelFullMode.DropNewest or BoundedChannelFullMode.DropWrite))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The event queue must use a non-blocking drop mode.");
            }

            _eventQueueFullMode = value;
        }
    }

    /// <summary>
    /// Gets or sets the default timeout applied to QMP commands. Use <see cref="Timeout.InfiniteTimeSpan"/> to disable.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown unless the duration is <see cref="Timeout.InfiniteTimeSpan"/> or a positive value supported by the system timer.</exception>
    public TimeSpan DefaultCommandTimeout
    {
        get => _defaultCommandTimeout;
        set
        {
            if (value != Timeout.InfiniteTimeSpan && (value <= TimeSpan.Zero || value.TotalMilliseconds > uint.MaxValue - 1))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "DefaultCommandTimeout must be positive or Timeout.InfiniteTimeSpan.");
            }

            _defaultCommandTimeout = value;
        }
    }

    /// <summary>
    /// Gets or sets the timeout applied to the initial QMP greeting and <c>qmp_capabilities</c> negotiation.
    /// Use <see cref="Timeout.InfiniteTimeSpan"/> to disable.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Thrown unless the duration is <see cref="Timeout.InfiniteTimeSpan"/> or a positive value supported by the system timer.</exception>
    public TimeSpan HandshakeTimeout
    {
        get => _handshakeTimeout;
        set
        {
            if (value != Timeout.InfiniteTimeSpan && (value <= TimeSpan.Zero || value.TotalMilliseconds > uint.MaxValue - 1))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "HandshakeTimeout must be positive or Timeout.InfiniteTimeSpan.");
            }

            _handshakeTimeout = value;
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether to request the <c>oob</c> capability during <c>qmp_capabilities</c> negotiation
    /// when advertised by the server.
    /// </summary>
    public bool EnableOutOfBand { get; set; }

    internal QmpClientOptions Clone() => new()
    {
        MaxMessageBytes = MaxMessageBytes,
        EventQueueCapacity = EventQueueCapacity,
        EventQueueFullMode = EventQueueFullMode,
        DefaultCommandTimeout = DefaultCommandTimeout,
        HandshakeTimeout = HandshakeTimeout,
        EnableOutOfBand = EnableOutOfBand,
    };
}
