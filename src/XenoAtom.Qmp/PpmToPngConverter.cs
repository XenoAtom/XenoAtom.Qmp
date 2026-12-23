// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Buffers.Binary;

namespace XenoAtom.Qmp;

/// <summary>
/// Pure-C# converter from binary Portable Pixmap (PPM P6) images to 24-bit RGB PNG images.
/// Used as a zero-dependency fallback when QEMU <c>screendump</c> does not support native PNG output.
/// </summary>
public static class PpmToPngConverter
{
    /// <summary>
    /// Maximum supported image width or height in pixels.
    /// </summary>
    public const int MaxDimension = 16384;

    /// <summary>
    /// Maximum supported total pixel count (64 megapixels).
    /// </summary>
    public const long MaxPixelCount = 64L * 1024 * 1024;

    /// <summary>
    /// Converts a binary PPM (P6) image buffer into a valid 24-bit RGB PNG image.
    /// </summary>
    /// <param name="ppmData">The raw PPM P6 bytes.</param>
    /// <returns>The encoded PNG bytes.</returns>
    /// <exception cref="InvalidDataException">Thrown when <paramref name="ppmData"/> is not a valid or supported P6 PPM image.</exception>
    public static byte[] Convert(ReadOnlySpan<byte> ppmData)
    {
        ParsePpmHeader(ppmData, out int width, out int height, out int maxVal, out int pixelDataOffset);

        int bytesPerChannel = maxVal < 256 ? 1 : 2;
        long expectedPixelBytes = (long)width * height * 3L * bytesPerChannel;
        int availableBytes = ppmData.Length - pixelDataOffset;
        if (availableBytes < expectedPixelBytes)
        {
            throw new InvalidDataException($"Truncated PPM pixel data: expected at least {expectedPixelBytes} bytes, found {availableBytes}.");
        }

        ReadOnlySpan<byte> pixels = ppmData.Slice(pixelDataOffset, (int)expectedPixelBytes);
        return EncodeRgbPng(width, height, maxVal, pixels);
    }

