using System.Globalization;
using System.IO;
using System.Text;
using Spektor.Models;

namespace Spektor.Services;

internal static partial class ImageMetadataExtras
{
    // =====================================================================
    // WebP: RIFF chunks (VP8, VP8L, VP8X, ANIM/ANMF, ICCP, XMP, EXIF)
    // =====================================================================

    /// <summary>Returns the data of one RIFF chunk in a WebP file, or null when it is absent.</summary>
    internal static byte[]? FindWebpChunk(string path, byte[]? fileBytes, string fourcc)
    {
        var bytes = fileBytes ?? ReadFileBytes(path, 256 * 1024 * 1024);
        if (bytes is null || bytes.Length < 12 || Ascii(bytes, 0, 4) != "RIFF" || Ascii(bytes, 8, 4) != "WEBP")
        {
            return null;
        }

        long position = 12;
        while (position + 8 <= bytes.Length)
        {
            var type = Encoding.ASCII.GetString(bytes, (int)position, 4);
            var size = ReadLe32(bytes, (int)position + 4);
            var dataStart = (int)position + 8;
            if (size < 0 || size > int.MaxValue || dataStart + size > bytes.Length)
            {
                break;
            }

            if (type == fourcc)
            {
                return Slice(bytes, dataStart, (int)size);
            }

            position = dataStart + size + (size & 1);
        }

        return null;
    }

