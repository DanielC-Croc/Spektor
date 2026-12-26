using System.Globalization;
using System.IO;
using System.Text;
using Spektor.Models;

namespace Spektor.Services;

internal static partial class ImageMetadataExtras
{
    private sealed class PhotoshopInfo
    {
        public byte[]? Iptc { get; set; }
        public byte[]? Xmp { get; set; }
        public byte[]? Icc { get; set; }
        public List<string> ResourceNames { get; } = new();
        public string Resolution { get; set; } = "";
    }

    // =====================================================================
    // Photoshop image resources (JPEG APP13 "Photoshop 3.0" block)
    // =====================================================================

    private static PhotoshopInfo ParsePhotoshopResources(byte[] bytes, int start, int length)
    {
        var info = new PhotoshopInfo();
        var position = Math.Max(0, start);
        var end = Math.Min(bytes.Length, start + Math.Max(0, length));
        while (position + 12 <= end)
        {
            var signature = Ascii(bytes, position, 4);
            if (signature is not ("8BIM" or "MeSa" or "PHUT" or "AgHg" or "DCSR"))
            {
                position++;
                continue;
            }

            var id = ReadBe16(bytes, position + 4);
            position += 6;
            if (position >= end)
            {
                break;
            }

            var nameLength = bytes[position];
            position += 1 + nameLength;
            if (((1 + nameLength) & 1) != 0)
            {
                position++;
            }

            if (position + 4 > end)
            {
                break;
            }

            var size = ReadBe32(bytes, position);
            position += 4;
            if (size < 0 || position + size > end)
            {
                break;
            }

            var dataStart = position;
            var dataSize = (int)size;
            var name = PhotoshopResourceName(id);
            if (name.Length > 0 && !info.ResourceNames.Contains(name))
            {
                info.ResourceNames.Add(name);
            }

            switch (id)
            {
                case 0x0404 when dataSize > 0:
                    if (info.Iptc is null)
                    {
                        info.Iptc = Slice(bytes, dataStart, dataSize);
                    }

                    break;
                case 0x0424 when dataSize > 0:
                    if (info.Xmp is null)
                    {
                        info.Xmp = Slice(bytes, dataStart, dataSize);
                    }

                    break;
                case 0x040F when dataSize > 0:
                    if (info.Icc is null)
                    {
                        info.Icc = Slice(bytes, dataStart, dataSize);
                    }

                    break;
                case 0x03ED when dataSize >= 16:
                    var horizontal = ReadBe32(bytes, dataStart) / 65536.0;
                    var horizontalUnit = ReadBe16(bytes, dataStart + 4);
                    var vertical = ReadBe32(bytes, dataStart + 8) / 65536.0;
                    if (double.IsFinite(horizontal) && double.IsFinite(vertical) && horizontal > 0 && vertical > 0)
                    {
                        var unit = horizontalUnit switch { 1 => "px/in", 2 => "px/cm", _ => "pixels" };
                        info.Resolution = string.Create(CultureInfo.InvariantCulture, $"{horizontal:0.##} x {vertical:0.##} {unit}");
                    }

                    break;
            }

            position = dataStart + dataSize;
            if ((dataSize & 1) != 0)
            {
                position++;
            }
        }

        return info;
    }

    private static string PhotoshopResourceName(int id) => id switch
    {
        0x03E8 => "Obsolete resource",
        0x03ED => "Resolution info",
        0x03EE => "Alpha channel names",
        0x03F0 => "Caption digest",
        0x0404 => "IPTC-NAA",
        0x0408 => "JPEG quality",
        0x0409 => "Thumbnail (old)",
        0x040A => "Copyright flag",
        0x040B => "URL",
        0x040C => "Thumbnail",
        0x040D => "Global angle",
        0x040F => "ICC profile",
        0x041A => "Slices",
        0x041E => "URL list",
        0x0421 => "Version info",
        0x0424 => "XMP",
        0x0425 => "Caption digest",
        0x0426 => "Print scale",
        0x0428 => "Pixel aspect ratio",
        0x043A => "Print flags",
        _ => ""
    };

