using System.Globalization;
using System.IO;
using System.Text;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>
/// Reads EXIF, GPS and shooting details from JPEG, TIFF, PNG (eXIf) and WebP files without extra packages.
/// It is read-only information for the Details window: a camera summary, the GPS location with a map
/// link, and every EXIF tag stored in the file.
/// </summary>
internal static class ExifDetails
{
    private const int TagExifIfd = 0x8769;
    private const int TagGpsIfd = 0x8825;
    private const int TagInteropIfd = 0xA005;

    private enum IfdKind
    {
        Primary,
        Exif,
        Gps,
        Interop,
        Thumbnail
    }

    private sealed class ExifEntry
    {
        public ushort Tag { get; init; }
        public ushort Type { get; init; }
        public uint Count { get; init; }
        public string Text { get; init; } = "";
        public double[] Numbers { get; init; } = Array.Empty<double>();
        public long[] Integers { get; init; } = Array.Empty<long>();
        public byte[] Bytes { get; init; } = Array.Empty<byte>();
        public uint FirstNumerator { get; init; }
        public uint FirstDenominator { get; init; }
        public bool HasFirstRational { get; init; }
    }

    private sealed class ExifData
    {
        public Dictionary<IfdKind, Dictionary<ushort, ExifEntry>> Ifds { get; } = new();

        public ExifEntry? Get(IfdKind kind, ushort tag) =>
            Ifds.TryGetValue(kind, out var entries) && entries.TryGetValue(tag, out var entry) ? entry : null;
    }

    private static readonly Dictionary<ushort, string> StandardTagNames = new()
    {
        [0x0100] = "Image width",
        [0x0101] = "Image height",
        [0x0102] = "Bits per sample",
        [0x0103] = "Compression",
        [0x0106] = "Photometric interpretation",
        [0x010E] = "Image description",
        [0x010F] = "Make",
        [0x0110] = "Model",
        [0x0112] = "Orientation",
        [0x0115] = "Samples per pixel",
        [0x011A] = "X resolution",
        [0x011B] = "Y resolution",
        [0x011C] = "Planar configuration",
        [0x0128] = "Resolution unit",
        [0x0131] = "Software",
        [0x0132] = "Date modified",
        [0x013B] = "Artist",
        [0x013E] = "White point",
        [0x013F] = "Primary chromaticities",
        [0x0211] = "YCbCr coefficients",
        [0x0212] = "YCbCr subsampling",
        [0x0213] = "YCbCr positioning",
        [0x0214] = "Reference black and white",
        [0x8298] = "Copyright",
        [0x829A] = "Exposure time",
        [0x829D] = "F number",
        [0x8822] = "Exposure program",
        [0x8824] = "Spectral sensitivity",
        [0x8827] = "ISO speed",
        [0x8828] = "OECF",
        [0x8830] = "Sensitivity type",
        [0x8831] = "Standard output sensitivity",
        [0x8832] = "Recommended exposure index",
        [0x8833] = "ISO speed (EXIF)",
        [0x9000] = "Exif version",
        [0x9003] = "Date taken",
        [0x9004] = "Date digitized",
        [0x9010] = "Time offset",
        [0x9011] = "Time offset (original)",
        [0x9012] = "Time offset (digitized)",
        [0x9101] = "Components configuration",
        [0x9102] = "Compressed bits per pixel",
        [0x9201] = "Shutter speed",
        [0x9202] = "Aperture value",
        [0x9203] = "Brightness value",
        [0x9204] = "Exposure bias",
        [0x9205] = "Max aperture value",
        [0x9206] = "Subject distance",
        [0x9207] = "Metering mode",
        [0x9208] = "Light source",
        [0x9209] = "Flash",
        [0x920A] = "Focal length",
        [0x9214] = "Subject area",
        [0x927C] = "Maker note",
        [0x9286] = "User comment",
        [0x9290] = "Subsecond time",
        [0x9291] = "Subsecond time (original)",
        [0x9292] = "Subsecond time (digitized)",
        [0x9400] = "Ambient temperature",
        [0x9401] = "Humidity",
        [0x9402] = "Pressure",
        [0x9403] = "Water depth",
        [0x9404] = "Acceleration",
        [0x9405] = "Camera elevation angle",
        [0x9C9B] = "Title (Windows)",
        [0x9C9C] = "Comment (Windows)",
        [0x9C9D] = "Author (Windows)",
        [0x9C9E] = "Keywords (Windows)",
        [0x9C9F] = "Subject (Windows)",
        [0xA000] = "FlashPix version",
        [0xA001] = "Color space",
        [0xA002] = "Pixel X dimension",
        [0xA003] = "Pixel Y dimension",
        [0xA004] = "Related sound file",
        [0xA20B] = "Flash energy",
        [0xA20C] = "Spatial frequency response",
        [0xA20E] = "Focal plane X resolution",
        [0xA20F] = "Focal plane Y resolution",
        [0xA210] = "Focal plane resolution unit",
        [0xA214] = "Subject location",
        [0xA215] = "Exposure index",
        [0xA217] = "Sensing method",
        [0xA300] = "File source",
        [0xA301] = "Scene type",
        [0xA302] = "CFA pattern",
        [0xA401] = "Custom rendered",
        [0xA402] = "Exposure mode",
        [0xA403] = "White balance",
        [0xA404] = "Digital zoom ratio",
        [0xA405] = "Focal length (35 mm)",
        [0xA406] = "Scene capture type",
        [0xA407] = "Gain control",
        [0xA408] = "Contrast",
        [0xA409] = "Saturation",
        [0xA40A] = "Sharpness",
        [0xA40B] = "Device settings",
        [0xA40C] = "Subject distance range",
        [0xA420] = "Image unique ID",
        [0xA430] = "Camera owner",
        [0xA431] = "Camera serial number",
        [0xA432] = "Lens specification",
        [0xA433] = "Lens make",
        [0xA434] = "Lens model",
        [0xA435] = "Lens serial number",
        [0xA460] = "Composite image",
        [0xA461] = "Composite source images",
        [0xA462] = "Composite exposure times",
        [0xA500] = "Gamma",
        [0xC4A5] = "Print image matching",
        [0xC612] = "DNG version",
        [0xC613] = "DNG backward version",
        [0xC614] = "Unique camera model",
        [0xC615] = "Localized camera model",
        [0xC61A] = "Black level",
        [0xC61D] = "White level",
        [0xC621] = "Color matrix 1",
        [0xC622] = "Color matrix 2",
        [0xC628] = "As-shot neutral",
        [0xC62A] = "Baseline exposure",
        [0xC62F] = "Camera serial number (DNG)",
        [0xC630] = "Lens info (DNG)",
        [0xC65A] = "Calibration illuminant 1",
        [0xC65B] = "Calibration illuminant 2"
    };

    private static readonly Dictionary<ushort, string> GpsTagNames = new()
    {
        [0x0000] = "GPS version",
        [0x0001] = "GPS latitude ref",
        [0x0002] = "GPS latitude",
        [0x0003] = "GPS longitude ref",
        [0x0004] = "GPS longitude",
        [0x0005] = "GPS altitude ref",
        [0x0006] = "GPS altitude",
        [0x0007] = "GPS time",
        [0x0008] = "GPS satellites",
        [0x0009] = "GPS status",
        [0x000A] = "GPS measure mode",
        [0x000B] = "GPS DOP",
        [0x000C] = "GPS speed ref",
        [0x000D] = "GPS speed",
        [0x000E] = "GPS track ref",
        [0x000F] = "GPS track",
        [0x0010] = "GPS image direction ref",
        [0x0011] = "GPS image direction",
        [0x0012] = "GPS map datum",
        [0x0013] = "GPS destination latitude ref",
        [0x0014] = "GPS destination latitude",
        [0x0015] = "GPS destination longitude ref",
        [0x0016] = "GPS destination longitude",
        [0x0017] = "GPS destination bearing ref",
        [0x0018] = "GPS destination bearing",
        [0x0019] = "GPS destination distance ref",
        [0x001A] = "GPS destination distance",
        [0x001B] = "GPS processing method",
        [0x001C] = "GPS area information",
        [0x001D] = "GPS date",
        [0x001E] = "GPS differential",
        [0x001F] = "GPS horizontal error"
    };

    private static readonly Dictionary<ushort, string> InteropTagNames = new()
    {
        [0x0001] = "Interoperability index",
        [0x0002] = "Interoperability version"
    };

