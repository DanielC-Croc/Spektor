using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Spektor.Models;

namespace Spektor.Services;

internal static partial class ImageMetadataExtras
{
    private const string RdfNamespace = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private const string XmlNamespace = "http://www.w3.org/XML/1998/namespace";

    private static readonly Dictionary<string, string> XmpPrefixes = new(StringComparer.Ordinal)
    {
        ["adobe:ns:meta/"] = "x",
        [RdfNamespace] = "rdf",
        ["http://ns.adobe.com/xap/1.0/"] = "xmp",
        ["http://ns.adobe.com/xap/1.0/rights/"] = "xmpRights",
        ["http://ns.adobe.com/xap/1.0/mm/"] = "xmpMM",
        ["http://ns.adobe.com/xap/1.0/bj/"] = "xmpBJ",
        ["http://ns.adobe.com/xap/1.0/t/pg/"] = "xmpTPg",
        ["http://ns.adobe.com/xap/1.0/g/"] = "xmpG",
        ["http://ns.adobe.com/xap/1.0/g/img/"] = "xmpGImg",
        ["http://ns.adobe.com/xap/1.0/sType/ResourceEvent#"] = "stEvt",
        ["http://ns.adobe.com/xap/1.0/sType/ResourceRef#"] = "stRef",
        ["http://ns.adobe.com/xap/1.0/sType/Version#"] = "stVer",
        ["http://ns.adobe.com/xap/1.0/sType/Job#"] = "stJob",
        ["http://ns.adobe.com/xap/1.0/sType/Dimensions#"] = "stDim",
        ["http://ns.adobe.com/xap/1.0/sType/Font#"] = "stFnt",
        ["http://ns.adobe.com/xap/1.0/sType/ManifestItem#"] = "stMfs",
        ["http://ns.adobe.com/xap/1.0/sType/Graphic#"] = "stGraphic",
        ["http://purl.org/dc/elements/1.1/"] = "dc",
        ["http://purl.org/dc/terms/"] = "dcterms",
        ["http://purl.org/dc/dcmitype/"] = "dcmitype",
        ["http://ns.adobe.com/exif/1.0/"] = "exif",
        ["http://ns.adobe.com/exif/1.0/aux/"] = "aux",
        ["http://cipa.jp/exif/1.0/"] = "exifEX",
        ["http://ns.adobe.com/tiff/1.0/"] = "tiff",
        ["http://ns.adobe.com/photoshop/1.0/"] = "photoshop",
        ["http://ns.adobe.com/camera-raw-settings/1.0/"] = "crs",
        ["http://ns.adobe.com/lightroom/1.0/"] = "lr",
        ["http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/"] = "Iptc4xmpCore",
        ["http://iptc.org/std/Iptc4xmpExt/2008-02-29/"] = "Iptc4xmpExt",
        ["http://ns.adobe.com/pdf/1.3/"] = "pdf",
        ["http://ns.adobe.com/xmp/1.0/DynamicMedia/"] = "xmpDM",
        ["http://ns.google.com/photos/1.0/panorama/"] = "GPano",
        ["http://ns.google.com/photos/1.0/depthmap/"] = "GDepth",
        ["http://ns.google.com/photos/1.0/image/"] = "GImage",
        ["http://ns.google.com/photos/1.0/camera/"] = "GCamera",
        ["http://ns.adobe.com/xmp/note/"] = "xmpNote",
        ["http://ns.adobe.com/xmp/Identifier/qual/1.0/"] = "xmpidq"
    };