    /// <summary>
    /// Converts a binary PPM (P6) stream into a 24-bit RGB PNG written to <paramref name="output"/>.
    /// </summary>
    /// <param name="input">The readable PPM P6 input stream.</param>
    /// <param name="output">The writable PNG output stream.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="input"/> or <paramref name="output"/> is null.</exception>
    /// <exception cref="InvalidDataException">Thrown when the input stream is not a valid P6 PPM image.</exception>
    public static void Convert(Stream input, Stream output)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        using var memory = new MemoryStream();
        const long maxInputBytes = MaxPixelCount * 6 + 65536;
        if (input.CanSeek && input.Length - input.Position > maxInputBytes)
            throw new InvalidDataException("PPM stream exceeds the maximum supported input size.");
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (memory.Length + read > maxInputBytes)
                    throw new InvalidDataException("PPM stream exceeds the maximum supported input size.");
                memory.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        byte[] png = Convert(memory.GetBuffer().AsSpan(0, (int)memory.Length));
        output.Write(png, 0, png.Length);
    }

    /// <summary>
    /// Validates PNG chunk framing, CRCs, and IHDR fields and extracts the image dimensions.
    /// Does not decompress or validate raster samples.
    /// </summary>
    /// <param name="pngData">The PNG image bytes.</param>
    /// <param name="width">When valid, receives the image width in pixels.</param>
    /// <param name="height">When valid, receives the image height in pixels.</param>
    /// <returns><see langword="true"/> for a complete PNG chunk stream with valid IHDR, IDAT and IEND chunks; otherwise <see langword="false"/>.</returns>
    public static bool TryReadPngDimensions(ReadOnlySpan<byte> pngData, out int width, out int height)
    {
        width = 0;
        height = 0;

        // 8-byte signature + 4-byte length + 4-byte "IHDR" + 13-byte payload + 4-byte CRC = 33 bytes minimum.
        if (pngData.Length < 33)
        {
            return false;
        }

        if (!pngData[..8].SequenceEqual(PngWriter.Signature))
        {
            return false;
        }

        uint ihdrLength = BinaryPrimitives.ReadUInt32BigEndian(pngData.Slice(8, 4));
        if (ihdrLength != 13)
        {
            return false;
        }

        if (pngData[12] != (byte)'I' || pngData[13] != (byte)'H' || pngData[14] != (byte)'D' || pngData[15] != (byte)'R')
        {
            return false;
        }

        uint expectedCrc = PngWriter.ComputeCrc32(pngData.Slice(12, 17));
        uint actualCrc = BinaryPrimitives.ReadUInt32BigEndian(pngData.Slice(29, 4));
        if (expectedCrc != actualCrc)
        {
            return false;
        }

        int w = BinaryPrimitives.ReadInt32BigEndian(pngData.Slice(16, 4));
        int h = BinaryPrimitives.ReadInt32BigEndian(pngData.Slice(20, 4));
        if (w <= 0 || h <= 0)
        {
            return false;
        }

        byte bitDepth = pngData[24];
        byte colorType = pngData[25];
        bool validDepth = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 or 4 or 6 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            _ => false,
        };
        if (!validDepth || pngData[26] != 0 || pngData[27] != 0 || pngData[28] > 1) return false;

        int offset = 33;
        bool sawIdat = false;
        bool endedIdat = false;
        bool sawPalette = false;
        long idatBytes = 0;
        while (pngData.Length - offset >= 12)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(pngData.Slice(offset, 4));
            if (length > (uint)(pngData.Length - offset - 12)) return false;
            int count = (int)length;
            ReadOnlySpan<byte> type = pngData.Slice(offset + 4, 4);
            foreach (byte value in type)
                if (value is not (>= (byte)'A' and <= (byte)'Z') and not (>= (byte)'a' and <= (byte)'z')) return false;
            if ((type[2] & 32) != 0) return false;
            if (PngWriter.ComputeCrc32(pngData.Slice(offset + 4, count + 4)) !=
                BinaryPrimitives.ReadUInt32BigEndian(pngData.Slice(offset + 8 + count, 4))) return false;
            offset += count + 12;

            if (type.SequenceEqual("IDAT"u8))
            {
                if (endedIdat || (colorType == 3 && !sawPalette)) return false;
                sawIdat = true;
                idatBytes += count;
                continue;
            }
            if (sawIdat) endedIdat = true;
            if (type.SequenceEqual("IEND"u8))
            {
                if (count != 0 || !sawIdat || idatBytes == 0 || offset != pngData.Length) return false;
                width = w;
                height = h;
                return true;
            }
            if (type.SequenceEqual("PLTE"u8))
            {
                if (sawPalette || sawIdat || colorType is 0 or 4 || count is < 3 or > 768 || count % 3 != 0 ||
                    (colorType == 3 && count / 3 > 1 << bitDepth)) return false;
                sawPalette = true;
            }
            else if ((type[0] & 32) == 0)
            {
                return false; // Duplicate IHDR or an unknown critical chunk.
            }
        }
        return false;
    }

    private static void ParsePpmHeader(ReadOnlySpan<byte> data, out int width, out int height, out int maxVal, out int pixelOffset)
    {
        if (data.Length < 7)
        {
            throw new InvalidDataException("PPM input is too short to contain a valid P6 header.");
        }

        int pos = 0;
        if (data[0] != (byte)'P' || data[1] != (byte)'6' || (!IsAsciiWhitespace(data[2]) && data[2] != (byte)'#'))
        {
            throw new InvalidDataException("Invalid PPM magic header: expected binary 'P6' followed by whitespace.");
        }

        pos = 2;
        width = ReadHeaderInt(data, ref pos, "width");
        height = ReadHeaderInt(data, ref pos, "height");
        maxVal = ReadHeaderInt(data, ref pos, "maxval");
        SkipComment(data, ref pos);

        if (width <= 0 || width > MaxDimension)
        {
            throw new InvalidDataException($"PPM width {width} is out of supported range [1, {MaxDimension}].");
        }

        if (height <= 0 || height > MaxDimension)
        {
            throw new InvalidDataException($"PPM height {height} is out of supported range [1, {MaxDimension}].");
        }

        if ((long)width * height > MaxPixelCount)
        {
            throw new InvalidDataException($"PPM dimensions {width}x{height} exceed maximum supported pixel count ({MaxPixelCount}).");
        }

        if (maxVal is < 1 or > 65535)
        {
            throw new InvalidDataException($"PPM maxval {maxVal} is out of valid range [1, 65535].");
        }

        // Netpbm P6 specification: exactly one single whitespace byte separates maxval from raw pixel data.
        if (pos >= data.Length || pos > 65535 || !IsAsciiWhitespace(data[pos]))
        {
            throw new InvalidDataException("Expected a single whitespace delimiter after PPM maxval.");
        }

        pixelOffset = pos + 1;
    }

    private static int ReadHeaderInt(ReadOnlySpan<byte> data, ref int pos, string fieldName)
    {
        SkipWhitespaceAndComments(data, ref pos);
        if (pos >= data.Length || data[pos] is < (byte)'0' or > (byte)'9')
        {
            throw new InvalidDataException($"Expected integer value for PPM header {fieldName}.");
        }

        long value = 0;
        while (pos < data.Length && data[pos] is >= (byte)'0' and <= (byte)'9')
        {
            value = value * 10 + (data[pos] - '0');
            if (value > int.MaxValue)
            {
                throw new InvalidDataException($"PPM header {fieldName} overflows 32-bit integer.");
            }

            pos++;
        }

        return (int)value;
    }

    private static void SkipWhitespaceAndComments(ReadOnlySpan<byte> data, ref int pos)
    {
        while (pos < data.Length)
        {
            byte b = data[pos];
            if (IsAsciiWhitespace(b))
            {
                pos++;
                continue;
            }

            if (b == (byte)'#')
            {
                SkipComment(data, ref pos);
                continue;
            }

            break;
        }
    }

    private static void SkipComment(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos < data.Length && data[pos] == (byte)'#')
        {
            while (pos < data.Length && data[pos] != (byte)'\n' && data[pos] != (byte)'\r') pos++;
        }
    }

    private static bool IsAsciiWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'\v' or (byte)'\f';

    private static byte[] EncodeRgbPng(int width, int height, int maxVal, ReadOnlySpan<byte> pixels)
    {
        var output = new ArrayBufferWriter<byte>();
        using var writer = new PngWriter(output, width, height);
        int samples = width * 3;
        for (int y = 0; y < height; y++)
        {
            Span<byte> row = writer.Row;
            if (maxVal == 255)
            {
                pixels.Slice(y * samples, samples).CopyTo(row);
            }
            else if (maxVal < 256)
            {
                ReadOnlySpan<byte> source = pixels.Slice(y * samples, samples);
                for (int i = 0; i < samples; i++)
                {
                    if (source[i] > maxVal) throw new InvalidDataException("PPM sample exceeds maxval.");
                    row[i] = (byte)((source[i] * 255 + (maxVal / 2)) / maxVal);
                }
            }
            else
            {
                ReadOnlySpan<byte> source = pixels.Slice(y * samples * 2, samples * 2);
                for (int i = 0; i < samples; i++)
                {
                    ushort sample = BinaryPrimitives.ReadUInt16BigEndian(source.Slice(i * 2, 2));
                    if (sample > maxVal) throw new InvalidDataException("PPM sample exceeds maxval.");
                    row[i] = (byte)((sample * 255L + (maxVal / 2)) / maxVal);
                }
            }
            writer.WriteRow();
        }
        writer.Complete();
        return output.WrittenSpan.ToArray();
    }
}
