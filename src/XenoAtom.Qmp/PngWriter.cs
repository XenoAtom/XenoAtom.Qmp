// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace XenoAtom.Qmp;

/// <summary>
/// Writes a PNG file with 8 bits for red, green and blue, row by row and in parts, so that a large picture does not have to wait in memory.
/// </summary>
internal sealed class PngWriter : IDisposable
{
    /// <summary>When a part of the picture is written. It is larger by what one row adds.</summary>
    private const int PartLength = 32 * 1024;

    private static readonly uint[] s_crcTable = CreateCrcTable();

    private readonly IBufferWriter<byte> _output;

    /// <summary>The filter of the row, which is 0 for none, and its pixels.</summary>
    private readonly byte[] _row;

    /// <summary>The compressed rows of the next part.</summary>
    private readonly MemoryStream _part = new();
    private readonly ZLibStream _compressor;

    /// <summary>Begins the file.</summary>
    internal PngWriter(IBufferWriter<byte> output, int width, int height)
    {
        _output = output;
        _row = new byte[1 + width * 3];
        _compressor = new ZLibStream(_part, CompressionLevel.Fastest, leaveOpen: true);

        output.Write(Signature);
        Span<byte> header = stackalloc byte[13]; // The last three are 0: the usual compression and filter, and no interlace.
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8; // Bits for each color
        header[9] = 2; // Red, green and blue
        WriteChunk("IHDR"u8, header);
    }

    /// <summary>Gets the first bytes of each PNG file.</summary>
    internal static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Gets the pixels of the next row, which the caller fills: red, green and blue. They still have the values of the row before.</summary>
    internal Span<byte> Row => _row.AsSpan(1);

    /// <summary>Adds <see cref="Row"/> to the picture.</summary>
    /// <returns><see langword="true"/> when a part is in the output now, which the caller can send before the next row.</returns>
    internal bool WriteRow()
    {
        _compressor.Write(_row);
        if (_part.Length < PartLength) return false;
        WritePart();
        return true;
    }

    /// <summary>Ends the file after its last row.</summary>
    internal void Complete()
    {
        _compressor.Dispose();
        if (_part.Length > 0) WritePart();
        WriteChunk("IEND"u8, []);
    }

    public void Dispose()
    {
        _compressor.Dispose();
        _part.Dispose();
    }

    internal static uint ComputeCrc32(ReadOnlySpan<byte> data) => AddToCrc32(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

    private static uint AddToCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data) crc = s_crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    /// <summary>Writes what is compressed. A PNG file can have its picture in any number of such chunks.</summary>
    private void WritePart()
    {
        WriteChunk("IDAT"u8, _part.GetBuffer().AsSpan(0, (int)_part.Length));
        _part.SetLength(0);
    }

    private void WriteChunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> content)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, content.Length);
        _output.Write(number);
        _output.Write(type);
        _output.Write(content);
        BinaryPrimitives.WriteUInt32BigEndian(number, AddToCrc32(AddToCrc32(0xFFFFFFFFu, type), content) ^ 0xFFFFFFFFu);
        _output.Write(number);
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < table.Length; n++)
        {
            uint c = n;
            for (int bit = 0; bit < 8; bit++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