    // =====================================================================
    // IPTC-IIM datasets (0x1C marker records)
    // =====================================================================

    /// <summary>Adds IPTC-IIM caption, credit, keyword and location fields as read-only rows.</summary>
    internal static void AddIptc(byte[]? bytes, MediaMetadataSnapshot snapshot)
    {
        if (bytes is null || bytes.Length < 5)
        {
            return;
        }

        var records = new List<MetadataTag>();
        var utf8 = false;
        var sublocation = "";
        var city = "";
        var state = "";
        var country = "";
        var position = 0;

        void AddRecord(string key, string value)
        {
            var cleanKey = key.Trim();
            var text = value.Trim();
            if (cleanKey.Length == 0 || text.Length == 0)
            {
                return;
            }

            var existing = records.FirstOrDefault(row => row.Key.Equals(cleanKey, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                records.Add(new MetadataTag { Key = cleanKey, Value = text });
            }
            else if (!existing.Value.Equals(text, StringComparison.OrdinalIgnoreCase))
            {
                existing.Value += ", " + text;
            }
        }

        while (position + 5 <= bytes.Length)
        {
            if (bytes[position] != 0x1C)
            {
                position++;
                continue;
            }

            var record = bytes[position + 1];
            var dataset = bytes[position + 2];
            long dataLength = (bytes[position + 3] << 8) | bytes[position + 4];
            position += 5;
            if ((dataLength & 0x8000) != 0)
            {
                var lengthBytes = (int)(dataLength & 0x7FFF);
                if (lengthBytes <= 0 || lengthBytes > 4 || position + lengthBytes > bytes.Length)
                {
                    break;
                }

                dataLength = 0;
                for (var i = 0; i < lengthBytes; i++)
                {
                    dataLength = (dataLength << 8) | bytes[position + i];
                }

                position += lengthBytes;
            }

            if (dataLength < 0 || dataLength > bytes.Length - position)
            {
                break;
            }

            var data = Slice(bytes, position, (int)dataLength);
            position += (int)dataLength;
            if (record == 1 && dataset == 90)
            {
                // Coded character set: ESC % G means UTF-8.
                if (data.Length >= 3 && data[0] == 0x1B && data[1] == 0x25 && data[2] == 0x47)
                {
                    utf8 = true;
                }

                continue;
            }

            if (record == 1 && dataset == 0)
            {
                continue;
            }

            var name = IptcName(record, dataset);
            if (name.Length == 0)
            {
                if (!IsPrintableData(data))
                {
                    continue;
                }

                name = string.Create(CultureInfo.InvariantCulture, $"Record {record}, dataset {dataset}");
            }

            if (name is "Rasterized caption" or "Object preview data" or "Subfile")
            {
                AddRecord(name, FormatBytes(data.Length) + " (binary)");
                continue;
            }

            var text = DecodeText(data, utf8);
            if (text.Length == 0)
            {
                continue;
            }

            AddRecord(name, text);
            if (record == 2)
            {
                switch (dataset)
                {
                    case 90:
                        city = FirstNonEmpty(city, text);
                        break;
                    case 92:
                        sublocation = FirstNonEmpty(sublocation, text);
                        break;
                    case 95:
                        state = FirstNonEmpty(state, text);
                        break;
                    case 101:
                        country = FirstNonEmpty(country, text);
                        break;
                }
            }
        }

        if (records.Count == 0)
        {
            return;
        }

        var section = MediaMetadataService.GetOrAddSection(
            snapshot,
            "IPTC",
            MediaMetadataService.IptcSectionOrder,
            "IPTC-IIM fields stored in the file (captions, credits, keywords, location).");
        foreach (var row in records)
        {
            MediaMetadataService.AddSectionRow(section, row.Key, row.Value);
        }

        AddPlaceRows(snapshot, sublocation, city, state, country);
    }

    private static bool IsPrintableData(byte[] data)
    {
        if (data.Length == 0)
        {
            return false;
        }

        var printable = 0;
        foreach (var value in data)
        {
            if (value >= 0x20 || value is 9 or 10 or 13)
            {
                printable++;
            }
            else if (value == 0)
            {
                continue;
            }
            else
            {
                return false;
            }
        }

        return printable > 0;
    }

    private static string IptcName(int record, int dataset)
    {
        if (record == 2)
        {
            return dataset switch
            {
                0 => "Record version",
                3 => "Object type reference",
                4 => "Object attribute reference",
                5 => "Object name (title)",
                7 => "Edit status",
                8 => "Editorial update",
                10 => "Urgency",
                12 => "Subject reference",
                15 => "Category",
                20 => "Supplemental category",
                22 => "Fixture identifier",
                25 => "Keywords",
                26 => "Content location code",
                27 => "Content location name",
                30 => "Release date",
                35 => "Release time",
                37 => "Expiration date",
                38 => "Expiration time",
                40 => "Special instructions",
                42 => "Action advised",
                45 => "Reference service",
                47 => "Reference date",
                50 => "Reference number",
                55 => "Date created",
                60 => "Time created",
                62 => "Digital creation date",
                63 => "Digital creation time",
                65 => "Originating program",
                70 => "Program version",
                75 => "Object cycle",
                80 => "By-line (author)",
                85 => "By-line title",
                90 => "City",
                92 => "Sub-location",
                95 => "Province / State",
                100 => "Country code",
                101 => "Country name",
                103 => "Original transmission reference",
                105 => "Headline",
                110 => "Credit",
                115 => "Source",
                116 => "Copyright notice",
                118 => "Contact",
                120 => "Caption / Abstract",
                122 => "Writer / Editor",
                125 => "Rasterized caption",
                130 => "Image type",
                131 => "Image orientation",
                135 => "Language identifier",
                150 => "Audio type",
                151 => "Audio sampling rate",
                152 => "Audio sampling resolution",
                153 => "Audio duration",
                154 => "Audio outcue",
                184 => "Job ID",
                185 => "Master document ID",
                186 => "Short document ID",
                187 => "Unique document ID",
                188 => "Owner ID",
                200 => "Object preview format",
                201 => "Object preview format version",
                202 => "Object preview data",
                221 => "Preview color space",
                _ => ""
            };
        }

        if (record == 1)
        {
            return dataset switch
            {
                5 => "Destination",
                20 => "File format",
                22 => "File format version",
                30 => "Service identifier",
                40 => "Envelope number",
                50 => "Product ID",
                60 => "Envelope priority",
                70 => "Date sent",
                80 => "Time sent",
                100 => "Unique name of object",
                120 => "ARM identifier",
                122 => "ARM version",
                _ => ""
            };
        }

        return (record, dataset) switch
        {
            (7, 10) => "Size mode",
            (7, 20) => "Max subfile size",
            (7, 90) => "Object data size announced",
            (7, 95) => "Maximum object data size",
            (8, 10) => "Subfile",
            (9, 10) => "Confirmed object data size",
            _ => ""
        };
    }

    // =====================================================================
    // ICC color profiles
    // =====================================================================

    /// <summary>Adds ICC profile header and description rows as read-only "Color profile" rows.</summary>
    internal static void AddIccProfile(byte[]? bytes, MediaMetadataSnapshot snapshot)
    {
        if (bytes is null || bytes.Length < 132 || Ascii(bytes, 36, 4) != "acsp")
        {
            return;
        }

        MetadataSection? section = null;

        void Add(string key, string value)
        {
            var text = (value ?? "").Trim();
            if (text.Length == 0)
            {
                return;
            }

            section ??= MediaMetadataService.GetOrAddSection(
                snapshot,
                "Color profile",
                MediaMetadataService.IccSectionOrder,
                "ICC color profile embedded in the file.");
            MediaMetadataService.AddSectionRow(section, key, text);
        }

        Add("ICC version", string.Create(CultureInfo.InvariantCulture, $"{bytes[8]}.{bytes[9] >> 4}.{bytes[9] & 0x0F}"));
        Add("Profile class", IccDeviceClass(Ascii(bytes, 12, 4)));
        Add("Profile color space", IccColorSpace(Ascii(bytes, 16, 4)));
        Add("Connection space", IccColorSpace(Ascii(bytes, 20, 4)));

        var year = ReadBe16(bytes, 24);
        var month = ReadBe16(bytes, 26);
        var day = ReadBe16(bytes, 28);
        var hour = ReadBe16(bytes, 30);
        var minute = ReadBe16(bytes, 32);
        var second = ReadBe16(bytes, 34);
        if (year is >= 1990 and <= 2100 && month is >= 1 and <= 12 && day is >= 1 and <= 31 && hour <= 23 && minute <= 59 && second <= 60)
        {
            Add("Created", string.Create(CultureInfo.InvariantCulture, $"{year:0000}-{month:00}-{day:00} {hour:00}:{minute:00}:{second:00}"));
        }

        Add("Declared size", FormatBytes(ReadBe32(bytes, 0)));

        var platform = Ascii(bytes, 40, 4);
        Add("Platform", platform switch
        {
            "MSFT" => "Microsoft Windows",
            "APPL" => "Apple macOS",
            "SGI " => "Silicon Graphics",
            "*nix" => "Unix / Linux",
            _ => platform
        });

        var cmm = Ascii(bytes, 4, 4);
        Add("CMM", cmm switch
        {
            "appl" => "Apple",
            "ADBE" => "Adobe",
            "MSFT" => "Microsoft",
            "lcms" => "Little CMS",
            "argl" => "Argyll CMS",
            "Lino" => "Linotype",
            "HDM " => "Heidelberg",
            "ECI " => "ECI",
            "ACMS" => "Agfa",
            _ => cmm
        });

        var manufacturer = Ascii(bytes, 48, 4);
        if (IsPrintableAscii(manufacturer))
        {
            Add("Header manufacturer", manufacturer);
        }

        var flags = ReadBe32(bytes, 44);
        var flagParts = new List<string>();
        if ((flags & 1) != 0)
        {
            flagParts.Add("Embedded");
        }

        if ((flags & 2) != 0)
        {
            flagParts.Add("cannot be used independently");
        }

        Add("Profile flags", string.Join(", ", flagParts));

        var renderingIntent = ReadBe32(bytes, 64);
        Add("Rendering intent", renderingIntent switch
        {
            0 => "Perceptual",
            1 => "Relative colorimetric",
            2 => "Saturation",
            3 => "Absolute colorimetric",
            _ => ""
        });

        var illuminantX = ReadS15Fixed16(bytes, 68);
        var illuminantY = ReadS15Fixed16(bytes, 72);
        var illuminantZ = ReadS15Fixed16(bytes, 76);
        if (illuminantX != 0 || illuminantY != 0 || illuminantZ != 0)
        {
            var name = Math.Abs(illuminantX - 0.9642) < 0.002 && Math.Abs(illuminantY - 1.0) < 0.002 && Math.Abs(illuminantZ - 0.8249) < 0.002
                ? "D50"
                : "";
            Add("Illuminant", string.Create(CultureInfo.InvariantCulture, $"{illuminantX:0.0000}, {illuminantY:0.0000}, {illuminantZ:0.0000}{(name.Length > 0 ? " (" + name + ")" : "")}"));
        }

        var hasProfileId = false;
        for (var i = 84; i < 100; i++)
        {
            if (bytes[i] != 0)
            {
                hasProfileId = true;
                break;
            }
        }

        if (hasProfileId)
        {
            Add("Profile ID", Convert.ToHexString(bytes.AsSpan(84, 16)));
        }

        var tagCount = ReadBe32(bytes, 128);
        if (tagCount > 0 && tagCount <= 1000 && 132 + tagCount * 12 <= bytes.Length)
        {
            Add("Tag count", tagCount.ToString(CultureInfo.InvariantCulture));
            var signatures = new List<string>();
            for (var i = 0; i < tagCount; i++)
            {
                var entry = 132 + (int)i * 12;
                var signature = Ascii(bytes, entry, 4);
                var offset = ReadBe32(bytes, entry + 4);
                var size = ReadBe32(bytes, entry + 8);
                if (signature.Length > 0 && !signatures.Contains(signature))
                {
                    signatures.Add(signature);
                }

                if (size < 12 || offset < 0 || offset + size > bytes.Length)
                {
                    continue;
                }

                var text = ReadIccTagText(bytes, (int)offset, (int)size);
                if (text.Length == 0)
                {
                    continue;
                }

                switch (signature)
                {
                    case "desc":
                        Add("Profile description", text);
                        break;
                    case "cprt":
                        Add("Copyright", text);
                        break;
                    case "dmnd":
                        Add("Device manufacturer", text);
                        break;
                    case "dmdd":
                        Add("Device model", text);
                        break;
                    case "tech":
                        Add("Technology", text);
                        break;
                }
            }

            Add("Tag signatures", string.Join(", ", signatures));
        }
    }

    private static string ReadIccTagText(byte[] bytes, int offset, int size)
    {
        if (size < 12 || offset < 0 || offset + size > bytes.Length)
        {
            return "";
        }

        var type = Ascii(bytes, offset, 4);
        switch (type)
        {
            case "desc":
            {
                var count = (int)Math.Min(ReadBe32(bytes, offset + 8), 4096);
                if (count <= 0 || offset + 12 + count > bytes.Length)
                {
                    return "";
                }

                return Encoding.Latin1.GetString(bytes, offset + 12, count).Trim('\0', ' ').Trim();
            }

            case "mluc":
            {
                var count = (int)Math.Min(ReadBe32(bytes, offset + 8), 64);
                var recordSize = (int)Math.Min(ReadBe32(bytes, offset + 12), 4096);
                if (count <= 0 || recordSize < 12)
                {
                    return "";
                }

                var best = "";
                for (var i = 0; i < count; i++)
                {
                    var record = offset + 16 + i * recordSize;
                    if (record + 12 > offset + size || record + 12 > bytes.Length)
                    {
                        break;
                    }

                    var length = (int)Math.Min(ReadBe32(bytes, record + 4), 65536);
                    var relative = ReadBe32(bytes, record + 8);
                    if (length <= 0 || relative < 0 || relative + length > size || offset + relative + length > bytes.Length)
                    {
                        continue;
                    }

                    var textOffset = offset + (int)relative;
                    var text = Encoding.BigEndianUnicode.GetString(bytes, textOffset, length - length % 2).Trim('\0', ' ').Trim();
                    if (text.Length == 0)
                    {
                        continue;
                    }

                    var language = Ascii(bytes, record, 2).ToLowerInvariant();
                    if (language == "en")
                    {
                        return text;
                    }

                    if (best.Length == 0)
                    {
                        best = text;
                    }
                }

                return best;
            }

            case "text":
                return size > 8
                    ? Encoding.Latin1.GetString(bytes, offset + 8, size - 8).Trim('\0', ' ').Trim()
                    : "";
            case "sig ":
                return Ascii(bytes, offset + 8, 4);
            default:
                return "";
        }
    }

    private static string IccDeviceClass(string signature) => signature switch
    {
        "scnr" => "Input device (scanner or camera)",
        "mntr" => "Display device",
        "prtr" => "Output device (printer)",
        "link" => "Device link",
        "spac" => "Color space conversion",
        "abst" => "Abstract profile",
        "nmcl" => "Named color profile",
        _ => signature
    };

    private static string IccColorSpace(string signature) => signature.Trim() switch
    {
        "RGB" => "RGB",
        "GRAY" => "Grayscale",
        "CMYK" => "CMYK",
        "CMY" => "CMY",
        "Lab" => "CIELAB",
        "XYZ" => "XYZ",
        "YCbCr" => "YCbCr",
        "HSV" => "HSV",
        "HLS" => "HLS",
        "" => "",
        var other => other
    };

    private static bool IsPrintableAscii(string text) =>
        text.Length > 0 && text.All(character => character is >= ' ' and <= '~');

    private static double ReadS15Fixed16(byte[] bytes, int offset) =>
        unchecked((int)ReadBe32(bytes, offset)) / 65536.0;
}
