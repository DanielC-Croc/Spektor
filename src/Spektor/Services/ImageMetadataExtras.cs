using System.Globalization;
using System.IO;
using System.Text;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>
/// Reads metadata that lives outside the EXIF block: XMP packets, IPTC-IIM fields, ICC color
/// profiles and format-specific structure (JPEG markers, PNG and WebP chunks, GIF, BMP, ICO).
/// Every reader is read-only and bounds-checked so a damaged file only loses its own rows.
/// </summary>
internal static partial class ImageMetadataExtras
{
    private static readonly byte[] ExifSignature = { (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0 };
    private static readonly byte[] XmpJpegSignature = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
    private static readonly byte[] XmpExtSignature = Encoding.ASCII.GetBytes("http://ns.adobe.com/xmp/extension/\0");
    private static readonly byte[] IccJpegSignature = Encoding.ASCII.GetBytes("ICC_PROFILE\0");
    private static readonly byte[] PhotoshopJpegSignature = Encoding.ASCII.GetBytes("Photoshop 3.0\0");
    private static readonly byte[] AdobeJpegSignature = Encoding.ASCII.GetBytes("Adobe");
    private static readonly byte[] JfifSignature = Encoding.ASCII.GetBytes("JFIF\0");

    public static void AddDetails(string path, MediaMetadataSnapshot snapshot, byte[]? fileBytes = null)
    {
        try
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".jpg":
                case ".jpeg":
                case ".jpe":
                case ".jfif":
                    ReadJpeg(path, snapshot);
                    break;
                case ".png":
                    ReadPng(path, snapshot, fileBytes);
                    break;
                case ".webp":
                    ReadWebp(path, snapshot, fileBytes);
                    break;
                case ".gif":
                    ReadGif(path, snapshot);
                    break;
                case ".bmp":
                    ReadBmp(path, snapshot);
                    break;
                case ".ico":
                    ReadIco(path, snapshot);
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or OverflowException or IndexOutOfRangeException or InvalidDataException)
        {
        }
    }

    private static MetadataSection GetFormatSection(MediaMetadataSnapshot snapshot) =>
        MediaMetadataService.GetOrAddSection(
            snapshot,
            "Format details",
            MediaMetadataService.FormatSectionOrder,
            "Structure, markers and chunks stored in the file itself.");

    private static void AddFormatRow(MediaMetadataSnapshot snapshot, string key, string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length == 0)
        {
            return;
        }

