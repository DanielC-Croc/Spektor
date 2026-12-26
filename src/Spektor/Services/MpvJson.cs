using System.Text.Json;
using Spektor.Models;

namespace Spektor.Services;

/// <summary>Parsers for the mpv properties Spektor observes.</summary>
public static class MpvJson
{
    public static List<TrackInfo> ParseTracks(JsonElement? value)
    {
        var result = new List<TrackInfo>();
        if (value is null || value.Value.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in value.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = Json.Int(item, "id");
            var type = Json.String(item, "type") ?? "";
            if (id is null || type.Length == 0)
            {
                continue;
            }

            result.Add(new TrackInfo
            {
                Id = id.Value,
                Type = type,
                Title = Json.String(item, "title") ?? "",
                Lang = Json.String(item, "lang") ?? "",
                Codec = Json.String(item, "codec") ?? "",
                CodecDescription = Json.String(item, "codec-desc") ?? "",
                Channels = Json.Int(item, "demux-channel-count") ?? 0,
                Selected = Json.Bool(item, "selected") ?? false,
                External = Json.Bool(item, "external") ?? false,
                IsDefault = Json.Bool(item, "default") ?? false
            });
        }

        return result;
    }

    public static double? CacheForwardBytes(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } state)
        {
            return null;
        }

        return Json.Long(state, "fw-bytes");
    }

    public static double? CacheEnd(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } state)
        {
            return null;
        }

        return Json.Double(state, "cache-end") ?? Json.Double(state, "reader-pts");
    }

    public static string FormatTimestamp(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
        {
            seconds = 0;
        }

        var total = (long)Math.Floor(seconds);
        var hours = total / 3600;
        var minutes = total % 3600 / 60;
        var secs = total % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{secs:00}" : $"{minutes:00}:{secs:00}";
    }
}