    private static void ReadWebp(string path, MediaMetadataSnapshot snapshot, byte[]? fileBytes)
    {
        var bytes = fileBytes ?? ReadFileBytes(path, 256 * 1024 * 1024);
        if (bytes is null || bytes.Length < 12 || Ascii(bytes, 0, 4) != "RIFF" || Ascii(bytes, 8, 4) != "WEBP")
        {
            return;
        }

        var chunkNames = new List<string>();
        var encoding = "";
        var dimensions = "";
        var canvas = "";
        var features = "";
        var vp8Profile = -1;
        var losslessAlpha = false;
        var hasAlphaChunk = false;
        var vp8xAlpha = false;
        var hasExtended = false;
        var animationFrames = 0;
        long animationDurationMs = 0;
        var animationLoop = 0;
        var hasAnimationControl = false;
        var background = "";
        var iccBytes = 0;
        var exifBytes = 0;
        var xmpBytes = 0;

        long position = 12;
        while (position + 8 <= bytes.Length)
        {
            var fourcc = Encoding.ASCII.GetString(bytes, (int)position, 4);
            var size = ReadLe32(bytes, (int)position + 4);
            var dataStart = (int)position + 8;
            if (size < 0 || size > int.MaxValue || dataStart + size > bytes.Length)
            {
                break;
            }

            var chunkLength = (int)size;
            chunkNames.Add(fourcc.Trim());
            switch (fourcc)
            {
                case "VP8 ":
                    encoding = "Lossy (VP8)";
                    if (chunkLength >= 10)
                    {
                        vp8Profile = (bytes[dataStart] >> 1) & 7;
                        if (bytes[dataStart + 3] == 0x9D && bytes[dataStart + 4] == 0x01 && bytes[dataStart + 5] == 0x2A)
                        {
                            var width = (bytes[dataStart + 6] | (bytes[dataStart + 7] << 8)) & 0x3FFF;
                            var height = (bytes[dataStart + 8] | (bytes[dataStart + 9] << 8)) & 0x3FFF;
                            dimensions = $"{width} x {height}";
                        }
                    }

                    break;

                case "VP8L":
                    encoding = "Lossless (VP8L)";
                    if (chunkLength >= 5 && bytes[dataStart] == 0x2F)
                    {
                        var bits = (uint)ReadLe32(bytes, dataStart + 1);
                        var width = (int)(bits & 0x3FFF) + 1;
                        var height = (int)((bits >> 14) & 0x3FFF) + 1;
                        dimensions = $"{width} x {height}";
                        losslessAlpha = ((bits >> 28) & 1) != 0;
                    }

                    break;

                case "VP8X":
                    hasExtended = true;
                    if (chunkLength >= 10)
                    {
                        var flags = bytes[dataStart];
                        canvas = (ReadLe24(bytes, dataStart + 4) + 1) + " x " + (ReadLe24(bytes, dataStart + 7) + 1);
                        vp8xAlpha = (flags & 0x10) != 0;
                        var parts = new List<string>();
                        if ((flags & 0x20) != 0)
                        {
                            parts.Add("ICC profile");
                        }

                        if ((flags & 0x10) != 0)
                        {
                            parts.Add("alpha");
                        }

                        if ((flags & 0x08) != 0)
                        {
                            parts.Add("EXIF");
                        }

                        if ((flags & 0x04) != 0)
                        {
                            parts.Add("XMP");
                        }

                        if ((flags & 0x02) != 0)
                        {
                            parts.Add("animation");
                        }

                        features = string.Join(", ", parts);
                        if (encoding.Length == 0)
                        {
                            encoding = "Extended (VP8X)";
                        }
                    }

                    break;

                case "ALPH":
                    hasAlphaChunk = true;
                    break;

                case "ANIM":
                    hasAnimationControl = true;
                    if (chunkLength >= 6)
                    {
                        background = $"#{bytes[dataStart + 2]:X2}{bytes[dataStart + 1]:X2}{bytes[dataStart]:X2}";
                        animationLoop = ReadLe16(bytes, dataStart + 4);
                    }

                    break;

                case "ANMF":
                    animationFrames++;
                    if (chunkLength >= 16)
                    {
                        animationDurationMs += ReadLe24(bytes, dataStart + 12);
                    }

                    break;

                case "ICCP":
                    var iccProfile = Slice(bytes, dataStart, chunkLength);
                    iccBytes = iccProfile.Length;
                    AddIccProfile(iccProfile, snapshot);
                    break;

                case "XMP ":
                    var xmpPacket = Slice(bytes, dataStart, chunkLength);
                    xmpBytes = xmpPacket.Length;
                    AddXmpXml(xmpPacket, snapshot);
                    break;

                case "EXIF":
                    exifBytes = chunkLength;
                    break;
            }

            position = dataStart + chunkLength + (chunkLength & 1);
        }

        var alpha = losslessAlpha || vp8xAlpha || hasAlphaChunk
            ? "Yes"
            : encoding.StartsWith("Lossy", StringComparison.Ordinal) ? "No" : "";

        AddFormatRow(snapshot, "WebP chunks", SummarizeSequence(chunkNames));
        AddFormatRow(snapshot, "Encoding", encoding);
        AddFormatRow(snapshot, "Dimensions", dimensions);
        AddFormatRow(snapshot, "Canvas", canvas);
        AddFormatRow(snapshot, "Extended features", hasExtended ? (features.Length > 0 ? features : "None set") : "");
        AddFormatRow(snapshot, "VP8 profile", vp8Profile >= 0 ? "Profile " + vp8Profile.ToString(CultureInfo.InvariantCulture) : "");
        AddFormatRow(snapshot, "Alpha channel", alpha);
        AddFormatRow(snapshot, "Animation frames", animationFrames > 0 ? animationFrames.ToString(CultureInfo.InvariantCulture) : "");
        AddFormatRow(snapshot, "Animation duration", animationDurationMs > 0 ? string.Create(CultureInfo.InvariantCulture, $"{animationDurationMs / 1000.0:0.###} s ({animationDurationMs} ms)") : "");
        AddFormatRow(snapshot, "Animation loop count", hasAnimationControl ? (animationLoop == 0 ? "Forever (0)" : animationLoop.ToString(CultureInfo.InvariantCulture)) : "");
        AddFormatRow(snapshot, "Animation background", background);
        AddFormatRow(snapshot, "ICC profile", FormatBytes(iccBytes));
        AddFormatRow(snapshot, "EXIF block", FormatBytes(exifBytes));
        AddFormatRow(snapshot, "XMP packet", FormatBytes(xmpBytes));
    }

