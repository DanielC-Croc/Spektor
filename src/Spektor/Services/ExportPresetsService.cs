using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Spektor.Services;

namespace Spektor.Models
{
    /// <summary>One saved export preset: a name and the export options it applies.</summary>
    public sealed record ExportPreset(string Name, ExportOptions Options);
}

namespace Spektor.Services
{
    using Spektor.Models;

    /// <summary>
    /// Saves and loads export presets in %LOCALAPPDATA%\Spektor\export-presets.json.
    /// Loading is forgiving: one bad entry is skipped and a corrupt file is backed up.
    /// </summary>
    public sealed class ExportPresetsService
    {
        public const int MaxNameLength = 40;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly object _gate = new();
        private readonly SemaphoreSlim _ioGate = new(1, 1);
        private readonly List<ExportPreset> _presets = new();

        public ExportPresetsService(string? filePath = null)
        {
            FilePath = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : Path.GetFullPath(filePath);
        }

        public static string DefaultFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Spektor",
            "export-presets.json");

        public string FilePath { get; }

        public IReadOnlyList<ExportPreset> Presets
        {
            get
            {
                lock (_gate)
                {
                    return _presets.ToList();
                }
            }
        }

        public async Task LoadAsync()
        {
            await _ioGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!File.Exists(FilePath))
                {
                    return;
                }