    public static void AddPhotoDetails(string path, MediaMetadataSnapshot snapshot, byte[]? fileBytes = null)
    {
        byte[]? tiff = null;
        try
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            tiff = extension switch
            {
                ".jpg" or ".jpeg" or ".jpe" or ".jfif" => FindJpegExif(path),
                ".tif" or ".tiff" => ReadStart(path, 8 * 1024 * 1024),
                ".png" => FindPngExif(path, fileBytes),
                ".webp" => FindWebpExif(path, fileBytes),
                _ => null
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return;
        }

        if (tiff is null || !TryReadExif(tiff, out var data))
        {
            return;
        }

        AddPhotoSummary(data, snapshot);
        AddLocation(data, snapshot);
        AddExifTagList(data, snapshot);

        // XMP, IPTC and ICC profiles can also live in TIFF-style tags of the EXIF block.
        if (data.Get(IfdKind.Primary, 0x02BC) is { Bytes.Length: > 0 } xmp)
        {
            ImageMetadataExtras.AddXmpXml(xmp.Bytes, snapshot);
        }

        if (data.Get(IfdKind.Primary, 0x83BB) is { Bytes.Length: > 0 } iptc)
        {
            ImageMetadataExtras.AddIptc(iptc.Bytes, snapshot);
        }

        if (data.Get(IfdKind.Primary, 0x8773) is { Bytes.Length: > 0 } icc)
        {
            ImageMetadataExtras.AddIccProfile(icc.Bytes, snapshot);
        }
    }

    // =====================================================================
    // Camera and shooting summary
    // =====================================================================