    // =====================================================================
    // GIF: screen descriptor, frames, loop count, comments and XMP
    // =====================================================================

    private static void ReadGif(string path, MediaMetadataSnapshot snapshot)
    {
        var bytes = ReadFileBytes(path, 256 * 1024 * 1024);
        if (bytes is null || bytes.Length < 13 || Ascii(bytes, 0, 3) != "GIF")
        {
            return;
        }

        var version = Ascii(bytes, 3, 3);
        var screenWidth = ReadLe16(bytes, 6);
        var screenHeight = ReadLe16(bytes, 8);
        var packed = bytes[10];
        var hasGlobalTable = (packed & 0x80) != 0;
        var globalColors = hasGlobalTable ? 1 << ((packed & 0x07) + 1) : 0;
        var colorResolution = ((packed >> 4) & 0x07) + 1;
        var backgroundIndex = bytes[11];
        var aspect = bytes[12];
        var position = 13 + (hasGlobalTable ? globalColors * 3 : 0);
        var frames = new List<(int Delay, bool Interlaced)>();
        var pendingDelay = 0;
        var hasLoop = false;
        var loopCount = 0;
        var apps = new List<string>();
        var comments = new List<string>();
        var localColorTables = 0;
        byte[]? xmp = null;
        long totalDelay = 0;
        var anyInterlaced = false;

        while (position < bytes.Length)
        {
            var block = bytes[position++];
            if (block == 0x3B)
            {
                break;
            }

            if (block == 0x21)
            {
                if (position >= bytes.Length)
                {
                    break;
                }

                var label = bytes[position++];
                if (label == 0xFF)
                {
                    if (position >= bytes.Length)
                    {
                        break;
                    }

                    var idLength = bytes[position++];
                    if (idLength == 0 || position + idLength > bytes.Length)
                    {
                        break;
                    }

                    var appId = Encoding.ASCII.GetString(bytes, position, idLength);
                    position += idLength;
                    var data = ReadGifSubBlocks(bytes, ref position, 4 * 1024 * 1024);
                    if (appId.StartsWith("NETSCAPE2.0", StringComparison.OrdinalIgnoreCase) ||
                        appId.StartsWith("ANIMEXTS1.0", StringComparison.OrdinalIgnoreCase))
                    {
                        if (data is { Length: >= 3 } && data[0] == 1)
                        {
                            loopCount = data[1] | (data[2] << 8);
                            hasLoop = true;
                        }
                    }
                    else if (appId.StartsWith("XMP Data", StringComparison.OrdinalIgnoreCase))
                    {
                        if (data is { Length: > 0 })
                        {
                            xmp = data;
                        }
                    }
                    else
                    {
                        var name = appId.Trim().TrimEnd('\0');
                        if (name.Length > 0 && !apps.Contains(name))
                        {
                            apps.Add(name);
                        }
                    }
                }
                else if (label == 0xF9)
                {
                    var data = ReadGifSubBlocks(bytes, ref position, 64);
                    if (data is { Length: >= 3 })
                    {
                        pendingDelay = data[1] | (data[2] << 8);
                    }
                }
                else if (label == 0xFE)
                {
                    var data = ReadGifSubBlocks(bytes, ref position, 1024 * 1024);
                    var text = data is null ? "" : DecodeText(data, false);
                    if (text.Length > 0)
                    {
                        comments.Add(text);
                    }
                }
                else
                {
                    ReadGifSubBlocks(bytes, ref position, 1024 * 1024);
                }
            }
            else if (block == 0x2C)
            {
                if (position + 9 > bytes.Length)
                {
                    break;
                }

                var framePacked = bytes[position + 8];
                var localTable = (framePacked & 0x80) != 0 ? 3 * (1 << ((framePacked & 0x07) + 1)) : 0;
                if (localTable > 0)
                {
                    localColorTables++;
                }

                var interlaced = (framePacked & 0x40) != 0;
                position += 9 + localTable;
                if (position >= bytes.Length)
                {
                    break;
                }

                position++;
                ReadGifSubBlocks(bytes, ref position, 1024 * 1024);
                frames.Add((pendingDelay, interlaced));
                totalDelay += pendingDelay;
                pendingDelay = 0;
                if (interlaced)
                {
                    anyInterlaced = true;
                }
            }
            else
            {
                break;
            }
        }

        if (xmp is not null)
        {
            AddXmpXml(xmp, snapshot);
        }

        AddFormatRow(snapshot, "GIF version", version);
        AddFormatRow(snapshot, "Canvas", $"{screenWidth} x {screenHeight}");
        AddFormatRow(snapshot, "Global color table", hasGlobalTable ? $"{globalColors} colors" : "None");
        AddFormatRow(snapshot, "Local color tables", localColorTables > 0 ? localColorTables.ToString(CultureInfo.InvariantCulture) : "");
        AddFormatRow(snapshot, "Color resolution", colorResolution + " bits per primary");
        AddFormatRow(snapshot, "Background color index", backgroundIndex.ToString(CultureInfo.InvariantCulture));
        AddFormatRow(snapshot, "Pixel aspect ratio", aspect == 0 ? "1:1 (none)" : string.Create(CultureInfo.InvariantCulture, $"{(aspect + 15) / 64.0:0.###}:1"));
        AddFormatRow(snapshot, "Frame count", frames.Count > 0 ? frames.Count.ToString(CultureInfo.InvariantCulture) : "");
        AddFormatRow(snapshot, "Interlaced frames", frames.Count > 0 ? (anyInterlaced ? $"Yes ({frames.Count(frame => frame.Interlaced)} of {frames.Count})" : "No") : "");
        AddFormatRow(snapshot, "Total frame delay", totalDelay > 0 ? string.Create(CultureInfo.InvariantCulture, $"{totalDelay / 100.0:0.##} s ({totalDelay * 10} ms)") : "");
        AddFormatRow(snapshot, "Loop count", hasLoop ? (loopCount == 0 ? "Forever (0)" : loopCount.ToString(CultureInfo.InvariantCulture)) : "");
        AddFormatRow(snapshot, "Application extensions", apps.Count > 0 ? string.Join(", ", apps) : "");
        AddFormatRow(snapshot, "Comments", comments.Count > 0 ? string.Join("\n", comments) : "");
    }

