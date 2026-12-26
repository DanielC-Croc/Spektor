using System.Globalization;
using System.IO;
using System.Text;
using Spektor.Models;

namespace Spektor.Services;

internal static partial class ImageMetadataExtras
{
    // =====================================================================
    // PNG: chunk structure, colour/display chunks, APNG, ICC and XMP
    // =====================================================================

    private static void ReadPng(string path, MediaMetadataSnapshot snapshot, byte[]? fileBytes)
    {
        var bytes = fileBytes ?? ReadFileBytes(path, 512 * 1024 * 1024);
        if (bytes is null || bytes.Length < 8 || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47)
        {
            return;
        }

        var chunkNames = new List<string>();
        var chunkCount = 0;
        var imageDataChunks = 0;
        var interlace = "";
        var pixelDensity = "";
        var gamma = "";
        var renderingIntent = "";
        var chromaticity = "";
        var cicp = "";
        var significantBits = "";
        var transparency = "";
        var lastModified = "";
        var hdrMastering = "";
        var hdrLight = "";
        var apngFrames = 0;
        var apngPlays = 0;
        var hasApngControl = false;
        var frameControlChunks = 0;
        var frameDataChunks = 0;
        var exifBytes = 0;
        var xmpBytes = 0;
        var iccBytes = 0;
        var iccName = "";
        byte[]? iccProfile = null;
        byte[]? xmp = null;
        var colorType = 0;

        long position = 8;
        while (position + 12 <= bytes.Length)
        {
            var length = ReadBe32(bytes, (int)position);
            if (length < 0 || length > int.MaxValue || position + 12 + length > bytes.Length)
            {
                break;
            }

            var dataStart = (int)position + 8;
            var dataLength = (int)length;
            var type = Encoding.ASCII.GetString(bytes, (int)position + 4, 4);
            chunkNames.Add(type);
            chunkCount++;

            switch (type)
            {
                case "IHDR":
                    if (dataLength >= 13)
                    {
                        colorType = bytes[dataStart + 9];
                        interlace = bytes[dataStart + 12] switch
                        {
                            0 => "None (non-interlaced)",
                            1 => "Adam7",
                            var other => "Method " + other
                        };
                    }

                    break;

                case "pHYs":
                    if (dataLength >= 9)
                    {
                        var x = ReadBe32(bytes, dataStart);
                        var y = ReadBe32(bytes, dataStart + 4);
                        var unit = bytes[dataStart + 8];
                        pixelDensity = unit == 1
                            ? string.Create(CultureInfo.InvariantCulture, $"{x:0} x {y:0} pixels per meter ({x * 0.0254:0.##} x {y * 0.0254:0.##} dpi)")
                            : string.Create(CultureInfo.InvariantCulture, $"{x:0} x {y:0} pixels (aspect ratio only)");
                    }

                    break;

                case "gAMA":
                    if (dataLength >= 4)
                    {
                        var value = ReadBe32(bytes, dataStart);
                        if (value > 0)
                        {
                            gamma = ((double)value / 100000.0).ToString("0.#####", CultureInfo.InvariantCulture) + " (file gamma)";
                        }
                    }

                    break;

                case "sRGB":
                    if (dataLength >= 1)
                    {
                        renderingIntent = "sRGB: " + (bytes[dataStart] switch
                        {
                            0 => "perceptual",
                            1 => "relative colorimetric",
                            2 => "saturation",
                            3 => "absolute colorimetric",
                            var other => "intent " + other
                        });
                    }

                    break;

                case "cHRM":
                    if (dataLength >= 32)
                    {
                        var whiteX = ReadBe32(bytes, dataStart) / 100000.0;
                        var whiteY = ReadBe32(bytes, dataStart + 4) / 100000.0;
                        var redX = ReadBe32(bytes, dataStart + 8) / 100000.0;
                        var redY = ReadBe32(bytes, dataStart + 12) / 100000.0;
                        var greenX = ReadBe32(bytes, dataStart + 16) / 100000.0;
                        var greenY = ReadBe32(bytes, dataStart + 20) / 100000.0;
                        var blueX = ReadBe32(bytes, dataStart + 24) / 100000.0;
                        var blueY = ReadBe32(bytes, dataStart + 28) / 100000.0;
                        chromaticity = string.Create(
                            CultureInfo.InvariantCulture,
                            $"White ({whiteX:0.####}, {whiteY:0.####}), Red ({redX:0.####}, {redY:0.####}), Green ({greenX:0.####}, {greenY:0.####}), Blue ({blueX:0.####}, {blueY:0.####})");
                    }

                    break;

                case "cICP":
                    if (dataLength >= 4)
                    {
                        cicp = DescribeCicp(bytes, dataStart);
                    }

                    break;

                case "mDCv":
                    if (dataLength >= 24)
                    {
                        var maxLuminance = ReadBe32(bytes, dataStart + 16) / 10000.0;
                        var minLuminance = ReadBe32(bytes, dataStart + 20) / 10000.0;
                        hdrMastering = string.Create(
                            CultureInfo.InvariantCulture,
                            $"Green ({ReadBe16(bytes, dataStart)}, {ReadBe16(bytes, dataStart + 2)}), Blue ({ReadBe16(bytes, dataStart + 4)}, {ReadBe16(bytes, dataStart + 6)}), Red ({ReadBe16(bytes, dataStart + 8)}, {ReadBe16(bytes, dataStart + 10)}), White ({ReadBe16(bytes, dataStart + 12)}, {ReadBe16(bytes, dataStart + 14)}) in 0.0001 units; max {maxLuminance:0.###} nits, min {minLuminance:0.####} nits");
                    }

                    break;

                case "cLLi":
                    if (dataLength >= 8)
                    {
                        var maxContent = ReadBe32(bytes, dataStart) / 10000.0;
                        var maxFrameAverage = ReadBe32(bytes, dataStart + 4) / 10000.0;
                        hdrLight = string.Create(CultureInfo.InvariantCulture, $"Max content level {maxContent:0.###} nits, max frame-average {maxFrameAverage:0.###} nits");
                    }

                    break;

                case "sBIT":
                    if (dataLength >= 1)
                    {
                        var bits = new List<string>();
                        for (var i = 0; i < Math.Min(dataLength, 4); i++)
                        {
                            bits.Add(bytes[dataStart + i].ToString(CultureInfo.InvariantCulture));
                        }

                        significantBits = string.Join(", ", bits) + " bits per sample";
                    }

                    break;

                case "tRNS":
                    transparency = colorType switch
                    {
                        3 => dataLength + " palette alpha entries",
                        0 when dataLength >= 2 => "Gray color key " + ReadBe16(bytes, dataStart),
                        2 when dataLength >= 6 => string.Create(CultureInfo.InvariantCulture, $"RGB color key ({ReadBe16(bytes, dataStart)}, {ReadBe16(bytes, dataStart + 2)}, {ReadBe16(bytes, dataStart + 4)})"),
                        _ => FormatBytes(dataLength)
                    };
                    break;

                case "tIME":
                    if (dataLength >= 7)
                    {
                        var year = ReadBe16(bytes, dataStart);
                        lastModified = string.Create(
                            CultureInfo.InvariantCulture,
                            $"{year:0000}-{bytes[dataStart + 2]:00}-{bytes[dataStart + 3]:00} {bytes[dataStart + 4]:00}:{bytes[dataStart + 5]:00}:{bytes[dataStart + 6]:00} UTC");
                    }

                    break;

                case "acTL":
                    if (dataLength >= 8)
                    {
                        apngFrames = (int)Math.Min(ReadBe32(bytes, dataStart), int.MaxValue);
                        apngPlays = (int)Math.Min(ReadBe32(bytes, dataStart + 4), int.MaxValue);
                        hasApngControl = true;
                    }

                    break;

                case "fcTL":
                    frameControlChunks++;
                    break;

                case "fdAT":
                    frameDataChunks++;
                    break;

                case "IDAT":
                    imageDataChunks++;
                    break;

                case "eXIf":
                    exifBytes = dataLength;
                    break;

                case "iCCP":
                {
                    var nameEnd = IndexOfByte(bytes, dataStart, dataLength, 0);
                    if (nameEnd > dataStart && nameEnd + 2 <= dataStart + dataLength)
                    {
                        iccName = Encoding.Latin1.GetString(bytes, dataStart, nameEnd - dataStart);
                        var compressedAt = nameEnd + 2;
                        var profile = TryInflate(bytes, compressedAt, dataStart + dataLength - compressedAt, 32 * 1024 * 1024);
                        if (profile is not null)
                        {
                            iccProfile = profile;
                            iccBytes = profile.Length;
                        }
                    }

                    break;
                }

                case "iTXt":
                {
                    var keywordEnd = IndexOfByte(bytes, dataStart, dataLength, 0);
                    if (keywordEnd >= dataStart && keywordEnd + 3 <= dataStart + dataLength)
                    {
                        var keyword = Encoding.Latin1.GetString(bytes, dataStart, keywordEnd - dataStart);
                        if (keyword == "XML:com.adobe.xmp")
                        {
                            var compressionFlag = bytes[keywordEnd + 1];
                            var cursor = keywordEnd + 3;
                            var chunkEnd = dataStart + dataLength;
                            var languageEnd = IndexOfByte(bytes, cursor, chunkEnd - cursor, 0);
                            if (languageEnd >= 0)
                            {
                                cursor = languageEnd + 1;
                                var translatedEnd = IndexOfByte(bytes, cursor, chunkEnd - cursor, 0);
                                if (translatedEnd >= 0)
                                {
                                    cursor = translatedEnd + 1;
                                    var packet = compressionFlag == 1
                                        ? TryInflate(bytes, cursor, chunkEnd - cursor, 64 * 1024 * 1024)
                                        : Slice(bytes, cursor, chunkEnd - cursor);
                                    if (packet is { Length: > 0 })
                                    {
                                        xmp = packet;
                                        xmpBytes = packet.Length;
                                    }
                                }
                            }
                        }
                    }

                    break;
                }

                case "IEND":
                    break;
            }

            if (type == "IEND")
            {
                break;
            }

            position += 12 + length;
        }

        if (iccProfile is not null)
        {
            AddIccProfile(iccProfile, snapshot);
        }

        if (xmp is not null)
        {
            AddXmpXml(xmp, snapshot);
        }

        AddFormatRow(snapshot, "PNG chunks", SummarizeSequence(chunkNames));
        AddFormatRow(snapshot, "Chunk count", chunkCount.ToString(CultureInfo.InvariantCulture));
        AddFormatRow(snapshot, "Interlacing", interlace);
        AddFormatRow(snapshot, "Pixel density", pixelDensity);
        AddFormatRow(snapshot, "Gamma", gamma);
        AddFormatRow(snapshot, "sRGB rendering intent", renderingIntent);
        AddFormatRow(snapshot, "Chromaticity", chromaticity);
        AddFormatRow(snapshot, "CICP color description", cicp);
        AddFormatRow(snapshot, "Significant bits", significantBits);
        AddFormatRow(snapshot, "Transparency", transparency);
        AddFormatRow(snapshot, "Last modified (tIME)", lastModified);
        AddFormatRow(snapshot, "HDR mastering display", hdrMastering);
        AddFormatRow(snapshot, "HDR content light", hdrLight);
        AddFormatRow(snapshot, "Image data chunks", imageDataChunks.ToString(CultureInfo.InvariantCulture));
        AddFormatRow(snapshot, "EXIF block", FormatBytes(exifBytes));
        AddFormatRow(snapshot, "ICC profile", iccBytes > 0 ? (iccName.Length > 0 ? iccName + ", " : "") + FormatBytes(iccBytes) : "");
        AddFormatRow(snapshot, "XMP packet", FormatBytes(xmpBytes));
        if (hasApngControl)
        {
            AddFormatRow(snapshot, "APNG animation", string.Create(
                CultureInfo.InvariantCulture,
                $"{apngFrames} frames, plays: {(apngPlays == 0 ? "forever" : apngPlays.ToString(CultureInfo.InvariantCulture))}"));
            AddFormatRow(snapshot, "APNG frame control chunks", frameControlChunks.ToString(CultureInfo.InvariantCulture));
            AddFormatRow(snapshot, "APNG frame data chunks", frameDataChunks.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static string DescribeCicp(byte[] bytes, int start)
    {
        var primaries = bytes[start];
        var transfer = bytes[start + 1];
        var matrix = bytes[start + 2];
        var range = bytes[start + 3];
        var primariesText = primaries switch
        {
            1 => "BT.709 / sRGB primaries",
            4 => "BT.470 System M primaries",
            5 => "BT.470 System B/G primaries",
            6 => "SMPTE 170M (BT.601 525) primaries",
            7 => "SMPTE 240M primaries",
            8 => "Generic film primaries",
            9 => "BT.2020 primaries",
            10 => "XYZ primaries",
            11 => "SMPTE RP 431 (DCI-P3) primaries",
            12 => "SMPTE EG 432 (Display P3) primaries",
            22 => "EBU Tech 3213 primaries",
            _ => "Primaries " + primaries
        };
        var transferText = transfer switch
        {
            1 => "BT.709 transfer",
            4 => "gamma 2.2 transfer",
            5 => "gamma 2.8 transfer",
            8 => "linear transfer",
            13 => "sRGB transfer",
            14 => "gamma 1.8 transfer",
            16 => "PQ (SMPTE ST 2084) transfer",
            17 => "SMPTE 428 transfer",
            18 => "HLG transfer",
            _ => "Transfer " + transfer
        };
        var matrixText = matrix switch
        {
            0 => "RGB matrix",
            1 => "BT.709 YCbCr matrix",
            4 => "FCC YCbCr matrix",
            5 => "BT.470 System B/G YCbCr matrix",
            6 => "BT.601 YCbCr matrix",
            7 => "SMPTE 240M YCbCr matrix",
            8 => "YCgCo matrix",
            9 => "BT.2020 non-constant luminance matrix",
            10 => "BT.2020 constant luminance matrix",
            _ => "Matrix " + matrix
        };
        var rangeText = range switch
        {
            0 => "narrow range",
            1 => "full range",
            _ => "range " + range
        };
        return $"{primariesText}, {transferText}, {matrixText}, {rangeText}";
    }
}