    /// <summary>Adds all XMP properties as read-only rows, plus location rows from GPS and place fields.</summary>
    internal static void AddXmpXml(byte[]? bytes, MediaMetadataSnapshot snapshot)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return;
        }

        var text = Encoding.UTF8.GetString(bytes).Trim('\uFEFF', '\0', ' ', '\r', '\n', '\t');
        var start = text.IndexOf('<');
        if (start < 0)
        {
            return;
        }

        text = text[start..];
        var packetEnd = text.IndexOf("<?xpacket end", StringComparison.Ordinal);
        if (packetEnd > 0)
        {
            var close = text.IndexOf("?>", packetEnd, StringComparison.Ordinal);
            if (close > 0)
            {
                text = text[..(close + 2)];
            }
        }

        XElement? root;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                IgnoreWhitespace = true,
                CheckCharacters = false,
                ConformanceLevel = ConformanceLevel.Document
            };
            using var stringReader = new StringReader(text);
            using var reader = XmlReader.Create(stringReader, settings);
            if (reader.MoveToContent() != XmlNodeType.Element)
            {
                return;
            }

            root = XNode.ReadFrom(reader) as XElement;
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return;
        }

        if (root is null)
        {
            return;
        }

        var rows = new List<MetadataTag>();
        var rdf = root.DescendantsAndSelf().FirstOrDefault(element =>
            element.Name.LocalName == "RDF" && element.Name.NamespaceName == RdfNamespace);
        if (rdf is not null)
        {
            CollectRdfAttributes(rdf, rows);
            foreach (var child in rdf.Elements())
            {
                if (child.Name.LocalName == "Description")
                {
                    CollectDescription(child, rows);
                }
                else
                {
                    CollectProperty(child, Qualify(child), rows);
                }
            }
        }
        else
        {
            foreach (var description in root.DescendantsAndSelf().Where(element =>
                         element.Name.LocalName == "Description" && element.Name.NamespaceName == RdfNamespace))
            {
                CollectDescription(description, rows);
            }
        }

        if (rows.Count == 0)
        {
            return;
        }

        var section = MediaMetadataService.GetOrAddSection(
            snapshot,
            "XMP",
            MediaMetadataService.XmpSectionOrder,
            "Extensible Metadata Platform packet (Adobe XMP).");
        foreach (var row in rows)
        {
            var existing = section.Rows.FirstOrDefault(item => item.Key.Equals(row.Key, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                MediaMetadataService.AddSectionRow(section, row.Key, row.Value);
            }
            else if (!existing.Value.Equals(row.Value, StringComparison.OrdinalIgnoreCase) &&
                     !existing.Value.Contains(row.Value, StringComparison.OrdinalIgnoreCase))
            {
                existing.Value += "; " + row.Value;
            }
        }

        ExtractXmpLocation(rows, snapshot);
    }

    private static void CollectRdfAttributes(XElement rdf, List<MetadataTag> rows)
    {
        foreach (var attribute in rdf.Attributes())
        {
            if (attribute.IsNamespaceDeclaration)
            {
                continue;
            }

            if (attribute.Name.NamespaceName == RdfNamespace && attribute.Name.LocalName is "about" or "parseType" or "ID" or "nodeID" or "datatype")
            {
                continue;
            }

            if (attribute.Name.NamespaceName == XmlNamespace && attribute.Name.LocalName == "lang")
            {
                continue;
            }

            AddXmpRow(rows, Qualify(attribute), attribute.Value);
        }
    }

    private static void CollectDescription(XElement description, List<MetadataTag> rows)
    {
        CollectRdfAttributes(description, rows);
        foreach (var child in description.Elements())
        {
            CollectProperty(child, Qualify(child), rows);
        }
    }

    private static void CollectProperty(XElement property, string name, List<MetadataTag> rows)
    {
        var resource = property.Attribute(XName.Get("resource", RdfNamespace))?.Value;
        if (!string.IsNullOrWhiteSpace(resource) && !property.HasElements)
        {
            AddXmpRow(rows, name, resource);
            return;
        }

        var container = property.Elements().FirstOrDefault(element =>
            element.Name.NamespaceName == RdfNamespace && element.Name.LocalName is "Bag" or "Seq" or "Alt");
        if (container is not null)
        {
            var items = container.Elements()
                .Where(element => element.Name.NamespaceName == RdfNamespace && element.Name.LocalName == "li")
                .ToList();
            if (container.Name.LocalName == "Alt")
            {
                var preferred = items.FirstOrDefault(item => item.Attribute(XName.Get("lang", XmlNamespace))?.Value == "x-default")
                    ?? items.FirstOrDefault();
                if (preferred is not null)
                {
                    if (preferred.HasElements)
                    {
                        CollectStruct(preferred, name, rows);
                    }
                    else
                    {
                        AddXmpRow(rows, name, preferred.Value);
                    }
                }

                return;
            }

            foreach (var item in items)
            {
                var itemResource = item.Attribute(XName.Get("resource", RdfNamespace))?.Value;
                if (!string.IsNullOrWhiteSpace(itemResource) && !item.HasElements)
                {
                    AddXmpRow(rows, name, itemResource);
                }
                else if (item.HasElements)
                {
                    CollectStruct(item, name, rows);
                }
                else
                {
                    AddXmpRow(rows, name, item.Value);
                }
            }

            return;
        }

        if (property.HasElements)
        {
            CollectStruct(property, name, rows);
            return;
        }

        AddXmpRow(rows, name, property.Attribute(XName.Get("resource", RdfNamespace))?.Value ?? property.Value);
    }

    private static void CollectStruct(XElement parent, string name, List<MetadataTag> rows)
    {
        foreach (var child in parent.Elements())
        {
            if (child.Name.NamespaceName == RdfNamespace && child.Name.LocalName is "Description" or "Bag" or "Seq" or "Alt")
            {
                if (child.Name.LocalName == "Description")
                {
                    CollectStruct(child, name, rows);
                }
                else
                {
                    foreach (var nested in child.Elements()
                                 .Where(element => element.Name.NamespaceName == RdfNamespace && element.Name.LocalName == "li"))
                    {
                        if (nested.HasElements)
                        {
                            CollectStruct(nested, name, rows);
                        }
                        else
                        {
                            AddXmpRow(rows, name, nested.Value);
                        }
                    }
                }

                continue;
            }

            CollectProperty(child, name + "." + child.Name.LocalName, rows);
        }
    }

    private static string Qualify(XElement element) =>
        QualifyNamespace(element.Name.NamespaceName, element.Name.LocalName, element.GetPrefixOfNamespace(element.Name.Namespace));

    private static string Qualify(XAttribute attribute) =>
        QualifyNamespace(attribute.Name.NamespaceName, attribute.Name.LocalName, null);

    private static string QualifyNamespace(string namespaceName, string localName, string? declaredPrefix)
    {
        if (string.IsNullOrEmpty(namespaceName))
        {
            return localName;
        }

        if (XmpPrefixes.TryGetValue(namespaceName, out var known))
        {
            return known + ":" + localName;
        }

        if (!string.IsNullOrEmpty(declaredPrefix))
        {
            return declaredPrefix + ":" + localName;
        }

        var trimmed = namespaceName.TrimEnd('/', '#');
        var separator = trimmed.LastIndexOfAny(new[] { '/', '#', ':' });
        var name = separator >= 0 && separator + 1 < trimmed.Length ? trimmed[(separator + 1)..] : trimmed;
        return (name.Length > 0 ? name : "ns") + ":" + localName;
    }

    private static void AddXmpRow(List<MetadataTag> rows, string key, string? value)
    {
        var cleanKey = (key ?? "").Trim();
        var text = (value ?? "").Trim();
        if (cleanKey.Length == 0 || text.Length == 0)
        {
            return;
        }

        var existing = rows.FirstOrDefault(row => row.Key.Equals(cleanKey, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            rows.Add(new MetadataTag { Key = cleanKey, Value = text });
        }
        else if (!existing.Value.Equals(text, StringComparison.OrdinalIgnoreCase) &&
                 !existing.Value.Contains(text, StringComparison.OrdinalIgnoreCase))
        {
            existing.Value += "; " + text;
        }
    }

    // =====================================================================
    // Location fields from XMP (GPS coordinates and place names)
    // =====================================================================

    private static void ExtractXmpLocation(List<MetadataTag> rows, MediaMetadataSnapshot snapshot)
    {
        string Row(string key) => rows.FirstOrDefault(row => row.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";

        var hasLatitude = TryParseXmpCoordinate(Row("exif:GPSLatitude"), isLatitude: true, out var latitude);
        var hasLongitude = TryParseXmpCoordinate(Row("exif:GPSLongitude"), isLatitude: false, out var longitude);
        if (hasLatitude && hasLongitude)
        {
            MediaMetadataService.AddLocationRow(snapshot, "Coordinates", string.Create(CultureInfo.InvariantCulture, $"{latitude:0.######}, {longitude:0.######}"));
            MediaMetadataService.AddLocationRow(snapshot, "Latitude", ExifDetails.FormatCoordinateDecimal(latitude, isLatitude: true));
            MediaMetadataService.AddLocationRow(snapshot, "Longitude", ExifDetails.FormatCoordinateDecimal(longitude, isLatitude: false));
            MediaMetadataService.AddLocationRow(snapshot, "DMS", ExifDetails.FormatDms(latitude, isLatitude: true) + ", " + ExifDetails.FormatDms(longitude, isLatitude: false));
            MediaMetadataService.SetLocationMap(snapshot, latitude, longitude);
        }

        if (TryParseXmpNumber(Row("exif:GPSAltitude"), out var altitude) && altitude >= 0 && double.IsFinite(altitude))
        {
            var below = Row("exif:GPSAltitudeRef") == "1";
            var meters = altitude.ToString("0.##", CultureInfo.InvariantCulture) + " m";
            var feet = (altitude * 3.280839895).ToString("0.#", CultureInfo.InvariantCulture) + " ft";
            MediaMetadataService.AddLocationRow(snapshot, "Altitude", $"{meters} ({feet}) {(below ? "below" : "above")} sea level");
        }

        var gpsDate = Row("exif:GPSDateStamp");
        if (gpsDate.Length >= 10 && gpsDate[4] == ':' && gpsDate[7] == ':')
        {
            gpsDate = gpsDate.Replace(':', '-');
        }

        var gpsTime = Row("exif:GPSTimeStamp").TrimEnd('Z');
        var timeSeparator = gpsTime.IndexOf('T');
        if (timeSeparator > 0)
        {
            if (gpsDate.Length == 0)
            {
                gpsDate = gpsTime[..timeSeparator];
            }

            gpsTime = gpsTime[(timeSeparator + 1)..].TrimEnd('Z');
        }

        if (gpsDate.Length > 0 && gpsTime.Length > 0)
        {
            MediaMetadataService.AddLocationRow(snapshot, "GPS timestamp", gpsDate + " " + gpsTime + " UTC");
        }
        else if (gpsDate.Length > 0)
        {
            MediaMetadataService.AddLocationRow(snapshot, "GPS timestamp", gpsDate + " UTC");
        }
        else if (gpsTime.Length > 0)
        {
            MediaMetadataService.AddLocationRow(snapshot, "GPS timestamp", gpsTime + " UTC");
        }

        if (TryParseXmpNumber(Row("exif:GPSImgDirection"), out var direction) && double.IsFinite(direction))
        {
            var reference = Row("exif:GPSImgDirectionRef").ToUpperInvariant() switch
            {
                "T" => "true north",
                "M" => "magnetic north",
                _ => "degrees"
            };
            MediaMetadataService.AddLocationRow(snapshot, "Image direction", direction.ToString("0.##", CultureInfo.InvariantCulture) + "° (" + reference + ")");
        }

        MediaMetadataService.AddLocationRow(snapshot, "Datum", Row("exif:GPSMapDatum"));

        string SuffixRow(params string[] suffixes) =>
            rows.FirstOrDefault(row => suffixes.Any(suffix => row.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))?.Value ?? "";

        var sublocation = FirstNonEmpty(Row("Iptc4xmpCore:Location"), Row("Iptc4xmpExt:Sublocation"), Row("photoshop:Location"), SuffixRow(".Sublocation"));
        var city = FirstNonEmpty(Row("photoshop:City"), SuffixRow(".City"));
        var state = FirstNonEmpty(Row("photoshop:State"), SuffixRow(".ProvinceState", ".State"));
        var country = FirstNonEmpty(Row("photoshop:Country"), SuffixRow(".CountryName", ".Country"));
        var worldRegion = FirstNonEmpty(Row("Iptc4xmpExt:WorldRegion"), SuffixRow(".WorldRegion"));
        AddPlaceRows(snapshot, sublocation, city, state, country, worldRegion);
    }

    /// <summary>Adds place-name rows to the Location section. Missing parts are skipped; existing rows win.</summary>
    private static void AddPlaceRows(MediaMetadataSnapshot snapshot, string sublocation, string city, string state, string country, string worldRegion = "")
    {
        MediaMetadataService.AddLocationRow(snapshot, "Sublocation", sublocation);
        MediaMetadataService.AddLocationRow(snapshot, "City", city);
        MediaMetadataService.AddLocationRow(snapshot, "State / Province", state);
        MediaMetadataService.AddLocationRow(snapshot, "Country", country);
        MediaMetadataService.AddLocationRow(snapshot, "World region", worldRegion);
        var parts = new[] { sublocation, city, state, country }
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Select(part => part.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (parts.Count > 0)
        {
            MediaMetadataService.AddLocationRow(snapshot, "Place", string.Join(", ", parts));
        }
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";

    private static bool TryParseXmpCoordinate(string? text, bool isLatitude, out double value)
    {
        value = 0;
        var textValue = (text ?? "").Trim().TrimEnd('\0').ToUpperInvariant();
        if (textValue.Length == 0)
        {
            return false;
        }

        var negative = false;
        var last = textValue[^1];
        if (isLatitude && last is 'N' or 'S')
        {
            negative = last == 'S';
            textValue = textValue[..^1];
        }
        else if (!isLatitude && last is 'E' or 'W')
        {
            negative = last == 'W';
            textValue = textValue[..^1];
        }

        textValue = textValue.Replace("°", " ").Replace("′", " ").Replace("″", " ").Replace("'", " ").Replace("\"", " ").Trim();
        var parts = textValue.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees))
        {
            return false;
        }

        var total = degrees;
        if (parts.Length >= 2)
        {
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes))
            {
                return false;
            }

            total += minutes / 60.0;
        }

        if (parts.Length >= 3)
        {
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            {
                return false;
            }

            total += seconds / 3600.0;
        }

        var limit = isLatitude ? 90 : 180;
        if (!double.IsFinite(total) || total < 0 || total > limit)
        {
            return false;
        }

        value = negative ? -total : total;
        return true;
    }

    private static bool TryParseXmpNumber(string? text, out double value)
    {
        value = 0;
        var textValue = (text ?? "").Trim().TrimEnd('\0');
        if (textValue.Length == 0)
        {
            return false;
        }

        var slash = textValue.IndexOf('/');
        if (slash > 0 &&
            double.TryParse(textValue[..slash].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) &&
            double.TryParse(textValue[(slash + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator))
        {
            if (denominator == 0)
            {
                return false;
            }

            value = numerator / denominator;
            return double.IsFinite(value);
        }

        var index = 0;
        while (index < textValue.Length && (char.IsDigit(textValue[index]) || textValue[index] is '+' or '-' or '.'))
        {
            index++;
        }

        return index > 0 && double.TryParse(textValue[..index], NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }
}
