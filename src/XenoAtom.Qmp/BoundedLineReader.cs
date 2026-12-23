// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Qmp;

/// <summary>
/// Reads newline-delimited UTF-8 JSON frames from a <see cref="Stream"/> while enforcing a hard upper byte bound
/// and handling arbitrary TCP chunk fragmentation or coalescing.
/// </summary>
internal sealed class BoundedLineReader
{
    private readonly Stream _stream;
    private readonly int _maxLineBytes;
    private byte[] _buffer;
    private int _start;
    private int _end;
    private int _scanOffset;

    public BoundedLineReader(Stream stream, int maxLineBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (maxLineBytes < 1 || maxLineBytes > int.MaxValue - 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLineBytes));
        }
        _stream = stream;
        _maxLineBytes = maxLineBytes;
        _buffer = new byte[Math.Min(8192, maxLineBytes + 2)];
    }

    /// <summary>
    /// Reads the next line (excluding <c>\n</c> and optional preceding <c>\r</c>).
    /// The returned memory slice remains valid only until the next call to <see cref="ReadLineAsync"/>.
    /// Returns <see langword="null"/> on clean end-of-stream.
    /// </summary>
    public async ValueTask<ReadOnlyMemory<byte>?> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            ReadOnlySpan<byte> active = _buffer.AsSpan(_start, _end - _start);
            // Scan only newly received bytes, avoiding quadratic work for a large
            // frame delivered a byte at a time.
            int newlineIndex = active[_scanOffset..].IndexOf((byte)'\n');
            if (newlineIndex >= 0)
            {
                newlineIndex += _scanOffset;
                _scanOffset = 0;
                int lineStart = _start;
                int lineLength = newlineIndex;
                if (lineLength > 0 && _buffer[lineStart + lineLength - 1] == (byte)'\r')
                {
                    lineLength--;
                }

                _start += newlineIndex + 1;
                if (_start == _end)
                {
                    _start = 0;
                    _end = 0;
                }

                if (lineLength > _maxLineBytes)
                {
                    throw new QmpProtocolException($"QMP message exceeded maximum frame size of {_maxLineBytes} bytes.");
                }

                return _buffer.AsMemory(lineStart, lineLength);
            }
            _scanOffset = active.Length;

            int bufferedLength = _end - _start;
            // Even if the last buffered byte is '\r' and the next unread byte is '\n', bufferedLength > _maxLineBytes + 1 guarantees overflow.
            if (bufferedLength > _maxLineBytes + 1 || (bufferedLength == _maxLineBytes + 1 && _buffer[_end - 1] != (byte)'\r'))
            {
                throw new QmpProtocolException($"QMP message exceeded maximum frame size of {_maxLineBytes} bytes.");
            }

            if (_start > 0)
            {
                if (bufferedLength > 0)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, bufferedLength);
                }

                _start = 0;
                _end = bufferedLength;
            }

            if (_end == _buffer.Length)
            {
                int maxBufferSize = _maxLineBytes + 2;
                if (_buffer.Length >= maxBufferSize)
                {
                    throw new QmpProtocolException($"QMP message exceeded maximum frame size of {_maxLineBytes} bytes.");
                }

                int nextSize = (int)Math.Min((long)_buffer.Length * 2, maxBufferSize);
                Array.Resize(ref _buffer, nextSize);
            }

            int bytesRead = await _stream.ReadAsync(_buffer.AsMemory(_end), cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                if (_end == _start)
                {
                    return null;
                }

                _start = 0;
                _end = 0;
                _scanOffset = 0;
                throw new QmpProtocolException("Unexpected end of QMP stream while reading an incomplete JSON message.");
            }

            _end += bytesRead;
        }
    }
}
