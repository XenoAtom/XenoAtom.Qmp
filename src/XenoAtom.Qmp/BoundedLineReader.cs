// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Qmp;

/// <summary>
/// Reads the lines of a <see cref="Stream"/>, however it splits or joins them, up to a limit for the length of one line.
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
        _stream = stream;
        _maxLineBytes = maxLineBytes;
        _buffer = new byte[Math.Min(8192, maxLineBytes + 2)];
    }

    /// <summary>
    /// Reads the next line.
    /// </summary>
    /// <returns>The line without its end, which can be <c>\n</c> or <c>\r\n</c>, or <see langword="null"/> at the end of the stream. It is valid until the next call.</returns>
    /// <exception cref="QmpProtocolException">The line is too long.</exception>
    /// <exception cref="QmpConnectionException">The stream ends in the middle of a line.</exception>
    public async ValueTask<ReadOnlyMemory<byte>?> ReadLineAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            ReadOnlySpan<byte> active = _buffer.AsSpan(_start, _end - _start);
            // Only the new bytes. A long line that comes in small parts would need a very long time otherwise.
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
                    throw new QmpProtocolException($"QEMU has sent a message with more than {_maxLineBytes} bytes, which is the limit of {nameof(QmpClientOptions.MaxMessageBytes)}.");
                }

                return _buffer.AsMemory(lineStart, lineLength);
            }
            _scanOffset = active.Length;

            int bufferedLength = _end - _start;
            // One more byte is possible: a '\r' that belongs to the end of the line.
            if (bufferedLength > _maxLineBytes + 1 || (bufferedLength == _maxLineBytes + 1 && _buffer[_end - 1] != (byte)'\r'))
            {
                throw new QmpProtocolException($"QEMU has sent a message with more than {_maxLineBytes} bytes, which is the limit of {nameof(QmpClientOptions.MaxMessageBytes)}.");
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
                    throw new QmpProtocolException($"QEMU has sent a message with more than {_maxLineBytes} bytes, which is the limit of {nameof(QmpClientOptions.MaxMessageBytes)}.");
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
                throw new QmpConnectionException("QEMU has ended the connection in the middle of a message.");
            }

            _end += bytesRead;
        }
    }
}