        MediaMetadataService.AddSectionRow(GetFormatSection(snapshot), key, text);
    }

    // =====================================================================
    // JPEG: markers, frame header, APP segments and comments
    // =====================================================================

    private static void ReadJpeg(string path, MediaMetadataSnapshot snapshot)
    {
        var bytes = ReadFileBytes(path, 256 * 1024 * 1024);
        if (bytes is null || bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
        {
            return;
        }

        var markers = new List<string> { "SOI" };
        var iccParts = new SortedDictionary<int, (int Total, byte[] Data)>();
        var extendedXmp = new Dictionary<string, List<(int Offset, int Total, byte[] Data)>>(StringComparer.Ordinal);
        byte[]? xmp = null;
        var comment = new StringBuilder();
        var photoshopNames = new List<string>();
        var photoshop = new PhotoshopInfo();
        var jfif = "";
        var jfifDensity = "";
        var encoding = "";
        var precision = "";
        var frameSize = "";
        var components = "";
        var adobeTransform = "";
        var quantizationTables = 0;
        var huffmanTables = 0;
        var restartInterval = 0;
        var exifBytes = 0;
        var xmpBytes = 0;
        var extendedXmpBytes = 0;

        var position = 2;
        while (position + 1 < bytes.Length)
        {
            if (bytes[position] != 0xFF)
            {
                position++;
                continue;
            }

            while (position < bytes.Length && bytes[position] == 0xFF)
            {
                position++;
            }

            if (position >= bytes.Length)
            {
                break;
            }

            var marker = bytes[position++];
            if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                continue;
            }

            if (marker == 0xD9)
            {
                markers.Add("EOI");
                break;
            }

            if (position + 2 > bytes.Length)
            {
                break;
            }

            var length = ReadBe16(bytes, position);
            if (length < 2 || position + length > bytes.Length)
            {
                break;
            }

            var dataStart = position + 2;
            var dataLength = length - 2;
            var label = JpegMarkerName(marker);

            if (marker is >= 0xE0 and <= 0xEF or 0xFE)
            {
                if (marker == 0xE0 && HasPrefix(bytes, dataStart, dataLength, JfifSignature))
                {
                    label = "APP0 (JFIF)";
                    if (dataLength >= 14)
                    {
                        jfif = $"{bytes[dataStart + 5]}.{bytes[dataStart + 6]:00}";
                        var units = bytes[dataStart + 7];
                        var xDensity = ReadBe16(bytes, dataStart + 8);
                        var yDensity = ReadBe16(bytes, dataStart + 10);
                        jfifDensity = units switch
                        {
                            1 => $"{xDensity} x {yDensity} dpi",
                            2 => $"{xDensity} x {yDensity} px/cm",
                            _ => $"{xDensity} x {yDensity} aspect ratio (no units)"
                        };
                    }
                }
                else if (marker == 0xE1 && HasPrefix(bytes, dataStart, dataLength, ExifSignature))
                {
                    label = "APP1 (EXIF)";
                    exifBytes = dataLength - ExifSignature.Length;
                }
                else if (marker == 0xE1 && HasPrefix(bytes, dataStart, dataLength, XmpJpegSignature))
                {
                    label = "APP1 (XMP)";
                    var packet = dataLength - XmpJpegSignature.Length;
                    if (xmp is null && packet > 0)
                    {
                        xmp = Slice(bytes, dataStart + XmpJpegSignature.Length, packet);
                        xmpBytes = xmp.Length;
                    }
                }
                else if (marker == 0xE1 && HasPrefix(bytes, dataStart, dataLength, XmpExtSignature))
                {
                    label = "APP1 (extended XMP)";
                    var header = XmpExtSignature.Length;
                    if (dataLength >= header + 40)
                    {
                        var guid = Ascii(bytes, dataStart + header, 32);
                        var total = (int)Math.Min(ReadBe32(bytes, dataStart + header + 32), 64 * 1024 * 1024);
                        var offset = (int)Math.Min(ReadBe32(bytes, dataStart + header + 36), 64 * 1024 * 1024);
                        var chunkLength = dataLength - header - 40;
                        if (total > 0 && offset >= 0 && chunkLength > 0 && offset + chunkLength <= total)
                        {
                            if (!extendedXmp.TryGetValue(guid, out var parts))
                            {
                                parts = new List<(int Offset, int Total, byte[] Data)>();
                                extendedXmp[guid] = parts;
                            }

                            parts.Add((offset, total, Slice(bytes, dataStart + header + 40, chunkLength)));
                            extendedXmpBytes += chunkLength;
                        }
                    }
                }
                else if (marker == 0xE2 && HasPrefix(bytes, dataStart, dataLength, IccJpegSignature))
                {
                    label = "APP2 (ICC)";
                    var header = IccJpegSignature.Length;
                    if (dataLength >= header + 2)
                    {
                        var sequence = bytes[dataStart + header];
                        var count = bytes[dataStart + header + 1];
                        if (sequence >= 1 && count >= 1)
                        {
                            iccParts[sequence] = (count, Slice(bytes, dataStart + header + 2, dataLength - header - 2));
                        }
                    }
                }
                else if (marker == 0xED && HasPrefix(bytes, dataStart, dataLength, PhotoshopJpegSignature))
                {
                    label = "APP13 (Photoshop)";
                    var parsed = ParsePhotoshopResources(bytes, dataStart + PhotoshopJpegSignature.Length, dataLength - PhotoshopJpegSignature.Length);
                    foreach (var name in parsed.ResourceNames)
                    {
                        if (!photoshopNames.Contains(name))
                        {
                            photoshopNames.Add(name);
                        }
                    }

                    photoshop.Iptc ??= parsed.Iptc;
                    photoshop.Xmp ??= parsed.Xmp;
                    photoshop.Icc ??= parsed.Icc;
                    if (parsed.Resolution.Length > 0)
                    {
                        photoshop.Resolution = parsed.Resolution;
                    }
                }
                else if (marker == 0xEE && HasPrefix(bytes, dataStart, dataLength, AdobeJpegSignature) && dataLength >= 12)
                {
                    label = "APP14 (Adobe)";
                    adobeTransform = bytes[dataStart + 11] switch
                    {
                        0 => "None (RGB or CMYK)",
                        1 => "YCbCr",
                        2 => "YCCK",
                        var other => "Transform " + other
                    };
                }
                else if (marker == 0xFE)
                {
                    label = "COM (comment)";
                    var text = DecodeText(Slice(bytes, dataStart, dataLength), false);
                    if (text.Length > 0)
                    {
                        if (comment.Length > 0)
                        {
                            comment.Append('\n');
                        }

                        comment.Append(text);
                    }
                }
            }
            else if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                encoding = JpegEncodingName(marker);
                components = DescribeJpegFrame(bytes, dataStart, dataLength, out precision, out frameSize);
            }
            else if (marker == 0xDB)
            {
                quantizationTables += CountJpegQuantizationTables(bytes, dataStart, dataLength);
            }
            else if (marker == 0xC4)
            {
                huffmanTables += CountJpegHuffmanTables(bytes, dataStart, dataLength);
            }
            else if (marker == 0xDD && dataLength >= 2)
            {
                restartInterval = ReadBe16(bytes, dataStart);
            }

            markers.Add(label);
            if (marker == 0xDA)
            {
                break;
            }

            position += length;
        }

        var icc = iccParts.Count > 0 ? AssembleIcc(iccParts) : null;
        icc ??= photoshop.Icc;
        xmp ??= photoshop.Xmp;
        if (icc is not null)
        {
            AddIccProfile(icc, snapshot);
        }

        if (xmp is not null)
        {
            AddXmpXml(xmp, snapshot);
        }

        foreach (var parts in extendedXmp.Values)
        {
            var assembled = AssembleExtendedXmp(parts);
            if (assembled is not null)
            {
                AddXmpXml(assembled, snapshot);
            }
        }

        if (photoshop.Iptc is not null)
        {
            AddIptc(photoshop.Iptc, snapshot);
        }

        AddFormatRow(snapshot, "JPEG markers", SummarizeSequence(markers));
        AddFormatRow(snapshot, "Encoding", encoding);
        AddFormatRow(snapshot, "Precision", precision);
        AddFormatRow(snapshot, "Frame size", frameSize);
        AddFormatRow(snapshot, "Component layout", components);
        AddFormatRow(snapshot, "Quantization tables", quantizationTables > 0 ? quantizationTables.ToString(CultureInfo.InvariantCulture) : "");
        AddFormatRow(snapshot, "Huffman tables", huffmanTables > 0 ? huffmanTables.ToString(CultureInfo.InvariantCulture) : "");
        AddFormatRow(snapshot, "Restart interval", restartInterval > 0 ? restartInterval.ToString(CultureInfo.InvariantCulture) + " MCU" : "");
        AddFormatRow(snapshot, "JFIF version", jfif);
        AddFormatRow(snapshot, "JFIF density", jfifDensity);
        AddFormatRow(snapshot, "Adobe color transform", adobeTransform);
        AddFormatRow(snapshot, "EXIF block", FormatBytes(exifBytes));
        AddFormatRow(snapshot, "ICC profile", icc is not null ? "Embedded, " + FormatBytes(icc.Length) : "");
        AddFormatRow(snapshot, "XMP packet", FormatBytes(xmpBytes));
        AddFormatRow(snapshot, "Extended XMP chunks", FormatBytes(extendedXmpBytes));
        AddFormatRow(snapshot, "IPTC block", photoshop.Iptc is not null ? FormatBytes(photoshop.Iptc.Length) : "");
        AddFormatRow(snapshot, "Photoshop resources", photoshopNames.Count > 0 ? string.Join(", ", photoshopNames) : "");
        AddFormatRow(snapshot, "Photoshop resolution", photoshop.Resolution);
        AddFormatRow(snapshot, "JPEG comment", comment.ToString());
    }

    private static string JpegMarkerName(byte marker) => marker switch
    {
        0xD8 => "SOI",
        0xD9 => "EOI",
        0xDA => "SOS",
        0xDB => "DQT",
        0xC4 => "DHT",
        0xCC => "DAC",
        0xDD => "DRI",
        0xFE => "COM",
        >= 0xE0 and <= 0xEF => "APP" + (marker - 0xE0).ToString(CultureInfo.InvariantCulture),
        0xC0 => "SOF0",
        0xC1 => "SOF1",
        0xC2 => "SOF2",
        0xC3 => "SOF3",
        >= 0xC5 and <= 0xC7 => "SOF" + (marker - 0xC0).ToString(CultureInfo.InvariantCulture),
        0xC9 => "SOF9",
        0xCA => "SOF10",
        0xCB => "SOF11",
        >= 0xCD and <= 0xCF => "SOF" + (marker - 0xC0).ToString(CultureInfo.InvariantCulture),
        0xD0 => "RST0",
        0xD1 => "RST1",
        0xD2 => "RST2",
        0xD3 => "RST3",
        0xD4 => "RST4",
        0xD5 => "RST5",
        0xD6 => "RST6",
        0xD7 => "RST7",
        _ => "0xFF" + marker.ToString("X2", CultureInfo.InvariantCulture)
    };

    private static string JpegEncodingName(byte marker) => marker switch
    {
        0xC0 => "Baseline DCT (SOF0)",
        0xC1 => "Extended sequential DCT (SOF1)",
        0xC2 => "Progressive DCT (SOF2)",
        0xC3 => "Lossless (SOF3)",
        0xC5 => "Differential sequential DCT (SOF5)",
        0xC6 => "Differential progressive DCT (SOF6)",
        0xC7 => "Differential lossless (SOF7)",
        0xC9 => "Extended sequential DCT, arithmetic coding (SOF9)",
        0xCA => "Progressive DCT, arithmetic coding (SOF10)",
        0xCB => "Lossless, arithmetic coding (SOF11)",
        0xCD => "Differential sequential DCT, arithmetic coding (SOF13)",
        0xCE => "Differential progressive DCT, arithmetic coding (SOF14)",
        0xCF => "Differential lossless, arithmetic coding (SOF15)",
        _ => "SOF" + (marker - 0xC0).ToString(CultureInfo.InvariantCulture)
    };

    private static string DescribeJpegFrame(byte[] bytes, int dataStart, int dataLength, out string precision, out string frameSize)
    {
        precision = "";
        frameSize = "";
        if (dataLength < 6)
        {
            return "";
        }

        var bits = bytes[dataStart];
        var height = ReadBe16(bytes, dataStart + 1);
        var width = ReadBe16(bytes, dataStart + 3);
        var componentCount = bytes[dataStart + 5];
        precision = bits + "-bit";
        frameSize = $"{width} x {height}";
        if (componentCount == 0 || dataLength < 6 + componentCount * 3)
        {
            return componentCount > 0 ? componentCount + " components" : "";
        }

        var ids = new List<int>();
        var samplingH = 1;
        var samplingV = 1;
        var allOne = true;
        for (var i = 0; i < componentCount; i++)
        {
            var entry = dataStart + 6 + i * 3;
            ids.Add(bytes[entry]);
            var h = Math.Max(1, (bytes[entry + 1] >> 4) & 0x0F);
            var v = Math.Max(1, bytes[entry + 1] & 0x0F);
            if (i == 0)
            {
                samplingH = h;
                samplingV = v;
            }

            if (h != 1 || v != 1)
            {
                allOne = false;
            }
        }

        if (componentCount == 1)
        {
            return "1 component (grayscale)";
        }

        if (componentCount == 3)
        {
            if (ids[0] == 'R' && ids[1] == 'G' && ids[2] == 'B')
            {
                return "3 components (RGB)";
            }

            var layout = (samplingH, samplingV) switch
            {
                (2, 2) => "4:2:0",
                (2, 1) => "4:2:2",
                (1, 2) => "4:4:0",
                (1, 1) => "4:4:4",
                (4, 1) => "4:1:1",
                _ => $"{samplingH}x{samplingV} sampling"
            };
            return allOne ? "3 components (YCbCr 4:4:4)" : "3 components (YCbCr " + layout + ")";
        }

        return componentCount == 4
            ? "4 components (CMYK / YCCK)"
            : componentCount + " components";
    }

    private static int CountJpegQuantizationTables(byte[] bytes, int start, int length)
    {
        var position = start;
        var end = Math.Min(bytes.Length, start + length);
        var count = 0;
        while (position < end)
        {
            var info = bytes[position++];
            var tableSize = (info >> 4) == 0 ? 64 : 128;
            if (position + tableSize > end)
            {
                break;
            }

            position += tableSize;
            count++;
        }

        return count;
    }

    private static int CountJpegHuffmanTables(byte[] bytes, int start, int length)
    {
        var position = start;
        var end = Math.Min(bytes.Length, start + length);
        var count = 0;
        while (position + 17 <= end)
        {
            var total = 0;
            for (var i = 1; i <= 16; i++)
            {
                total += bytes[position + i];
            }

            if (position + 17 + total > end)
            {
                break;
            }

            position += 17 + total;
            count++;
        }

        return count;
    }

    private static byte[]? AssembleIcc(SortedDictionary<int, (int Total, byte[] Data)> parts)
    {
        if (parts.Count == 0)
        {
            return null;
        }

        if (parts.Count == 1)
        {
            return parts.First().Value.Data;
        }

        var expected = parts.First().Value.Total;
        if (expected <= 0 || parts.Count < expected)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        for (var sequence = 1; sequence <= expected; sequence++)
        {
            if (!parts.TryGetValue(sequence, out var part) || part.Total != expected || part.Data.Length == 0)
            {
                return null;
            }

            buffer.Write(part.Data, 0, part.Data.Length);
        }

        return buffer.ToArray();
    }

    private static byte[]? AssembleExtendedXmp(List<(int Offset, int Total, byte[] Data)> chunks)
    {
        if (chunks.Count == 0)
        {
            return null;
        }

        var total = chunks[0].Total;
        if (total <= 0 || total > 64 * 1024 * 1024)
        {
            return null;
        }

        var buffer = new byte[total];
        var covered = 0;
        foreach (var chunk in chunks.OrderBy(item => item.Offset))
        {
            if (chunk.Total != total || chunk.Offset < 0 || chunk.Offset + chunk.Data.Length > total)
            {
                return null;
            }

            Buffer.BlockCopy(chunk.Data, 0, buffer, chunk.Offset, chunk.Data.Length);
            covered = Math.Max(covered, chunk.Offset + chunk.Data.Length);
        }

        return covered == total ? buffer : null;
    }

    // =====================================================================
    // Shared byte and text helpers
    // =====================================================================

    private static byte[]? ReadFileBytes(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length <= 0 || stream.Length > maxBytes)
        {
            return null;
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes, 0, bytes.Length);
        return bytes;
    }

    private static bool HasPrefix(byte[] bytes, int start, int length, byte[] prefix) =>
        length >= prefix.Length && start >= 0 && start + prefix.Length <= bytes.Length &&
        bytes.AsSpan(start, prefix.Length).SequenceEqual(prefix);

    private static byte[] Slice(byte[] bytes, int start, int length)
    {
        if (length <= 0 || start < 0 || start >= bytes.Length || start + length > bytes.Length)
        {
            return Array.Empty<byte>();
        }

        return bytes.AsSpan(start, length).ToArray();
    }

    private static string Ascii(byte[] bytes, int start, int length)
    {
        if (length <= 0 || start < 0 || start >= bytes.Length || start + length > bytes.Length)
        {
            return "";
        }

        return Encoding.ASCII.GetString(bytes, start, length).Trim('\0', ' ');
    }

    private static int ReadBe16(byte[] bytes, int offset) =>
        offset >= 0 && offset + 1 < bytes.Length ? (bytes[offset] << 8) | bytes[offset + 1] : 0;

    private static long ReadBe32(byte[] bytes, int offset) =>
        offset >= 0 && offset + 3 < bytes.Length
            ? ((long)bytes[offset] << 24) | ((long)bytes[offset + 1] << 16) | ((long)bytes[offset + 2] << 8) | bytes[offset + 3]
            : 0;

    private static int ReadLe16(byte[] bytes, int offset) =>
        offset >= 0 && offset + 1 < bytes.Length ? bytes[offset] | (bytes[offset + 1] << 8) : 0;

    private static long ReadLe24(byte[] bytes, int offset) =>
        offset >= 0 && offset + 2 < bytes.Length
            ? bytes[offset] | ((long)bytes[offset + 1] << 8) | ((long)bytes[offset + 2] << 16)
            : 0;

    private static long ReadLe32(byte[] bytes, int offset) =>
        offset >= 0 && offset + 3 < bytes.Length
            ? (long)bytes[offset] | ((long)bytes[offset + 1] << 8) | ((long)bytes[offset + 2] << 16) | ((long)bytes[offset + 3] << 24)
            : 0;

    private static int IndexOfByte(byte[] bytes, int start, int length, byte value)
    {
        if (length <= 0 || start < 0 || start >= bytes.Length)
        {
            return -1;
        }

        var end = Math.Min(bytes.Length, start + length);
        for (var i = start; i < end; i++)
        {
            if (bytes[i] == value)
            {
                return i;
            }
        }

        return -1;
    }

    private static string SummarizeSequence(IReadOnlyList<string> items)
    {
        var parts = new List<string>();
        for (var i = 0; i < items.Count;)
        {
            var j = i;
            while (j < items.Count && items[j] == items[i])
            {
                j++;
            }

            var count = j - i;
            parts.Add(count > 1 ? $"{items[i]} x{count}" : items[i]);
            i = j;
        }

        return string.Join(", ", parts);
    }

    private static string FormatBytes(long bytes) =>
        bytes > 0 ? bytes.ToString("N0", CultureInfo.InvariantCulture) + " bytes" : "";

    private static string DecodeText(byte[] data, bool utf8Declared)
    {
        if (data.Length == 0)
        {
            return "";
        }

        string text;
        if (utf8Declared)
        {
            text = Encoding.UTF8.GetString(data);
        }
        else
        {
            try
            {
                text = new UTF8Encoding(false, true).GetString(data);
            }
            catch (DecoderFallbackException)
            {
                text = Encoding.Latin1.GetString(data);
            }
        }

        return text.Trim('\0', ' ', '\r', '\n', '\t');
    }

    private static byte[]? TryInflate(byte[] bytes, int start, int length, int maxBytes)
    {
        if (length <= 0 || start < 0 || start + length > bytes.Length)
        {
            return null;
        }

        try
        {
            using var input = new MemoryStream(bytes, start, length, writable: false);
            using var zlib = new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > maxBytes)
                {
                    return null;
                }

                output.Write(buffer, 0, read);
            }

            return output.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