    private static byte[]? ReadGifSubBlocks(byte[] bytes, ref int position, int maxBytes)
    {
        using var buffer = new MemoryStream();
        while (position < bytes.Length)
        {
            var size = bytes[position++];
            if (size == 0)
            {
                break;
            }

            if (position + size > bytes.Length)
            {
                position = bytes.Length;
                break;
            }

            if (buffer.Length + size <= maxBytes)
            {
                buffer.Write(bytes, position, size);
            }

            position += size;
        }

        return buffer.Length > 0 ? buffer.ToArray() : null;
    }

    // =====================================================================
    // BMP: DIB header, compression, resolution, palette and colour masks
    // =====================================================================

    private static void ReadBmp(string path, MediaMetadataSnapshot snapshot)
    {
        var bytes = ReadFileBytes(path, 128 * 1024 * 1024);
        if (bytes is null || bytes.Length < 26 || bytes[0] != (byte)'B' || bytes[1] != (byte)'M')
        {
            return;
        }

        var dibSize = ReadLe32(bytes, 14);
        if (dibSize < 12 || 14 + dibSize > bytes.Length)
        {
            return;
        }

        long width;
        long height;
        long planes;
        long bitCount;
        long compression = 0;
        long imageSize = 0;
        long colorsUsed = 0;
        long importantColors = 0;
        long xPixelsPerMeter = 0;
        long yPixelsPerMeter = 0;
        var topDown = false;

        if (dibSize == 12)
        {
            width = ReadLe16(bytes, 18);
            height = ReadLe16(bytes, 20);
            planes = ReadLe16(bytes, 22);
            bitCount = ReadLe16(bytes, 24);
        }
        else if (dibSize >= 40)
        {
            width = unchecked((int)ReadLe32(bytes, 18));
            height = unchecked((int)ReadLe32(bytes, 22));
            planes = ReadLe16(bytes, 26);
            bitCount = ReadLe16(bytes, 28);
            compression = ReadLe32(bytes, 30);
            imageSize = ReadLe32(bytes, 34);
            xPixelsPerMeter = unchecked((int)ReadLe32(bytes, 38));
            yPixelsPerMeter = unchecked((int)ReadLe32(bytes, 42));
            colorsUsed = ReadLe32(bytes, 46);
            importantColors = ReadLe32(bytes, 50);
            if (height < 0)
            {
                topDown = true;
                height = -height;
            }
        }
        else
        {
            return;
        }

        if (width < 0)
        {
            width = -width;
        }

        var headerName = dibSize switch
        {
            12 => "BITMAPCOREHEADER (12 bytes)",
            40 => "BITMAPINFOHEADER (40 bytes)",
            52 => "BITMAPV2INFOHEADER (52 bytes)",
            56 => "BITMAPV3INFOHEADER (56 bytes)",
            108 => "BITMAPV4HEADER (108 bytes)",
            124 => "BITMAPV5HEADER (124 bytes)",
            _ => dibSize.ToString(CultureInfo.InvariantCulture) + " bytes"
        };
        var compressionName = compression switch
        {
            0 => "None (BI_RGB)",
            1 => "RLE8 (BI_RLE8)",
            2 => "RLE4 (BI_RLE4)",
            3 => "Bit fields (BI_BITFIELDS)",
            4 => "JPEG (BI_JPEG)",
            5 => "PNG (BI_PNG)",
            6 => "Alpha bit fields (BI_ALPHABITFIELDS)",
            11 => "CMYK (BI_CMYK)",
            12 => "CMYK RLE8 (BI_CMYKRLE8)",
            13 => "CMYK RLE4 (BI_CMYKRLE4)",
            _ => "Compression " + compression.ToString(CultureInfo.InvariantCulture)
        };
        var pixelOffset = ReadLe32(bytes, 10);
        var palette = "";
        if (bitCount <= 8)
        {
            palette = (colorsUsed > 0 ? colorsUsed : 1 << (int)bitCount).ToString("N0", CultureInfo.InvariantCulture) + " colors";
        }
        else if (colorsUsed > 0)
        {
            palette = colorsUsed.ToString("N0", CultureInfo.InvariantCulture) + " colors";
        }

        var masks = "";
        if (compression is 3 or 6)
        {
            if (dibSize >= 52)
            {
                var red = ReadLe32(bytes, 14 + 40);
                var green = ReadLe32(bytes, 14 + 44);
                var blue = ReadLe32(bytes, 14 + 48);
                var alpha = dibSize >= 56 ? ReadLe32(bytes, 14 + 52) : 0;
                if (red != 0 || green != 0 || blue != 0)
                {
                    masks = string.Create(CultureInfo.InvariantCulture, $"R 0x{red:X8}, G 0x{green:X8}, B 0x{blue:X8}") + (alpha != 0 ? string.Create(CultureInfo.InvariantCulture, $", A 0x{alpha:X8}") : "");
                }
            }
            else if (14 + (int)dibSize + 12 <= bytes.Length)
            {
                var red = ReadLe32(bytes, 14 + (int)dibSize);
                var green = ReadLe32(bytes, 18 + (int)dibSize);
                var blue = ReadLe32(bytes, 22 + (int)dibSize);
                masks = string.Create(CultureInfo.InvariantCulture, $"R 0x{red:X8}, G 0x{green:X8}, B 0x{blue:X8}");
            }
        }

        var resolution = xPixelsPerMeter > 0 && yPixelsPerMeter > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{xPixelsPerMeter * 0.0254:0.##} x {yPixelsPerMeter * 0.0254:0.##} dpi ({xPixelsPerMeter} x {yPixelsPerMeter} pixels per meter)")
            : "";

        AddFormatRow(snapshot, "DIB header", headerName);
        AddFormatRow(snapshot, "Dimensions", $"{width} x {height}");
        AddFormatRow(snapshot, "Bit depth", bitCount + "-bit");
        AddFormatRow(snapshot, "Color planes", planes.ToString(CultureInfo.InvariantCulture));
        AddFormatRow(snapshot, "Compression", compressionName);
        AddFormatRow(snapshot, "Orientation", topDown ? "Top-down" : "Bottom-up");
        AddFormatRow(snapshot, "Palette", palette);
        AddFormatRow(snapshot, "Important colors", importantColors > 0 ? importantColors.ToString("N0", CultureInfo.InvariantCulture) : "");
        AddFormatRow(snapshot, "Color masks", masks);
        AddFormatRow(snapshot, "Resolution", resolution);
        AddFormatRow(snapshot, "Pixel data offset", FormatBytes(pixelOffset));
        AddFormatRow(snapshot, "Image data size", FormatBytes(imageSize));
        AddFormatRow(snapshot, "Header file size", FormatBytes(ReadLe32(bytes, 2)));
    }

    // =====================================================================
    // ICO / CUR: directory of images
    // =====================================================================

    private static void ReadIco(string path, MediaMetadataSnapshot snapshot)
    {
        var bytes = ReadFileBytes(path, 64 * 1024 * 1024);
        if (bytes is null || bytes.Length < 6)
        {
            return;
        }

        var type = ReadLe16(bytes, 2);
        var count = ReadLe16(bytes, 4);
        if (type is not (1 or 2) || count <= 0)
        {
            return;
        }

        var largestArea = 0L;
        var largest = "";
        for (var i = 0; i < count; i++)
        {
            var entry = 6 + i * 16;
            if (entry + 16 > bytes.Length)
            {
                break;
            }

            var width = bytes[entry] == 0 ? 256 : bytes[entry];
            var height = bytes[entry + 1] == 0 ? 256 : bytes[entry + 1];
            var colorCount = bytes[entry + 2];
            var planes = ReadLe16(bytes, entry + 4);
            var bitCount = ReadLe16(bytes, entry + 6);
            var size = ReadLe32(bytes, entry + 8);
            var offset = ReadLe32(bytes, entry + 12);
            var format = "Raw data";
            if (size >= 8 && offset >= 0 && offset + 8 <= bytes.Length)
            {
                var start = (int)offset;
                if (bytes[start] == 0x89 && bytes[start + 1] == 0x50 && bytes[start + 2] == 0x4E && bytes[start + 3] == 0x47)
                {
                    format = "PNG";
                }
                else if (size >= 4)
                {
                    var dibSize = ReadLe32(bytes, start);
                    format = dibSize switch
                    {
                        12 => "BMP (core header)",
                        40 => "BMP (info header)",
                        _ => "BMP"
                    };
                }
            }

            var pieces = new List<string> { $"{width} x {height}" };
            if (bitCount > 0)
            {
                pieces.Add(bitCount + "-bit");
            }

            if (colorCount > 0)
            {
                pieces.Add(colorCount + " palette colors");
            }

            if (planes > 1)
            {
                pieces.Add(planes + " planes");
            }

            pieces.Add(format);
            if (size > 0)
            {
                pieces.Add(FormatBytes(size));
            }

            AddFormatRow(snapshot, "Image " + (i + 1).ToString(CultureInfo.InvariantCulture), string.Join(", ", pieces));
            if ((long)width * height > largestArea)
            {
                largestArea = (long)width * height;
                largest = $"{width} x {height}";
            }
        }

        AddFormatRow(snapshot, "Icon type", type == 1 ? "Icon (ICO)" : "Cursor (CUR)");
        AddFormatRow(snapshot, "Image count", count.ToString(CultureInfo.InvariantCulture));
        AddFormatRow(snapshot, "Largest image", largest);
    }
}