                string json;
                try
                {
                    json = await File.ReadAllTextAsync(FilePath).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    return;
                }

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(json, new JsonDocumentOptions
                    {
                        AllowTrailingCommas = true,
                        CommentHandling = JsonCommentHandling.Skip
                    });
                }
                catch (JsonException)
                {
                    TryBackupCorruptFile();
                    lock (_gate)
                    {
                        _presets.Clear();
                    }

                    return;
                }

                using (document)
                {
                    var parsed = ParseDocument(document.RootElement);
                    lock (_gate)
                    {
                        _presets.Clear();
                        _presets.AddRange(parsed);
                    }
                }
            }
            finally
            {
                _ioGate.Release();
            }
        }

        public async Task SaveAsync()
        {
            string json;
            lock (_gate)
            {
                json = Serialize(_presets);
            }

            await _ioGate.WaitAsync().ConfigureAwait(false);
            try
            {
                try
                {
                    var directory = Path.GetDirectoryName(FilePath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    var tempPath = FilePath + ".tmp";
                    await File.WriteAllTextAsync(tempPath, json, new UTF8Encoding(false)).ConfigureAwait(false);
                    File.Move(tempPath, FilePath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // Preset saving must not break the export window.
                }
            }
            finally
            {
                _ioGate.Release();
            }
        }

        public void AddOrReplace(string name, ExportOptions options)
        {
            var clean = NormalizeName(name);
            if (clean.Length == 0)
            {
                return;
            }

            var normalized = (options ?? ExportOptions.Default).Normalize();
            lock (_gate)
            {
                var index = _presets.FindIndex(p => string.Equals(p.Name, clean, StringComparison.OrdinalIgnoreCase));
                if (index >= 0)
                {
                    // Keep the existing display name (with its original casing) on replace.
                    _presets[index] = new ExportPreset(_presets[index].Name, normalized);
                }
                else
                {
                    _presets.Add(new ExportPreset(clean, normalized));
                }
            }
        }

        public bool Delete(string name)
        {
            var clean = (name ?? "").Trim();
            if (clean.Length == 0)
            {
                return false;
            }

            lock (_gate)
            {
                var index = _presets.FindIndex(p => string.Equals(p.Name, clean, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                {
                    return false;
                }

                _presets.RemoveAt(index);
                return true;
            }
        }

        public static string NormalizeName(string? name)
        {
            var cleaned = Regex.Replace((name ?? "").Trim(), @"\s+", " ");
            if (cleaned.Length > MaxNameLength)
            {
                cleaned = cleaned[..MaxNameLength].TrimEnd();
            }

            return cleaned;
        }

        public static string Serialize(IEnumerable<ExportPreset> presets)
        {
            var entries = new List<PresetEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var preset in presets ?? Array.Empty<ExportPreset>())
            {
                if (preset is null)
                {
                    continue;
                }

                var name = NormalizeName(preset.Name);
                if (name.Length == 0 || !seen.Add(name))
                {
                    continue;
                }

                entries.Add(new PresetEntry
                {
                    Name = name,
                    Options = (preset.Options ?? ExportOptions.Default).Normalize()
                });
            }

            return JsonSerializer.Serialize(new PresetFile { Presets = entries }, JsonOptions);
        }

        public static IReadOnlyList<ExportPreset> Parse(string json)
        {
            var result = new List<ExportPreset>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return result;
            }

            try
            {
                using var document = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                return ParseDocument(document.RootElement);
            }
            catch (JsonException)
            {
                return result;
            }
        }

        private static IReadOnlyList<ExportPreset> ParseDocument(JsonElement root)
        {
            var result = new List<ExportPreset>();
            if (root.ValueKind != JsonValueKind.Object || !TryGetProperty(root, "presets", out var presetsElement) || presetsElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in presetsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!TryGetProperty(item, "name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var name = NormalizeName(nameElement.GetString());
                if (name.Length == 0 || !seen.Add(name))
                {
                    continue;
                }

                if (!TryGetProperty(item, "options", out var optionsElement) || optionsElement.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!TryReadOptions(optionsElement, out var options))
                {
                    continue;
                }

                result.Add(new ExportPreset(name, options.Normalize()));
            }

            return result;
        }

        private static bool TryReadOptions(JsonElement element, out ExportOptions options)
        {
            options = ExportOptions.Default;
            var container = ConversionContainer.Mp4;
            var video = VideoCodecChoice.Auto;
            var audio = AudioCodecChoice.Auto;
            int? maxHeight = null;
            int? frameRate = null;
            var compression = 50;

            if (TryGetProperty(element, "container", out var containerElement))
            {
                if (containerElement.ValueKind != JsonValueKind.String ||
                    !TryParseEnum(containerElement.GetString(), out container))
                {
                    return false;
                }
            }

            if (TryGetProperty(element, "videoCodec", out var videoElement))
            {
                if (videoElement.ValueKind != JsonValueKind.String ||
                    !TryParseEnum(videoElement.GetString(), out video))
                {
                    return false;
                }
            }

            if (TryGetProperty(element, "audioCodec", out var audioElement))
            {
                if (audioElement.ValueKind != JsonValueKind.String ||
                    !TryParseEnum(audioElement.GetString(), out audio))
                {
                    return false;
                }
            }

            if (TryGetProperty(element, "maxHeight", out var heightElement))
            {
                if (heightElement.ValueKind == JsonValueKind.Number && heightElement.TryGetInt32(out var height))
                {
                    maxHeight = height;
                }
                else if (heightElement.ValueKind != JsonValueKind.Null)
                {
                    return false;
                }
            }

            if (TryGetProperty(element, "frameRate", out var frameRateElement))
            {
                if (frameRateElement.ValueKind == JsonValueKind.Number && frameRateElement.TryGetInt32(out var fps))
                {
                    frameRate = fps;
                }
                else if (frameRateElement.ValueKind != JsonValueKind.Null)
                {
                    return false;
                }
            }

            if (TryGetProperty(element, "compression", out var compressionElement))
            {
                if (compressionElement.ValueKind != JsonValueKind.Number || !compressionElement.TryGetInt32(out compression))
                {
                    return false;
                }
            }

            options = new ExportOptions(container, video, audio, maxHeight, compression, frameRate);
            return true;
        }

        private static bool TryParseEnum<TEnum>(string? text, out TEnum value) where TEnum : struct, Enum
        {
            value = default;
            var cleaned = (text ?? "").Trim();
            if (cleaned.Length == 0 || int.TryParse(cleaned, out _))
            {
                return false;
            }

            return Enum.TryParse(cleaned, ignoreCase: true, out value) && Enum.IsDefined(typeof(TEnum), value);
        }

        private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = property.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        private void TryBackupCorruptFile()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    File.Copy(FilePath, FilePath + ".corrupt", overwrite: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        private sealed class PresetFile
        {
            public List<PresetEntry> Presets { get; set; } = new();
        }

        private sealed class PresetEntry
        {
            public string Name { get; set; } = "";
            public ExportOptions Options { get; set; } = ExportOptions.Default;
        }
    }
}