    private static void AddPhotoSummary(ExifData data, MediaMetadataSnapshot snapshot)
    {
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
                "Camera and shooting",
                MediaMetadataService.CameraSectionOrder,
                "Shooting settings stored in the EXIF block.");
            MediaMetadataService.AddSectionRow(section, key, text);
        }

        var make = Text(data, IfdKind.Primary, 0x010F);
        var model = Text(data, IfdKind.Primary, 0x0110);
        if (model.Length > 0 && make.Length > 0 && !model.StartsWith(make, StringComparison.OrdinalIgnoreCase))
        {
            Add("Camera", make + " " + model);
        }
        else
        {
            Add("Camera", model.Length > 0 ? model : make);
        }

        var lensMake = Text(data, IfdKind.Exif, 0xA433);
        var lensModel = Text(data, IfdKind.Exif, 0xA434);
        if (lensModel.Length > 0 && lensMake.Length > 0 && !lensModel.StartsWith(lensMake, StringComparison.OrdinalIgnoreCase))
        {
            Add("Lens", lensMake + " " + lensModel);
        }
        else
        {
            Add("Lens", lensModel);
        }

        if (LensSpecification(data.Get(IfdKind.Exif, 0xA432)) is { Length: > 0 } lensSpec)
        {
            Add("Lens specification", lensSpec);
        }

        var dateTaken = FormatExifDate(Text(data, IfdKind.Exif, 0x9003));
        Add("Date taken", dateTaken);
        var subSeconds = FirstNonEmpty(Text(data, IfdKind.Exif, 0x9291), Text(data, IfdKind.Exif, 0x9290), Text(data, IfdKind.Exif, 0x9292));
        if (subSeconds.Length > 0 && dateTaken.Length > 0)
        {
            Add("Subsecond time", subSeconds.TrimStart('.', ' '));
        }

        var timeOffset = FirstNonEmpty(Text(data, IfdKind.Exif, 0x9011), Text(data, IfdKind.Exif, 0x9010), Text(data, IfdKind.Exif, 0x9012));
        if (timeOffset.Length > 0)
        {
            Add("Time offset", timeOffset);
        }

        Add("Date digitized", FormatExifDate(Text(data, IfdKind.Exif, 0x9004)));
        Add("Date modified", FormatExifDate(Text(data, IfdKind.Primary, 0x0132)));

        var exposure = data.Get(IfdKind.Exif, 0x829A);
        if (exposure is not null)
        {
            var exposureText = FormatExposureTime(exposure);
            Add("Exposure time", exposureText);
        }

        if (data.Get(IfdKind.Exif, 0x9201) is { Numbers.Length: > 0 } shutter && shutter.Numbers[0] is var shutterApex && double.IsFinite(shutterApex))
        {
            Add("Shutter speed", FormatExposureSeconds(Math.Pow(2, -shutterApex)));
        }

        if (data.Get(IfdKind.Exif, 0x829D) is { Numbers.Length: > 0 } aperture && aperture.Numbers[0] is > 0 and var fNumber)
        {
            Add("Aperture", "f/" + fNumber.ToString("0.##", CultureInfo.InvariantCulture));
        }

        if (data.Get(IfdKind.Exif, 0x9205) is { Numbers.Length: > 0 } maxAperture && maxAperture.Numbers[0] is > 0 and var maxApertureApex)
        {
            Add("Max aperture", "f/" + Math.Pow(2, maxApertureApex / 2).ToString("0.##", CultureInfo.InvariantCulture));
        }

        if (data.Get(IfdKind.Exif, 0x8827) is { Integers.Length: > 0 } iso && iso.Integers[0] > 0)
        {
            Add("ISO", "ISO " + iso.Integers[0].ToString(CultureInfo.InvariantCulture));
        }

        if (data.Get(IfdKind.Exif, 0x920A) is { Numbers.Length: > 0 } focal && focal.Numbers[0] is > 0 and var focalValue)
        {
            Add("Focal length", focalValue.ToString("0.#", CultureInfo.InvariantCulture) + " mm");
        }

        if (data.Get(IfdKind.Exif, 0xA405) is { Integers.Length: > 0 } focal35 && focal35.Integers[0] > 0)
        {
            Add("Focal length (35 mm)", focal35.Integers[0].ToString(CultureInfo.InvariantCulture) + " mm");
        }

        if (data.Get(IfdKind.Exif, 0x9204) is { Numbers.Length: > 0 } bias && double.IsFinite(bias.Numbers[0]))
        {
            var biasValue = bias.Numbers[0];
            Add("Exposure bias", biasValue == 0
                ? "0 EV"
                : biasValue.ToString("+0.##;-0.##", CultureInfo.InvariantCulture) + " EV");
        }

        if (data.Get(IfdKind.Exif, 0x9203) is { Numbers.Length: > 0 } brightness && double.IsFinite(brightness.Numbers[0]))
        {
            Add("Brightness value", brightness.Numbers[0].ToString("+0.##;-0.##", CultureInfo.InvariantCulture) + " EV");
        }

        if (data.Get(IfdKind.Exif, 0x8822) is { Integers.Length: > 0 } program)
        {
            Add("Exposure program", DescribeExposureProgram(program.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0x9207) is { Integers.Length: > 0 } metering)
        {
            Add("Metering mode", DescribeMeteringMode(metering.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0x9208) is { Integers.Length: > 0 } light)
        {
            Add("Light source", DescribeLightSource(light.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0x9209) is { Integers.Length: > 0 } flash)
        {
            Add("Flash", (flash.Integers[0] & 1) != 0 ? "Fired" : "Did not fire");
            var details = DescribeFlashDetails(flash.Integers[0]);
            if (details.Length > 0)
            {
                Add("Flash details", details);
            }
        }

        if (data.Get(IfdKind.Exif, 0xA403) is { Integers.Length: > 0 } whiteBalance)
        {
            Add("White balance", DescribeWhiteBalance(whiteBalance.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0xA402) is { Integers.Length: > 0 } exposureMode)
        {
            Add("Exposure mode", DescribeExposureMode(exposureMode.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0xA406) is { Integers.Length: > 0 } scene)
        {
            Add("Scene capture type", DescribeSceneCaptureType(scene.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0xA404) is { Numbers.Length: > 0 } zoom && double.IsFinite(zoom.Numbers[0]))
        {
            Add("Digital zoom", zoom.Numbers[0] <= 0
                ? "Not used"
                : zoom.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture) + "x");
        }

        if (data.Get(IfdKind.Exif, 0x9206) is { } distance)
        {
            Add("Subject distance", DescribeSubjectDistance(distance));
        }

        if (data.Get(IfdKind.Exif, 0xA40C) is { Integers.Length: > 0 } distanceRange)
        {
            Add("Subject distance range", DescribeSubjectDistanceRange(distanceRange.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0xA407) is { Integers.Length: > 0 } gain)
        {
            Add("Gain control", DescribeGainControl(gain.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0xA408) is { Integers.Length: > 0 } contrast)
        {
            Add("Contrast", DescribeNormalLowHigh(contrast.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0xA409) is { Integers.Length: > 0 } saturation)
        {
            Add("Saturation", DescribeNormalLowHigh(saturation.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0xA40A) is { Integers.Length: > 0 } sharpness)
        {
            Add("Sharpness", DescribeNormalLowHigh(sharpness.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0xA401) is { Integers.Length: > 0 } customRendered && customRendered.Integers[0] != 0)
        {
            Add("Custom rendered", "Yes (custom process)");
        }

        if (data.Get(IfdKind.Exif, 0xA217) is { Integers.Length: > 0 } sensing)
        {
            Add("Sensing method", DescribeSensingMethod(sensing.Integers[0]));
        }

        if (data.Get(IfdKind.Primary, 0x0112) is { Integers.Length: > 0 } orientation)
        {
            Add("Orientation", DescribeOrientation(orientation.Integers[0]));
        }

        if (data.Get(IfdKind.Exif, 0xA001) is { Integers.Length: > 0 } colorSpace)
        {
            Add("Color space", DescribeColorSpace(colorSpace.Integers[0]));
        }

        Add("Software", Text(data, IfdKind.Primary, 0x0131));
        Add("Artist", Text(data, IfdKind.Primary, 0x013B));
        Add("Copyright", Text(data, IfdKind.Primary, 0x8298));
        Add("Image description", Text(data, IfdKind.Primary, 0x010E));
        Add("Camera owner", Text(data, IfdKind.Exif, 0xA430));
        Add("Camera serial number", Text(data, IfdKind.Exif, 0xA431));
        Add("Lens serial number", Text(data, IfdKind.Exif, 0xA435));
        Add("Image unique ID", Text(data, IfdKind.Exif, 0xA420));
    }

    // =====================================================================
    // GPS location summary
    // =====================================================================

    private static void AddLocation(ExifData data, MediaMetadataSnapshot snapshot)
    {
        var hasLatitude = TryReadGpsCoordinate(data, 0x0002, 0x0001, isLatitude: true, out var latitude);
        var hasLongitude = TryReadGpsCoordinate(data, 0x0004, 0x0003, isLatitude: false, out var longitude);

        if (hasLatitude && hasLongitude)
        {
            MediaMetadataService.AddLocationRow(snapshot, "Coordinates", string.Create(CultureInfo.InvariantCulture, $"{latitude:0.######}, {longitude:0.######}"));
            MediaMetadataService.AddLocationRow(snapshot, "Latitude", FormatCoordinateDecimal(latitude, isLatitude: true));
            MediaMetadataService.AddLocationRow(snapshot, "Longitude", FormatCoordinateDecimal(longitude, isLatitude: false));
            MediaMetadataService.AddLocationRow(snapshot, "DMS", FormatDms(latitude, isLatitude: true) + ", " + FormatDms(longitude, isLatitude: false));
            MediaMetadataService.SetLocationMap(snapshot, latitude, longitude);
        }
        else if (hasLatitude)
        {
            MediaMetadataService.AddLocationRow(snapshot, "Latitude", FormatCoordinateDecimal(latitude, isLatitude: true));
        }
        else if (hasLongitude)
        {
            MediaMetadataService.AddLocationRow(snapshot, "Longitude", FormatCoordinateDecimal(longitude, isLatitude: false));
        }

        if (data.Get(IfdKind.Gps, 0x0006) is { Numbers.Length: > 0 } altitudeEntry && double.IsFinite(altitudeEntry.Numbers[0]) && altitudeEntry.Numbers[0] >= 0)
        {
            var altitude = altitudeEntry.Numbers[0];
            var below = FirstInteger(data.Get(IfdKind.Gps, 0x0005)) == 1;
            var meters = altitude.ToString("0.##", CultureInfo.InvariantCulture) + " m";
            var feet = (altitude * 3.280839895).ToString("0.#", CultureInfo.InvariantCulture) + " ft";
            MediaMetadataService.AddLocationRow(snapshot, "Altitude", $"{meters} ({feet}) {(below ? "below" : "above")} sea level");
        }

        if (data.Get(IfdKind.Gps, 0x0011) is { Numbers.Length: > 0 } direction && double.IsFinite(direction.Numbers[0]))
        {
            var reference = GpsDirectionReference(data.Get(IfdKind.Gps, 0x0010));
            MediaMetadataService.AddLocationRow(snapshot, "Image direction", direction.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture) + "° (" + reference + ")");
        }

        if (data.Get(IfdKind.Gps, 0x000D) is { Numbers.Length: > 0 } speed && double.IsFinite(speed.Numbers[0]))
        {
            var unit = (data.Get(IfdKind.Gps, 0x000C)?.Text ?? "").Trim().ToUpperInvariant() switch
            {
                "M" => "mph",
                "N" => "kn",
                _ => "km/h"
            };
            MediaMetadataService.AddLocationRow(snapshot, "Speed", speed.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture) + " " + unit);
        }

        if (data.Get(IfdKind.Gps, 0x000F) is { Numbers.Length: > 0 } track && double.IsFinite(track.Numbers[0]))
        {
            var reference = GpsDirectionReference(data.Get(IfdKind.Gps, 0x000E));
            MediaMetadataService.AddLocationRow(snapshot, "Direction of movement", track.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture) + "° (" + reference + ")");
        }

        var gpsDate = FormatGpsDate(data.Get(IfdKind.Gps, 0x001D)?.Text);
        var gpsTime = FormatGpsTime(data.Get(IfdKind.Gps, 0x0007));
        if (gpsDate.Length > 0 || gpsTime.Length > 0)
        {
            MediaMetadataService.AddLocationRow(snapshot, "GPS timestamp", (gpsDate + " " + gpsTime).Trim() + " UTC");
        }

        if (data.Get(IfdKind.Gps, 0x001F) is { Numbers.Length: > 0 } positionError && double.IsFinite(positionError.Numbers[0]))
        {
            MediaMetadataService.AddLocationRow(snapshot, "Horizontal accuracy", "±" + positionError.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture) + " m");
        }

        if (data.Get(IfdKind.Gps, 0x000B) is { Numbers.Length: > 0 } dop && double.IsFinite(dop.Numbers[0]))
        {
            MediaMetadataService.AddLocationRow(snapshot, "DOP", dop.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture));
        }

        var status = Text(data, IfdKind.Gps, 0x0009).ToUpperInvariant();
        if (status == "A")
        {
            MediaMetadataService.AddLocationRow(snapshot, "GPS status", "Measurement active");
        }
        else if (status == "V")
        {
            MediaMetadataService.AddLocationRow(snapshot, "GPS status", "Measurement void");
        }

        var measureMode = Text(data, IfdKind.Gps, 0x000A).ToUpperInvariant();
        if (measureMode == "2")
        {
            MediaMetadataService.AddLocationRow(snapshot, "Measure mode", "2-D");
        }
        else if (measureMode == "3")
        {
            MediaMetadataService.AddLocationRow(snapshot, "Measure mode", "3-D");
        }

        MediaMetadataService.AddLocationRow(snapshot, "Datum", Text(data, IfdKind.Gps, 0x0012));
        MediaMetadataService.AddLocationRow(snapshot, "Satellites", Text(data, IfdKind.Gps, 0x0008));
        MediaMetadataService.AddLocationRow(snapshot, "Processing method", DecodeCharsetText(data.Get(IfdKind.Gps, 0x001B)?.Bytes));
        MediaMetadataService.AddLocationRow(snapshot, "Area information", DecodeCharsetText(data.Get(IfdKind.Gps, 0x001C)?.Bytes));

        if (data.Get(IfdKind.Gps, 0x001E) is { Integers.Length: > 0 } differential)
        {
            MediaMetadataService.AddLocationRow(snapshot, "Differential correction", differential.Integers[0] switch
            {
                0 => "None",
                1 => "Applied",
                _ => ""
            });
        }

        if (TryReadGpsCoordinate(data, 0x0014, 0x0013, isLatitude: true, out var destLatitude) &&
            TryReadGpsCoordinate(data, 0x0016, 0x0015, isLatitude: false, out var destLongitude))
        {
            MediaMetadataService.AddLocationRow(snapshot, "Destination", string.Create(CultureInfo.InvariantCulture, $"{destLatitude:0.######}, {destLongitude:0.######}"));
        }

        if (data.Get(IfdKind.Gps, 0x0018) is { Numbers.Length: > 0 } bearing && double.IsFinite(bearing.Numbers[0]))
        {
            var reference = GpsDirectionReference(data.Get(IfdKind.Gps, 0x0017));
            MediaMetadataService.AddLocationRow(snapshot, "Destination bearing", bearing.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture) + "° (" + reference + ")");
        }

        if (data.Get(IfdKind.Gps, 0x001A) is { Numbers.Length: > 0 } destDistance && double.IsFinite(destDistance.Numbers[0]))
        {
            var unit = (data.Get(IfdKind.Gps, 0x0019)?.Text ?? "").Trim().ToUpperInvariant() switch
            {
                "M" => "mi",
                "N" => "nmi",
                _ => "km"
            };
            MediaMetadataService.AddLocationRow(snapshot, "Destination distance", destDistance.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture) + " " + unit);
        }
    }

    private static bool TryReadGpsCoordinate(ExifData data, ushort valueTag, ushort referenceTag, bool isLatitude, out double signed)
    {
        signed = 0;
        var entry = data.Get(IfdKind.Gps, valueTag);
        if (entry is null || entry.Numbers.Length < 2)
        {
            return false;
        }

        var degrees = entry.Numbers[0] + entry.Numbers[1] / 60.0 + (entry.Numbers.Length > 2 ? entry.Numbers[2] / 3600.0 : 0);
        var limit = isLatitude ? 90 : 180;
        if (!double.IsFinite(degrees) || degrees < 0 || degrees > limit)
        {
            return false;
        }

        var reference = (data.Get(IfdKind.Gps, referenceTag)?.Text ?? "").Trim().ToUpperInvariant();
        var negative = isLatitude ? reference == "S" : reference == "W";
        signed = negative ? -degrees : degrees;
        return true;
    }

    internal static string FormatCoordinateDecimal(double value, bool isLatitude)
    {
        var hemisphere = isLatitude ? (value >= 0 ? "N" : "S") : (value >= 0 ? "E" : "W");
        return Math.Abs(value).ToString("0.########", CultureInfo.InvariantCulture) + "° " + hemisphere;
    }

    internal static string FormatDms(double value, bool isLatitude)
    {
        var hemisphere = isLatitude ? (value >= 0 ? "N" : "S") : (value >= 0 ? "E" : "W");
        var absolute = Math.Abs(value);
        var degrees = (int)Math.Floor(absolute);
        var minutesFull = (absolute - degrees) * 60;
        var minutes = (int)Math.Floor(minutesFull);
        var seconds = Math.Round((minutesFull - minutes) * 60, 2, MidpointRounding.AwayFromZero);
        if (seconds >= 60)
        {
            seconds = 0;
            minutes++;
            if (minutes >= 60)
            {
                minutes = 0;
                degrees++;
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"{degrees}° {minutes}′ {seconds:0.##}″ {hemisphere}");
    }

    private static string GpsDirectionReference(ExifEntry? entry)
    {
        var reference = (entry?.Text ?? "").Trim().ToUpperInvariant();
        return reference switch
        {
            "T" => "true north",
            "M" => "magnetic north",
            _ => "degrees"
        };
    }

    private static string FormatGpsDate(string? raw)
    {
        var trimmed = (raw ?? "").Trim('\0', ' ');
        if (trimmed.Length == 0)
        {
            return "";
        }

        return DateTime.TryParseExact(trimmed, "yyyy:MM:dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : trimmed;
    }

    private static string FormatGpsTime(ExifEntry? entry)
    {
        if (entry is null || entry.Numbers.Length < 2 || !double.IsFinite(entry.Numbers[0]) || !double.IsFinite(entry.Numbers[1]))
        {
            return "";
        }

        var seconds = entry.Numbers.Length > 2 && double.IsFinite(entry.Numbers[2]) ? entry.Numbers[2] : 0;
        var total = Math.Max(0, entry.Numbers[0]) * 3600 + Math.Max(0, entry.Numbers[1]) * 60 + Math.Max(0, seconds);
        var hours = (int)Math.Floor(total / 3600) % 24;
        var minutes = (int)Math.Floor(total % 3600 / 60);
        var remainingSeconds = total % 60;
        if (remainingSeconds >= 59.995)
        {
            remainingSeconds = 0;
            minutes++;
            if (minutes >= 60)
            {
                minutes = 0;
                hours = (hours + 1) % 24;
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"{hours:00}:{minutes:00}:{remainingSeconds:00.##}");
    }

    // =====================================================================
    // Full EXIF tag list
    // =====================================================================

    private static void AddExifTagList(ExifData data, MediaMetadataSnapshot snapshot)
    {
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
                "EXIF tags",
                MediaMetadataService.ExifTagsSectionOrder,
                "Every EXIF tag stored in the file, by its standard name.");
            var label = key;
            if (section.Rows.Any(row => row.Key.Equals(label, StringComparison.OrdinalIgnoreCase)))
            {
                label = key + " (extra)";
            }

            MediaMetadataService.AddSectionRow(section, label, text);
        }

        if (data.Get(IfdKind.Thumbnail, 0x0202) is { Integers.Length: > 0 } thumbLength && thumbLength.Integers[0] > 0)
        {
            var thumbWidth = FirstInteger(data.Get(IfdKind.Thumbnail, 0x0100));
            var thumbHeight = FirstInteger(data.Get(IfdKind.Thumbnail, 0x0101));
            var size = $"JPEG, {thumbLength.Integers[0].ToString("N0", CultureInfo.InvariantCulture)} bytes";
            if (thumbWidth is > 0 && thumbHeight is > 0)
            {
                size = $"{thumbWidth} x {thumbHeight}, " + size;
            }

            Add("Embedded thumbnail", size);
        }

        foreach (var kind in new[] { IfdKind.Primary, IfdKind.Exif, IfdKind.Interop, IfdKind.Gps })
        {
            if (!data.Ifds.TryGetValue(kind, out var entries) || entries.Count == 0)
            {
                continue;
            }

            foreach (var entry in entries.Values.OrderBy(item => item.Tag))
            {
                if (IsStructuralTag(kind, entry.Tag))
                {
                    continue;
                }

                var name = DescribeTagName(kind, entry.Tag);
                var value = DescribeExifValue(data, kind, entry);
                Add(name, value);
            }
        }
    }

    private static bool IsStructuralTag(IfdKind kind, ushort tag)
    {
        return tag is TagExifIfd or TagGpsIfd or TagInteropIfd or 0x014A or 0x0111 or 0x0117 or 0x0116 or 0x012D or 0x0201 or 0x0202 or 0x02BC or 0x83BB or 0x8773 or 0xEA1C or 0xEA1D;
    }

    private static string DescribeTagName(IfdKind kind, ushort tag)
    {
        if (kind == IfdKind.Gps && GpsTagNames.TryGetValue(tag, out var gpsName))
        {
            return gpsName;
        }

        if (kind == IfdKind.Interop && InteropTagNames.TryGetValue(tag, out var interopName))
        {
            return interopName;
        }

        if (StandardTagNames.TryGetValue(tag, out var name))
        {
            return name;
        }

        return "Tag 0x" + tag.ToString("X4", CultureInfo.InvariantCulture);
    }

    private static string DescribeExifValue(ExifData data, IfdKind kind, ExifEntry entry)
    {
        if (kind == IfdKind.Gps)
        {
            return DescribeGpsValue(data, entry);
        }

        if (kind == IfdKind.Interop)
        {
            return entry.Tag == 0x0002 ? FormatExifVersion(entry.Bytes) : Generic(entry);
        }

        switch (entry.Tag)
        {
            case 0x0103:
                return FirstInteger(entry) is { } compression
                    ? compression switch
                    {
                        1 => "Uncompressed",
                        2 => "CCITT Group 3 1-D",
                        3 => "CCITT Group 3 2-D (T4)",
                        4 => "CCITT Group 4 (T6)",
                        5 => "LZW",
                        6 => "JPEG (old-style)",
                        7 => "JPEG",
                        8 => "Deflate",
                        32773 => "PackBits",
                        _ => Generic(entry)
                    }
                    : "";
            case 0x0106:
                return FirstInteger(entry) is { } photometric
                    ? photometric switch
                    {
                        0 => "White is zero",
                        1 => "Black is zero (grayscale)",
                        2 => "RGB",
                        3 => "Palette color",
                        4 => "Transparency mask",
                        5 => "CMYK",
                        6 => "YCbCr",
                        8 => "CIELab",
                        _ => Generic(entry)
                    }
                    : "";
            case 0x0112:
                return FirstInteger(entry) is { } orientation ? DescribeOrientation(orientation) : "";
            case 0x011C:
                return FirstInteger(entry) is { } planar
                    ? planar switch { 1 => "Chunky (interleaved)", 2 => "Planar", _ => Generic(entry) }
                    : "";
            case 0x0128:
                return FirstInteger(entry) is { } unit
                    ? unit switch { 1 => "None", 2 => "Inches", 3 => "Centimeters", _ => Generic(entry) }
                    : "";
            case 0x0132:
            case 0x9003:
            case 0x9004:
                return FormatExifDateFull(entry.Text);
            case 0x013E:
            case 0x013F:
            case 0x0211:
            case 0x0212:
            case 0x0214:
                return FormatNumbers(entry.Numbers);
            case 0x011A:
            case 0x011B:
                return FormatResolution(data, entry);
            case 0x829A:
                return FormatExposureTime(entry);
            case 0x829D:
                return entry.Numbers.Length > 0 && entry.Numbers[0] > 0
                    ? "f/" + entry.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture)
                    : "";
            case 0x8822:
                return FirstInteger(entry) is { } program ? DescribeExposureProgram(program) : "";
            case 0x8827:
                return entry.Integers.Length > 0 ? "ISO " + entry.Integers[0].ToString(CultureInfo.InvariantCulture) : Generic(entry);
            case 0x9000:
            case 0xA000:
                return FormatExifVersion(entry.Bytes);
            case 0x9101:
                return DescribeComponents(entry.Bytes);
            case 0x9201:
                return entry.Numbers.Length > 0 && double.IsFinite(entry.Numbers[0])
                    ? FormatExposureSeconds(Math.Pow(2, -entry.Numbers[0]))
                    : "";
            case 0x9202:
            case 0x9205:
                return entry.Numbers.Length > 0 && entry.Numbers[0] > 0
                    ? "f/" + Math.Pow(2, entry.Numbers[0] / 2).ToString("0.##", CultureInfo.InvariantCulture)
                    : "";
            case 0x9203:
            case 0x9204:
                return entry.Numbers.Length > 0 && double.IsFinite(entry.Numbers[0])
                    ? entry.Numbers[0].ToString("+0.##;-0.##", CultureInfo.InvariantCulture) + " EV"
                    : "";
            case 0x9206:
                return DescribeSubjectDistance(entry);
            case 0x9207:
                return FirstInteger(entry) is { } metering ? DescribeMeteringMode(metering) : "";
            case 0x9208:
                return FirstInteger(entry) is { } light ? DescribeLightSource(light) : "";
            case 0x9209:
                return DescribeFlashTag(entry);
            case 0x920A:
                return entry.Numbers.Length > 0 && entry.Numbers[0] > 0
                    ? entry.Numbers[0].ToString("0.#", CultureInfo.InvariantCulture) + " mm"
                    : "";
            case 0x9214:
            case 0xA214:
                return string.Join(", ", entry.Integers);
            case 0x927C:
                return $"Manufacturer-specific data ({entry.Count.ToString("N0", CultureInfo.InvariantCulture)} bytes)";
            case 0x9286:
                return DecodeCharsetText(entry.Bytes);
            case 0x9C9B:
            case 0x9C9C:
            case 0x9C9D:
            case 0x9C9E:
            case 0x9C9F:
                return DecodeUtf16(entry.Bytes);
            case 0xA001:
                return FirstInteger(entry) is { } colorSpace ? DescribeColorSpace(colorSpace) : "";
            case 0xA210:
                return FirstInteger(entry) is { } planeUnit
                    ? planeUnit switch
                    {
                        2 => "Inches",
                        3 => "Centimeters",
                        4 => "Millimeters",
                        5 => "Micrometers",
                        _ => Generic(entry)
                    }
                    : "";
            case 0xA217:
                return FirstInteger(entry) is { } sensing ? DescribeSensingMethod(sensing) : "";
            case 0xA300:
                return entry.Bytes.Length > 0 && entry.Bytes[0] == 3 ? "Digital still camera" : Generic(entry);
            case 0xA301:
                return entry.Bytes.Length > 0 && entry.Bytes[0] == 1 ? "Directly photographed" : Generic(entry);
            case 0xA302:
                return entry.Bytes.Length > 0 ? Convert.ToHexString(entry.Bytes).Chunked() : "";
            case 0xA401:
                return FirstInteger(entry) is { } rendered ? (rendered == 1 ? "Custom process" : rendered == 0 ? "Normal process" : Generic(entry)) : "";
            case 0xA402:
                return FirstInteger(entry) is { } exposureMode ? DescribeExposureMode(exposureMode) : "";
            case 0xA403:
                return FirstInteger(entry) is { } whiteBalance ? DescribeWhiteBalance(whiteBalance) : "";
            case 0xA404:
                return entry.Numbers.Length > 0 && double.IsFinite(entry.Numbers[0])
                    ? (entry.Numbers[0] <= 0 ? "Not used" : entry.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture) + "x")
                    : "";
            case 0xA405:
                return FirstInteger(entry) is > 0 and var focal35 ? focal35.ToString(CultureInfo.InvariantCulture) + " mm" : "";
            case 0xA406:
                return FirstInteger(entry) is { } scene ? DescribeSceneCaptureType(scene) : "";
            case 0xA407:
                return FirstInteger(entry) is { } gain ? DescribeGainControl(gain) : "";
            case 0xA408:
            case 0xA409:
            case 0xA40A:
                return FirstInteger(entry) is { } n ? DescribeNormalLowHigh(n) : "";
            case 0xA40C:
                return FirstInteger(entry) is { } range ? DescribeSubjectDistanceRange(range) : "";
            case 0xA432:
                return LensSpecification(entry);
            case 0xC4A5:
                return $"Print image matching data ({entry.Count.ToString("N0", CultureInfo.InvariantCulture)} bytes)";
            default:
                return Generic(entry);
        }
    }

    private static string DescribeGpsValue(ExifData data, ExifEntry entry)
    {
        switch (entry.Tag)
        {
            case 0x0000:
                return string.Join(".", entry.Bytes);
            case 0x0001:
            case 0x0003:
                return entry.Text.ToUpperInvariant() switch
                {
                    "N" => "North",
                    "S" => "South",
                    "E" => "East",
                    "W" => "West",
                    _ => entry.Text
                };
            case 0x0002:
            case 0x0004:
            case 0x0014:
            case 0x0016:
                return entry.Numbers.Length >= 3
                    ? string.Create(CultureInfo.InvariantCulture, $"{(int)entry.Numbers[0]}° {(int)entry.Numbers[1]}′ {entry.Numbers[2]:0.##}″")
                    : FormatNumbers(entry.Numbers);
            case 0x0005:
                return FirstInteger(entry) switch
                {
                    0 => "Above sea level",
                    1 => "Below sea level",
                    _ => Generic(entry)
                };
            case 0x0006:
            case 0x001A:
                return entry.Numbers.Length > 0 && double.IsFinite(entry.Numbers[0])
                    ? entry.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture) + " m"
                    : "";
            case 0x0007:
                return FormatGpsTime(entry);
            case 0x0009:
                return entry.Text.ToUpperInvariant() switch { "A" => "Measurement active", "V" => "Measurement void", _ => entry.Text };
            case 0x000A:
                return entry.Text switch { "2" => "2-D", "3" => "3-D", _ => entry.Text };
            case 0x000B:
            case 0x001F:
                return entry.Numbers.Length > 0 && double.IsFinite(entry.Numbers[0])
                    ? entry.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture)
                    : "";
            case 0x000C:
            case 0x000E:
            case 0x0010:
            case 0x0017:
            case 0x0019:
                return entry.Text.ToUpperInvariant() switch
                {
                    "T" => "True north",
                    "M" when entry.Tag == 0x000E || entry.Tag == 0x0010 || entry.Tag == 0x0017 => "Magnetic north",
                    "K" => "km/h",
                    "M" when entry.Tag == 0x0019 => "Miles",
                    "N" when entry.Tag == 0x0019 => "Nautical miles",
                    "N" => "Knots",
                    _ => entry.Text
                };
            case 0x000D:
            case 0x000F:
            case 0x0011:
            case 0x0018:
                return entry.Numbers.Length > 0 && double.IsFinite(entry.Numbers[0])
                    ? entry.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture)
                    : "";
            case 0x001B:
            case 0x001C:
                return DecodeCharsetText(entry.Bytes);
            case 0x001D:
                return FormatGpsDate(entry.Text);
            case 0x001E:
                return FirstInteger(entry) switch
                {
                    0 => "None",
                    1 => "Applied",
                    _ => Generic(entry)
                };
            default:
                return Generic(entry);
        }
    }

    private static string Generic(ExifEntry entry)
    {
        switch (entry.Type)
        {
            case 2:
                return entry.Text;
            case 5:
            case 10:
                return FormatNumbers(entry.Numbers);
            case 1:
            case 6:
            case 7:
                if (entry.Bytes.Length == 0)
                {
                    return "";
                }

                return entry.Bytes.Length <= 16
                    ? Convert.ToHexString(entry.Bytes).Chunked()
                    : $"({entry.Count.ToString("N0", CultureInfo.InvariantCulture)} bytes)";
            default:
                if (entry.Integers.Length > 0)
                {
                    return string.Join(", ", entry.Integers);
                }

                return entry.Numbers.Length > 0 ? FormatNumbers(entry.Numbers) : "";
        }
    }

    private static string Chunked(this string hex)
    {
        if (hex.Length <= 2)
        {
            return hex;
        }

        var builder = new StringBuilder(hex.Length + hex.Length / 2);
        for (var i = 0; i < hex.Length; i += 2)
        {
            if (i > 0)
            {
                builder.Append(' ');
            }

            builder.Append(hex, i, Math.Min(2, hex.Length - i));
        }

        return builder.ToString();
    }

    private static string FormatNumbers(double[] numbers) =>
        string.Join(", ", numbers.Where(double.IsFinite).Select(value => value.ToString("0.####", CultureInfo.InvariantCulture)));

    private static string FormatResolution(ExifData data, ExifEntry entry)
    {
        if (entry.Numbers.Length == 0 || !double.IsFinite(entry.Numbers[0]))
        {
            return "";
        }

        var unit = FirstInteger(data.Get(IfdKind.Primary, 0x0128)) switch
        {
            2 => " dpi",
            3 => " px/cm",
            _ => ""
        };
        return entry.Numbers[0].ToString("0.##", CultureInfo.InvariantCulture) + unit;
    }

    private static string FormatExifDateFull(string text)
    {
        var trimmed = (text ?? "").Trim('\0', ' ');
        return DateTime.TryParseExact(trimmed, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : trimmed;
    }

    private static string FormatExifVersion(byte[] bytes)
    {
        var text = Encoding.ASCII.GetString(bytes).Trim('\0', ' ');
        if (text.Length == 4 && text.All(char.IsAsciiDigit))
        {
            var major = int.Parse(text[..2], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            return major + "." + text[2..];
        }

        return text;
    }

    private static string DescribeComponents(byte[] bytes)
    {
        var names = new List<string>();
        foreach (var value in bytes)
        {
            if (value == 0)
            {
                break;
            }

            names.Add(value switch
            {
                1 => "Y",
                2 => "Cb",
                3 => "Cr",
                4 => "R",
                5 => "G",
                6 => "B",
                _ => "?"
            });
        }

        return string.Join("", names);
    }

    private static string DecodeCharsetText(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return "";
        }

        var start = 0;
        var encoding = Encoding.UTF8;
        if (bytes.Length >= 8)
        {
            var prefix = Encoding.ASCII.GetString(bytes, 0, 8);
            if (prefix.StartsWith("ASCII", StringComparison.Ordinal))
            {
                start = 8;
                encoding = Encoding.UTF8;
            }
            else if (prefix.StartsWith("UNICODE", StringComparison.Ordinal))
            {
                start = 8;
                // Big-endian UTF-16 unless the first character clearly uses little-endian bytes.
                encoding = bytes.Length > start + 1 && bytes[start] != 0 && bytes[start + 1] == 0 ? Encoding.Unicode : Encoding.BigEndianUnicode;
            }
            else if (prefix.StartsWith("JIS", StringComparison.Ordinal))
            {
                start = 8;
                encoding = Encoding.UTF8;
            }
            else if (prefix.All(character => character == '\0'))
            {
                start = 8;
                encoding = Encoding.UTF8;
            }
        }

        return encoding.GetString(bytes, start, bytes.Length - start).Trim('\0', ' ');
    }

    private static string DecodeUtf16(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return "";
        }

        return Encoding.Unicode.GetString(bytes, 0, bytes.Length - bytes.Length % 2).Trim('\0', ' ');
    }

    // =====================================================================
    // Shared value descriptions
    // =====================================================================

    internal static string DescribeOrientation(long value) => value switch
    {
        1 => "Normal",
        2 => "Mirrored horizontally",
        3 => "Rotated 180°",
        4 => "Mirrored vertically",
        5 => "Mirrored horizontally, rotated 90° clockwise",
        6 => "Rotated 90° clockwise",
        7 => "Mirrored horizontally, rotated 90° counter-clockwise",
        8 => "Rotated 90° counter-clockwise",
        _ => ""
    };

    private static string DescribeExposureProgram(long value) => value switch
    {
        1 => "Manual",
        2 => "Normal program",
        3 => "Aperture priority",
        4 => "Shutter priority",
        5 => "Creative program (biased toward depth of field)",
        6 => "Action program (biased toward fast shutter)",
        7 => "Portrait mode",
        8 => "Landscape mode",
        _ => ""
    };

    private static string DescribeMeteringMode(long value) => value switch
    {
        1 => "Average",
        2 => "Center-weighted average",
        3 => "Spot",
        4 => "Multi-spot",
        5 => "Multi-segment",
        6 => "Partial",
        255 => "Other",
        _ => ""
    };

    private static string DescribeLightSource(long value) => value switch
    {
        1 => "Daylight",
        2 => "Fluorescent",
        3 => "Tungsten (incandescent)",
        4 => "Flash",
        9 => "Fine weather",
        10 => "Cloudy weather",
        11 => "Shade",
        12 => "Daylight fluorescent (D 5700-7100K)",
        13 => "Day white fluorescent (N 4600-5400K)",
        14 => "Cool white fluorescent (W 3900-4500K)",
        15 => "White fluorescent (WW 3200-3700K)",
        17 => "Standard light A",
        18 => "Standard light B",
        19 => "Standard light C",
        20 => "D55",
        21 => "D65",
        22 => "D75",
        23 => "D50",
        24 => "ISO studio tungsten",
        255 => "Other light source",
        _ => ""
    };

    private static string DescribeFlashDetails(long value)
    {
        var parts = new List<string>();
        var mode = (value >> 3) & 3;
        if (mode == 1)
        {
            parts.Add("compulsory flash firing");
        }
        else if (mode == 2)
        {
            parts.Add("compulsory flash suppression");
        }
        else if (mode == 3)
        {
            parts.Add("auto mode");
        }

        var returnStatus = (value >> 1) & 3;
        if (returnStatus == 2)
        {
            parts.Add("no strobe return light detected");
        }
        else if (returnStatus == 3)
        {
            parts.Add("strobe return light detected");
        }

        if ((value & 0x20) != 0)
        {
            parts.Add("flash function present");
        }

        if ((value & 0x40) != 0)
        {
            parts.Add("red-eye reduction");
        }

        return string.Join(", ", parts);
    }

    private static string DescribeFlashTag(ExifEntry entry)
    {
        if (entry.Integers.Length == 0)
        {
            return "";
        }

        var value = entry.Integers[0];
        var fired = (value & 1) != 0 ? "Fired" : "Did not fire";
        var details = DescribeFlashDetails(value);
        return details.Length > 0 ? fired + ", " + details : fired;
    }

    private static string DescribeWhiteBalance(long value) => value switch
    {
        0 => "Auto",
        1 => "Manual",
        _ => ""
    };

    private static string DescribeExposureMode(long value) => value switch
    {
        0 => "Auto",
        1 => "Manual",
        2 => "Auto bracket",
        _ => ""
    };

    private static string DescribeSceneCaptureType(long value) => value switch
    {
        0 => "Standard",
        1 => "Landscape",
        2 => "Portrait",
        3 => "Night scene",
        _ => ""
    };

    private static string DescribeSubjectDistance(ExifEntry entry)
    {
        if (entry.Numbers.Length == 0 || !double.IsFinite(entry.Numbers[0]))
        {
            return "";
        }

        if (entry.HasFirstRational && entry.FirstNumerator == uint.MaxValue)
        {
            return "Infinity";
        }

        var distance = entry.Numbers[0];
        return distance <= 0
            ? "Unknown"
            : distance.ToString("0.##", CultureInfo.InvariantCulture) + " m";
    }

    private static string DescribeSubjectDistanceRange(long value) => value switch
    {
        1 => "Macro",
        2 => "Close view",
        3 => "Distant view",
        _ => ""
    };

    private static string DescribeGainControl(long value) => value switch
    {
        0 => "None",
        1 => "Low gain up",
        2 => "High gain up",
        3 => "Low gain down",
        4 => "High gain down",
        _ => ""
    };

    private static string DescribeNormalLowHigh(long value) => value switch
    {
        0 => "Normal",
        1 => "Low",
        2 => "High",
        _ => ""
    };

    private static string DescribeSensingMethod(long value) => value switch
    {
        1 => "Not defined",
        2 => "One-chip color area sensor",
        3 => "Two-chip color area sensor",
        4 => "Three-chip color area sensor",
        5 => "Color sequential area sensor",
        7 => "Trilinear sensor",
        8 => "Color sequential linear sensor",
        _ => ""
    };

    private static string DescribeColorSpace(long value) => value switch
    {
        1 => "sRGB",
        2 => "Adobe RGB",
        0xFFFD => "Wide Gamut RGB",
        0xFFFE => "ICC profile",
        65535 => "Uncalibrated",
        _ => ""
    };

    private static string FormatExposureTime(ExifEntry entry)
    {
        if (entry.HasFirstRational && entry.FirstNumerator > 0 && entry.FirstDenominator > 0)
        {
            if (entry.FirstNumerator == 1 && entry.FirstDenominator > 1)
            {
                return "1/" + entry.FirstDenominator.ToString(CultureInfo.InvariantCulture) + " s";
            }

            if (entry.Numbers.Length > 0 && double.IsFinite(entry.Numbers[0]))
            {
                var seconds = entry.Numbers[0];
                if (seconds >= 1)
                {
                    return seconds.ToString("0.##", CultureInfo.InvariantCulture) + " s";
                }

                return "1/" + Math.Max(1, (int)Math.Round(entry.FirstDenominator / (double)entry.FirstNumerator)).ToString(CultureInfo.InvariantCulture) + " s";
            }
        }

        return entry.Numbers.Length > 0 && entry.Numbers[0] > 0 && double.IsFinite(entry.Numbers[0])
            ? FormatExposureSeconds(entry.Numbers[0])
            : "";
    }

    private static string FormatExposureSeconds(double seconds)
    {
        if (!(seconds > 0) || !double.IsFinite(seconds))
        {
            return "";
        }

        if (seconds >= 0.5)
        {
            return seconds.ToString("0.##", CultureInfo.InvariantCulture) + " s";
        }

        return "1/" + Math.Max(1, (int)Math.Round(1 / seconds)).ToString(CultureInfo.InvariantCulture) + " s";
    }

    private static string LensSpecification(ExifEntry? entry)
    {
        if (entry is null || entry.Numbers.Length < 4)
        {
            return "";
        }

        // EXIF LensSpecification order: min focal length, max focal length, aperture at min focal, aperture at max focal.
        var minFocal = entry.Numbers[0];
        var maxFocal = entry.Numbers[1];
        var minF = entry.Numbers[2];
        var maxF = entry.Numbers[3];
        if (!double.IsFinite(minF) || !double.IsFinite(maxF) || !double.IsFinite(minFocal) || !double.IsFinite(maxFocal) ||
            minF <= 0 || maxF <= 0 || minFocal <= 0 || maxFocal <= 0)
        {
            return "";
        }

        var focalText = Math.Abs(minFocal - maxFocal) < 0.05
            ? minFocal.ToString("0.#", CultureInfo.InvariantCulture) + " mm"
            : minFocal.ToString("0.#", CultureInfo.InvariantCulture) + "-" + maxFocal.ToString("0.#", CultureInfo.InvariantCulture) + " mm";
        var apertureText = Math.Abs(minF - maxF) < 0.05
            ? "f/" + minF.ToString("0.##", CultureInfo.InvariantCulture)
            : "f/" + minF.ToString("0.##", CultureInfo.InvariantCulture) + "-" + maxF.ToString("0.##", CultureInfo.InvariantCulture);
        return focalText + ", " + apertureText;
    }

    private static string Text(ExifData data, IfdKind kind, ushort tag) =>
        (data.Get(kind, tag)?.Text ?? "").Trim();

    private static string FirstNonEmpty(params string[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

    private static long? FirstInteger(ExifEntry? entry) =>
        entry is { Integers.Length: > 0 } ? entry.Integers[0] : null;

    private static string FormatExifDate(string text)
    {
        var trimmed = (text ?? "").Trim('\0', ' ');
        return DateTime.TryParseExact(trimmed, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var taken)
            ? taken.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : trimmed;
    }

    // =====================================================================
    // EXIF block extraction from each file format
    // =====================================================================

    private static byte[]? ReadStart(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = (int)Math.Min(stream.Length, maxBytes);
        if (length <= 0)
        {
            return null;
        }

        var bytes = new byte[length];
        stream.ReadExactly(bytes, 0, length);
        return bytes;
    }

    private static byte[]? FindJpegExif(string path)
    {
        var bytes = ReadStart(path, 2 * 1024 * 1024);
        if (bytes is null || bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
        {
            return null;
        }

        var position = 2;
        while (position + 4 <= bytes.Length)
        {
            if (bytes[position] != 0xFF)
            {
                position++;
                continue;
            }

            var marker = bytes[position + 1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }

            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD8)
            {
                position += 2;
                continue;
            }

            // Start of scan / end of image: metadata segments come before the image data.
            if (marker is 0xDA or 0xD9)
            {
                break;
            }

            var length = (bytes[position + 2] << 8) | bytes[position + 3];
            if (length < 2 || position + 2 + length > bytes.Length)
            {
                break;
            }

            if (marker == 0xE1 && length >= 8)
            {
                var dataStart = position + 4;
                if (bytes[dataStart] == (byte)'E' && bytes[dataStart + 1] == (byte)'x' && bytes[dataStart + 2] == (byte)'i' &&
                    bytes[dataStart + 3] == (byte)'f' && bytes[dataStart + 4] == 0 && bytes[dataStart + 5] == 0)
                {
                    return bytes.AsSpan(dataStart + 6, length - 8).ToArray();
                }
            }

            position += 2 + length;
        }

        return null;
    }

    private static byte[]? FindPngExif(string path, byte[]? fileBytes)
    {
        var bytes = fileBytes ?? ReadFileBytes(path);
        if (bytes is null || bytes.Length < 8 || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47)
        {
            return null;
        }

        long position = 8;
        while (position + 12 <= bytes.Length)
        {
            var length = ((long)bytes[position] << 24) | ((long)bytes[position + 1] << 16) | ((long)bytes[position + 2] << 8) | bytes[position + 3];
            if (length < 0 || position + 12 + length > bytes.Length)
            {
                break;
            }

            var type = Encoding.ASCII.GetString(bytes, (int)position + 4, 4);
            if (type == "eXIf" && length > 0)
            {
                var data = bytes.AsSpan((int)position + 8, (int)length).ToArray();
                // The eXIf chunk holds the TIFF block directly; some writers keep the JPEG "Exif\0\0" prefix.
                if (data.Length > 6 && data[0] == 'E' && data[1] == 'x' && data[2] == 'i' && data[3] == 'f' && data[4] == 0 && data[5] == 0)
                {
                    return data[6..];
                }

                return data;
            }

            if (type == "IEND")
            {
                break;
            }

            position += 12 + length;
        }

        return null;
    }

    private static byte[]? FindWebpExif(string path, byte[]? fileBytes)
    {
        var chunk = ImageMetadataExtras.FindWebpChunk(path, fileBytes, "EXIF");
        if (chunk is null || chunk.Length == 0)
        {
            return null;
        }

        // Most writers store the TIFF block directly; some keep the JPEG "Exif\0\0" prefix.
        if (chunk.Length > 6 && chunk[0] == 'E' && chunk[1] == 'x' && chunk[2] == 'i' && chunk[3] == 'f' && chunk[4] == 0 && chunk[5] == 0)
        {
            return chunk[6..];
        }

        return chunk;
    }

    private static byte[]? ReadFileBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length <= 0 || stream.Length > 512L * 1024 * 1024)
        {
            return null;
        }

        using var memory = new MemoryStream((int)stream.Length);
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    // =====================================================================
    // TIFF / EXIF structure
    // =====================================================================

    private static bool TryReadExif(byte[] tiff, out ExifData data)
    {
        data = new ExifData();
        if (tiff.Length < 8)
        {
            return false;
        }

        bool littleEndian;
        if (tiff[0] == (byte)'I' && tiff[1] == (byte)'I')
        {
            littleEndian = true;
        }
        else if (tiff[0] == (byte)'M' && tiff[1] == (byte)'M')
        {
            littleEndian = false;
        }
        else
        {
            return false;
        }

        if (ReadU16(tiff, 2, littleEndian) != 42)
        {
            return false;
        }

        var visited = new HashSet<uint>();
        var primaryOffset = ReadU32(tiff, 4, littleEndian);
        var next = ReadIfdInto(tiff, primaryOffset, IfdKind.Primary, littleEndian, data, visited);
        if (!data.Ifds.ContainsKey(IfdKind.Primary))
        {
            return false;
        }

        if (TryReadPointer(data.Get(IfdKind.Primary, TagExifIfd), out var exifOffset))
        {
            ReadIfdInto(tiff, exifOffset, IfdKind.Exif, littleEndian, data, visited);
        }

        if (TryReadPointer(data.Get(IfdKind.Primary, TagGpsIfd), out var gpsOffset))
        {
            ReadIfdInto(tiff, gpsOffset, IfdKind.Gps, littleEndian, data, visited);
        }

        if (TryReadPointer(data.Get(IfdKind.Exif, TagInteropIfd), out var interopOffset))
        {
            ReadIfdInto(tiff, interopOffset, IfdKind.Interop, littleEndian, data, visited);
        }

        if (next != 0)
        {
            ReadIfdInto(tiff, next, IfdKind.Thumbnail, littleEndian, data, visited);
        }

        return data.Ifds.Values.Any(entries => entries.Count > 0);
    }

    private static bool TryReadPointer(ExifEntry? entry, out uint offset)
    {
        offset = 0;
        if (entry is null || entry.Integers.Length == 0)
        {
            return false;
        }

        var value = entry.Integers[0];
        if (value <= 0 || value > int.MaxValue)
        {
            return false;
        }

        offset = (uint)value;
        return true;
    }

    private static uint ReadIfdInto(byte[] tiff, uint offsetValue, IfdKind kind, bool littleEndian, ExifData data, HashSet<uint> visited)
    {
        if (offsetValue == 0 || offsetValue > int.MaxValue - 2 || !visited.Add(offsetValue))
        {
            return 0;
        }

        var offset = (int)offsetValue;
        if (offset + 2 > tiff.Length)
        {
            return 0;
        }

        var count = ReadU16(tiff, offset, littleEndian);
        var available = Math.Max(0, (tiff.Length - offset - 2) / 12);
        if (count > available)
        {
            count = (ushort)Math.Min(available, ushort.MaxValue);
        }

        if (!data.Ifds.TryGetValue(kind, out var entries))
        {
            entries = new Dictionary<ushort, ExifEntry>();
            data.Ifds[kind] = entries;
        }

        for (var i = 0; i < count; i++)
        {
            var entryOffset = offset + 2 + i * 12;
            var tag = ReadU16(tiff, entryOffset, littleEndian);
            var type = ReadU16(tiff, entryOffset + 2, littleEndian);
            var items = ReadU32(tiff, entryOffset + 4, littleEndian);
            var unitSize = type switch
            {
                1 or 2 or 6 or 7 => 1,
                3 or 8 => 2,
                4 or 9 or 11 or 13 => 4,
                5 or 10 or 12 => 8,
                _ => 0
            };
            if (unitSize == 0 || items == 0)
            {
                continue;
            }

            var totalSize = (long)unitSize * items;
            var valueOffset = totalSize <= 4 ? entryOffset + 8 : (long)ReadU32(tiff, entryOffset + 8, littleEndian);
            if (valueOffset < 0 || valueOffset + totalSize > tiff.Length)
            {
                continue;
            }

            var parsed = ParseEntry(tiff, (int)valueOffset, tag, type, items, littleEndian);
            if (parsed is not null && !entries.ContainsKey(tag))
            {
                entries[tag] = parsed;
            }
        }

        var nextPosition = offset + 2 + count * 12;
        return nextPosition + 4 <= tiff.Length ? ReadU32(tiff, nextPosition, littleEndian) : 0;
    }

    private static ExifEntry? ParseEntry(byte[] tiff, int start, ushort tag, ushort type, uint count, bool littleEndian)
    {
        switch (type)
        {
            case 2:
                return new ExifEntry
                {
                    Tag = tag,
                    Type = type,
                    Count = count,
                    Text = ReadAscii(tiff, start, (int)Math.Min(count, 4096))
                };

            case 1:
            case 7:
            {
                var length = (int)Math.Min(count, 65536);
                var bytes = tiff.AsSpan(start, length).ToArray();
                long[] integers = Array.Empty<long>();
                if (type == 1)
                {
                    var values = new long[Math.Min(length, 256)];
                    for (var i = 0; i < values.Length; i++)
                    {
                        values[i] = bytes[i];
                    }

                    integers = values;
                }

                return new ExifEntry { Tag = tag, Type = type, Count = count, Bytes = bytes, Integers = integers };
            }

            case 6:
            {
                var length = (int)Math.Min(count, 256);
                var values = new long[length];
                for (var i = 0; i < length; i++)
                {
                    values[i] = unchecked((sbyte)tiff[start + i]);
                }

                return new ExifEntry { Tag = tag, Type = type, Count = count, Integers = values };
            }

            case 3:
            case 8:
            {
                var length = (int)Math.Min(count, 256);
                var values = new long[length];
                for (var i = 0; i < length; i++)
                {
                    var raw = ReadU16(tiff, start + i * 2, littleEndian);
                    values[i] = type == 8 ? unchecked((short)raw) : raw;
                }

                return new ExifEntry { Tag = tag, Type = type, Count = count, Integers = values };
            }

            case 4:
            case 9:
            case 13:
            {
                var length = (int)Math.Min(count, 256);
                var values = new long[length];
                for (var i = 0; i < length; i++)
                {
                    var raw = ReadU32(tiff, start + i * 4, littleEndian);
                    values[i] = type == 9 ? unchecked((int)raw) : raw;
                }

                return new ExifEntry { Tag = tag, Type = type, Count = count, Integers = values };
            }

            case 5:
            case 10:
            {
                var length = (int)Math.Min(count, 64);
                var numbers = new double[length];
                uint firstNumerator = 0;
                uint firstDenominator = 0;
                for (var i = 0; i < length; i++)
                {
                    var numerator = ReadU32(tiff, start + i * 8, littleEndian);
                    var denominator = ReadU32(tiff, start + i * 8 + 4, littleEndian);
                    if (i == 0)
                    {
                        firstNumerator = numerator;
                        firstDenominator = denominator;
                    }

                    if (type == 5)
                    {
                        numbers[i] = denominator != 0 ? numerator / (double)denominator : 0;
                    }
                    else
                    {
                        var signedNumerator = unchecked((int)numerator);
                        var signedDenominator = unchecked((int)denominator);
                        numbers[i] = signedDenominator != 0 ? signedNumerator / (double)signedDenominator : 0;
                    }
                }

                if (type == 10)
                {
                    firstNumerator = (uint)Math.Abs((long)unchecked((int)firstNumerator));
                    firstDenominator = (uint)Math.Abs((long)unchecked((int)firstDenominator));
                }

                return new ExifEntry
                {
                    Tag = tag,
                    Type = type,
                    Count = count,
                    Numbers = numbers,
                    FirstNumerator = firstNumerator,
                    FirstDenominator = firstDenominator,
                    HasFirstRational = true
                };
            }

            case 11:
            {
                var length = (int)Math.Min(count, 64);
                var numbers = new double[length];
                for (var i = 0; i < length; i++)
                {
                    var raw = ReadU32(tiff, start + i * 4, littleEndian);
                    numbers[i] = BitConverter.Int32BitsToSingle(unchecked((int)raw));
                }

                return new ExifEntry { Tag = tag, Type = type, Count = count, Numbers = numbers };
            }

            case 12:
            {
                var length = (int)Math.Min(count, 64);
                var numbers = new double[length];
                for (var i = 0; i < length; i++)
                {
                    var raw = ((long)ReadU32(tiff, start + i * 8 + 4, littleEndian) << 32) | ReadU32(tiff, start + i * 8, littleEndian);
                    if (!littleEndian)
                    {
                        raw = ((long)ReadU32(tiff, start + i * 8, littleEndian) << 32) | ReadU32(tiff, start + i * 8 + 4, littleEndian);
                    }

                    numbers[i] = BitConverter.Int64BitsToDouble(raw);
                }

                return new ExifEntry { Tag = tag, Type = type, Count = count, Numbers = numbers };
            }

            default:
                return null;
        }
    }

    private static string ReadAscii(byte[] bytes, int start, int length)
    {
        var text = Encoding.ASCII.GetString(bytes, start, length);
        var end = text.IndexOf('\0');
        if (end >= 0)
        {
            text = text[..end];
        }

        return text.Trim();
    }

    private static ushort ReadU16(byte[] bytes, int offset, bool littleEndian)
    {
        if (offset < 0 || offset + 1 >= bytes.Length)
        {
            return 0;
        }

        return littleEndian
            ? (ushort)(bytes[offset] | (bytes[offset + 1] << 8))
            : (ushort)((bytes[offset] << 8) | bytes[offset + 1]);
    }

    private static uint ReadU32(byte[] bytes, int offset, bool littleEndian)
    {
        if (offset < 0 || offset + 3 >= bytes.Length)
        {
            return 0;
        }

        return littleEndian
            ? (uint)(bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16) | (bytes[offset + 3] << 24))
            : ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];
    }
}
