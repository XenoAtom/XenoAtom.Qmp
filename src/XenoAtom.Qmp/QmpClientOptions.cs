// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Qmp;

/// <summary>
/// The time limits and the sizes of a <see cref="QmpClient"/>. The client copies them when it connects, so a later change has no effect on it.
/// </summary>
public sealed class QmpClientOptions
{
    private int _maxMessageBytes = 4 * 1024 * 1024;
    private int _eventQueueCapacity = 256;
    private TimeSpan _connectTimeout = TimeSpan.FromSeconds(15);
    private TimeSpan _defaultCommandTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets how long it can take to connect, from the first packet until QEMU is ready for commands. The default is 15 seconds, and <see cref="Timeout.InfiniteTimeSpan"/> is no limit.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive, or longer than 49 days.</exception>
    public TimeSpan ConnectTimeout
    {
        get => _connectTimeout;
        set
        {
            CheckTimeout(value, nameof(value));
            _connectTimeout = value;
        }
    }

    /// <summary>
    /// Gets or sets how long a call waits for the answer to its command. The default is 30 seconds, and <see cref="Timeout.InfiniteTimeSpan"/> is no limit.
    /// </summary>
    /// <remarks>A single command can have another limit: see <see cref="QmpClient.ExecuteAsync(string, System.Text.Json.Nodes.JsonObject?, TimeSpan, CancellationToken)"/>.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive, or longer than 49 days.</exception>
    public TimeSpan DefaultCommandTimeout
    {
        get => _defaultCommandTimeout;
        set
        {
            CheckTimeout(value, nameof(value));
            _defaultCommandTimeout = value;
        }
    }

    /// <summary>
    /// Gets or sets the largest message that QEMU can send, in bytes. A longer one ends the connection. The default is 4 MiB, and the smallest value is 1,024.
    /// </summary>
    /// <remarks>The events that wait for their reader have the same limit, all together.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1,024 or more than 1 GiB.</exception>
    public int MaxMessageBytes
    {
        get => _maxMessageBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1024);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 1024 * 1024 * 1024);
            _maxMessageBytes = value;
        }
    }

    /// <summary>
    /// Gets or sets how many events wait for their reader. When there are more, the oldest ones are dropped. The default is 256.
    /// </summary>
    /// <seealso cref="QmpClient.DroppedEventCount"/>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int EventQueueCapacity
    {
        get => _eventQueueCapacity;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _eventQueueCapacity = value;
        }
    }

    /// <summary>Checks that a timer can wait for this time.</summary>
    internal static void CheckTimeout(TimeSpan value, string name)
    {
        if (value != Timeout.InfiniteTimeSpan && (value <= TimeSpan.Zero || value.TotalMilliseconds > uint.MaxValue - 1))
        {
            throw new ArgumentOutOfRangeException(name, value, "The time must be positive and at most 49 days, or Timeout.InfiniteTimeSpan.");
        }
    }

    internal QmpClientOptions Clone() => (QmpClientOptions)MemberwiseClone();
}
