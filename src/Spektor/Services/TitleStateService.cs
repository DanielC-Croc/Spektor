using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spektor.Models
{
    /// <summary>One stored title: recent flag, resume position and per-title playback choices.</summary>
    public sealed class TitleStateEntry
    {
        public string Key { get; set; } = "";
        public string Title { get; set; } = "";
        public string Location { get; set; } = "";
        public bool IsLocal { get; set; }
        public string? ThumbnailUrl { get; set; }
        public double? DurationSeconds { get; set; }
        public double? ResumeSeconds { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
        public bool Recent { get; set; }
        public int? AudioTrackId { get; set; }
        public string? AudioTrackTitle { get; set; }
        public string? AudioTrackLang { get; set; }
        public int? SubtitleTrackId { get; set; }
        public string? SubtitleTrackTitle { get; set; }
        public string? SubtitleTrackLang { get; set; }
        public bool SubtitlesOff { get; set; }
        public double? Speed { get; set; }
        public int? FrameRate { get; set; }
        public double? Volume { get; set; }
    }
}

namespace Spektor.Services
{
    using Spektor.Models;

    /// <summary>
    /// The state.json store: recent items, resume positions and per-title playback choices.
    /// One list capped at 40 entries. File writes are atomic; a corrupt file is backed up and
    /// the store starts empty so playback is never blocked.
    /// </summary>
    public sealed class TitleStateService
    {
        public const int MaxEntries = 40;
        public const int MaxRecentOnPage = 12;
        public const double MinResumeSeconds = 5.0;
        public const double EndMarginSeconds = 5.0;
        public const int DefaultRecentOnPage = 12;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private readonly object _gate = new();
        private readonly SemaphoreSlim _ioGate = new(1, 1);
        private readonly List<TitleStateEntry> _entries = new();
        private readonly Func<DateTimeOffset> _clock;

        public TitleStateService(string? filePath = null, Func<DateTimeOffset>? clock = null, bool inMemory = false)
        {
            InMemory = inMemory;
            if (inMemory)
            {
                FilePath = filePath ?? "";
            }
            else
            {
                FilePath = string.IsNullOrWhiteSpace(filePath) ? DefaultFilePath : Path.GetFullPath(filePath);
            }

            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public static string DefaultFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Spektor",
            "state.json");

        public static TitleStateService CreateInMemory(Func<DateTimeOffset>? clock = null) =>
            new(null, clock, inMemory: true);

        public string FilePath { get; }
        public bool InMemory { get; }
        public bool IsDirty { get; private set; }

        public event EventHandler? Changed;

        public async Task LoadAsync()
        {
            if (InMemory)
            {
                return;
            }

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

                StateFile? document;
                try
                {
                    document = JsonSerializer.Deserialize<StateFile>(json, JsonOptions);
                }
                catch (JsonException)
                {
                    TryBackupCorruptFile();
                    lock (_gate)
                    {
                        _entries.Clear();
                    }

                    IsDirty = false;
                    return;
                }

                lock (_gate)
                {
                    _entries.Clear();
                    if (document?.Entries is not null)
                    {
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var raw in document.Entries.OrderByDescending(e => e?.UpdatedUtc ?? DateTimeOffset.MinValue))
                        {
                            if (raw is null)
                            {
                                continue;
                            }

                            NormalizeLoadedEntry(raw);
                            if (raw.Key.Length == 0 || !seen.Add(raw.Key))
                            {
                                continue;
                            }

                            _entries.Add(raw);
                        }

                        EnforceCapLocked(null);
                    }
                }

                IsDirty = false;
            }
            finally
            {
                _ioGate.Release();
            }
        }

        public async Task SaveAsync()
        {
            if (InMemory)
            {
                return;
            }

            await _ioGate.WaitAsync().ConfigureAwait(false);
            try
            {
                string json;
                lock (_gate)
                {
                    var document = new StateFile
                    {
                        Entries = _entries
                            .OrderByDescending(e => e.UpdatedUtc)
                            .Select(e => (TitleStateEntry?)Clone(e))
                            .ToList()
                    };
                    json = JsonSerializer.Serialize(document, JsonOptions);
                }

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
                    IsDirty = false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // Saving the title store must never break playback.
                }
            }
            finally
            {
                _ioGate.Release();
            }
        }

        public IReadOnlyList<TitleStateEntry> GetAll()
        {
            lock (_gate)
            {
                return _entries
                    .OrderByDescending(e => e.UpdatedUtc)
                    .Select(Clone)
                    .ToList();
            }
        }

        public IReadOnlyList<TitleStateEntry> GetRecent()
        {
            lock (_gate)
            {
                return _entries
                    .Where(e => e.Recent)
                    .OrderByDescending(e => e.UpdatedUtc)
                    .Take(MaxRecentOnPage)
                    .Select(Clone)
                    .ToList();
            }
        }

        public TitleStateEntry? Find(string location, bool isLocal)
        {
            var key = MakeKey(location, isLocal);
            if (key.Length == 0)
            {
                return null;
            }

            lock (_gate)
            {
                var entry = FindByKeyLocked(key);
                return entry is null ? null : Clone(entry);
            }
        }

        public static string MakeKey(string location, bool isLocal)
        {
            var value = (location ?? "").Trim();
            if (value.Length == 0)
            {
                return "";
            }

            if (!isLocal)
            {
                return value;
            }

            try
            {
                return Path.GetFullPath(value).ToLowerInvariant();
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return value.ToLowerInvariant();
            }
        }

        /// <summary>The saved resume position when it is worth offering: more than 5 s in and at least 5 s before the end.</summary>
        public static double? ResumableSeconds(TitleStateEntry? entry)
        {
            if (entry?.ResumeSeconds is not { } resume || !double.IsFinite(resume) || resume <= MinResumeSeconds)
            {
                return null;
            }

            if (entry.DurationSeconds is { } duration && double.IsFinite(duration) && duration > 0)
            {
                if (resume >= duration - EndMarginSeconds)
                {
                    return null;
                }
            }

            return resume;
        }

        public void RecordStart(string location, bool isLocal, string title, string? thumbnailUrl, double? durationSeconds)
        {
            var cleanLocation = (location ?? "").Trim();
            var key = MakeKey(cleanLocation, isLocal);
            if (key.Length == 0)
            {
                return;
            }

            lock (_gate)
            {
                var entry = FindByKeyLocked(key);
                if (entry is null)
                {
                    entry = new TitleStateEntry
                    {
                        Key = key,
                        Location = StoredLocation(cleanLocation, isLocal),
                        IsLocal = isLocal
                    };
                    _entries.Add(entry);
                }

                entry.Location = StoredLocation(cleanLocation, isLocal);
                var cleanTitle = Clean(title);
                if (cleanTitle.Length > 0)
                {
                    entry.Title = cleanTitle;
                }
                else if (entry.Title.Length == 0)
                {
                    entry.Title = DefaultTitle(cleanLocation, isLocal);
                }

                if (!string.IsNullOrWhiteSpace(thumbnailUrl))
                {
                    entry.ThumbnailUrl = thumbnailUrl.Trim();
                }

                if (durationSeconds is { } duration && double.IsFinite(duration) && duration > 0)
                {
                    entry.DurationSeconds = duration;
                }

                entry.Recent = true;
                entry.UpdatedUtc = _clock();
                EnforceCapLocked(key);
            }

            IsDirty = true;
            OnChanged();
        }

        public void SaveResume(string location, bool isLocal, double positionSeconds, double? durationSeconds)
        {
            if (!double.IsFinite(positionSeconds) || positionSeconds < 0)
            {
                return;
            }

            var cleanLocation = (location ?? "").Trim();
            var key = MakeKey(cleanLocation, isLocal);
            if (key.Length == 0)
            {
                return;
            }

            lock (_gate)
            {
                var entry = FindByKeyLocked(key);
                if (entry is null)
                {
                    entry = new TitleStateEntry
                    {
                        Key = key,
                        Location = StoredLocation(cleanLocation, isLocal),
                        Title = DefaultTitle(cleanLocation, isLocal),
                        IsLocal = isLocal
                    };
                    _entries.Add(entry);
                }

                if (durationSeconds is { } duration && double.IsFinite(duration) && duration > 0)
                {
                    entry.DurationSeconds = duration;
                }

                if (entry.DurationSeconds is { } knownDuration && knownDuration > 0 &&
                    positionSeconds >= knownDuration - EndMarginSeconds)
                {
                    entry.ResumeSeconds = null;
                }
                else
                {
                    entry.ResumeSeconds = Round3(positionSeconds);
                }

                entry.Recent = true;
                entry.UpdatedUtc = _clock();
                EnforceCapLocked(key);
            }

            IsDirty = true;
            OnChanged();
        }

        public void ClearResume(string location, bool isLocal)
        {
            var key = MakeKey(location, isLocal);
            if (key.Length == 0)
            {
                return;
            }

            var changed = false;
            lock (_gate)
            {
                var entry = FindByKeyLocked(key);
                if (entry is null)
                {
                    return;
                }

                if (entry.ResumeSeconds is not null)
                {
                    entry.ResumeSeconds = null;
                    changed = true;
                }

                if (!entry.Recent && !HasPrefs(entry))
                {
                    _entries.Remove(entry);
                    changed = true;
                }
            }

            if (changed)
            {
                IsDirty = true;
                OnChanged();
            }
        }

        public void SavePrefs(
            string location,
            bool isLocal,
            int? audioTrackId,
            string? audioTrackTitle,
            string? audioTrackLang,
            int? subtitleTrackId,
            string? subtitleTrackTitle,
            string? subtitleTrackLang,
            bool subtitlesOff,
            double? speed,
            double? volume,
            int? frameRate = null)
        {
            var cleanLocation = (location ?? "").Trim();
            var key = MakeKey(cleanLocation, isLocal);
            if (key.Length == 0)
            {
                return;
            }

            lock (_gate)
            {
                var created = false;
                var entry = FindByKeyLocked(key);
                if (entry is null)
                {
                    entry = new TitleStateEntry
                    {
                        Key = key,
                        Location = StoredLocation(cleanLocation, isLocal),
                        Title = DefaultTitle(cleanLocation, isLocal),
                        IsLocal = isLocal,
                        Recent = false
                    };
                    _entries.Add(entry);
                    created = true;
                }

                entry.AudioTrackId = audioTrackId;
                entry.AudioTrackTitle = CleanOrNull(audioTrackTitle);
                entry.AudioTrackLang = CleanOrNull(audioTrackLang);
                entry.SubtitleTrackId = subtitleTrackId;
                entry.SubtitleTrackTitle = CleanOrNull(subtitleTrackTitle);
                entry.SubtitleTrackLang = CleanOrNull(subtitleTrackLang);
                entry.SubtitlesOff = subtitlesOff;
                entry.Speed = speed is { } s && double.IsFinite(s) ? Math.Clamp(Math.Round(s, 2), 0.25, 4.0) : null;
                entry.Volume = volume is { } v && double.IsFinite(v) ? Math.Clamp(Math.Round(v), 0, AudioFilters.VolumeMax) : null;
                entry.FrameRate = frameRate is { } fps ? Math.Clamp(fps, 1, 240) : null;
                entry.UpdatedUtc = _clock();
                if (created)
                {
                    EnforceCapLocked(key);
                }
            }

            IsDirty = true;
            OnChanged();
        }

        public void RemoveRecent(string key)
        {
            var cleaned = (key ?? "").Trim();
            if (cleaned.Length == 0)
            {
                return;
            }

            var changed = false;
            lock (_gate)
            {
                var entry = FindByKeyLocked(cleaned) ?? FindByLocationLocked(cleaned);
                if (entry is null)
                {
                    return;
                }

                if (entry.Recent || entry.ResumeSeconds is not null)
                {
                    changed = true;
                }

                entry.Recent = false;
                entry.ResumeSeconds = null;
                if (!HasPrefs(entry))
                {
                    _entries.Remove(entry);
                }
            }

            if (changed)
            {
                IsDirty = true;
                OnChanged();
            }
        }

        public void ClearRecent()
        {
            var changed = false;
            lock (_gate)
            {
                for (var i = _entries.Count - 1; i >= 0; i--)
                {
                    var entry = _entries[i];
                    if (!entry.Recent && entry.ResumeSeconds is null)
                    {
                        continue;
                    }

                    entry.Recent = false;
                    entry.ResumeSeconds = null;
                    changed = true;
                    if (!HasPrefs(entry))
                    {
                        _entries.RemoveAt(i);
                    }
                }
            }

            if (changed)
            {
                IsDirty = true;
                OnChanged();
            }
        }

        private TitleStateEntry? FindByKeyLocked(string key) =>
            _entries.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.Ordinal));

        private TitleStateEntry? FindByLocationLocked(string value) =>
            _entries.FirstOrDefault(e =>
                string.Equals(e.Location, value, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.Key, value, StringComparison.OrdinalIgnoreCase));

        private void EnforceCapLocked(string? protectedKey)
        {
            while (_entries.Count > MaxEntries)
            {
                TitleStateEntry? victim = null;
                foreach (var entry in _entries)
                {
                    if (protectedKey is not null && entry.Key == protectedKey)
                    {
                        continue;
                    }

                    if (victim is null || CompareVictimPriority(entry, victim) < 0)
                    {
                        victim = entry;
                    }
                }

                if (victim is null)
                {
                    break;
                }

                _entries.Remove(victim);
            }
        }

        private static int CompareVictimPriority(TitleStateEntry a, TitleStateEntry b)
        {
            // Lower value means "drop first": no prefs and not recent, then no prefs, then not recent, then oldest.
            var byCategory = VictimCategory(a).CompareTo(VictimCategory(b));
            if (byCategory != 0)
            {
                return byCategory;
            }

            return a.UpdatedUtc.CompareTo(b.UpdatedUtc);
        }

        private static int VictimCategory(TitleStateEntry entry)
        {
            var hasPrefs = HasPrefs(entry);
            if (!hasPrefs && !entry.Recent)
            {
                return 0;
            }

            if (!hasPrefs)
            {
                return 1;
            }

            return entry.Recent ? 3 : 2;
        }

        private static bool HasPrefs(TitleStateEntry entry) =>
            entry.AudioTrackId is not null ||
            !string.IsNullOrEmpty(entry.AudioTrackTitle) ||
            !string.IsNullOrEmpty(entry.AudioTrackLang) ||
            entry.SubtitleTrackId is not null ||
            !string.IsNullOrEmpty(entry.SubtitleTrackTitle) ||
            !string.IsNullOrEmpty(entry.SubtitleTrackLang) ||
            entry.SubtitlesOff ||
            entry.Speed is not null ||
            entry.FrameRate is not null ||
            entry.Volume is not null;

        private static void NormalizeLoadedEntry(TitleStateEntry entry)
        {
            entry.Key ??= "";
            entry.Title ??= "";
            entry.Location ??= "";
            if (entry.Key.Length == 0 && entry.Location.Length > 0)
            {
                entry.Key = MakeKey(entry.Location, entry.IsLocal);
            }

            if (!double.IsFinite(entry.DurationSeconds ?? 0) || entry.DurationSeconds <= 0)
            {
                entry.DurationSeconds = null;
            }

            if (entry.ResumeSeconds is { } resume && (!double.IsFinite(resume) || resume < 0))
            {
                entry.ResumeSeconds = null;
            }

            if (entry.Speed is { } speed && (!double.IsFinite(speed) || speed <= 0))
            {
                entry.Speed = null;
            }

            if (entry.FrameRate is { } frameRate && (frameRate < 1 || frameRate > 240))
            {
                entry.FrameRate = null;
            }

            if (entry.Volume is { } volume && (!double.IsFinite(volume) || volume < 0))
            {
                entry.Volume = null;
            }
        }

        private static string StoredLocation(string location, bool isLocal)
        {
            if (!isLocal)
            {
                return location;
            }

            try
            {
                return Path.GetFullPath(location);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return location;
            }
        }

        private static string DefaultTitle(string location, bool isLocal)
        {
            try
            {
                if (isLocal)
                {
                    var name = Path.GetFileNameWithoutExtension(location);
                    return string.IsNullOrWhiteSpace(name) ? location : name;
                }

                if (Uri.TryCreate(location, UriKind.Absolute, out var uri))
                {
                    return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or UriFormatException)
            {
            }

            return location;
        }

        private static string Clean(string? value) => (value ?? "").Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();

        private static string? CleanOrNull(string? value)
        {
            var clean = Clean(value);
            return clean.Length == 0 ? null : clean;
        }

        private static double Round3(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);

        private static TitleStateEntry Clone(TitleStateEntry entry) => new()
        {
            Key = entry.Key,
            Title = entry.Title,
            Location = entry.Location,
            IsLocal = entry.IsLocal,
            ThumbnailUrl = entry.ThumbnailUrl,
            DurationSeconds = entry.DurationSeconds,
            ResumeSeconds = entry.ResumeSeconds,
            UpdatedUtc = entry.UpdatedUtc,
            Recent = entry.Recent,
            AudioTrackId = entry.AudioTrackId,
            AudioTrackTitle = entry.AudioTrackTitle,
            AudioTrackLang = entry.AudioTrackLang,
            SubtitleTrackId = entry.SubtitleTrackId,
            SubtitleTrackTitle = entry.SubtitleTrackTitle,
            SubtitleTrackLang = entry.SubtitleTrackLang,
            SubtitlesOff = entry.SubtitlesOff,
            Speed = entry.Speed,
            FrameRate = entry.FrameRate,
            Volume = entry.Volume
        };

        private void OnChanged()
        {
            Changed?.Invoke(this, EventArgs.Empty);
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

        private sealed class StateFile
        {
            public List<TitleStateEntry?>? Entries { get; set; }
        }
    }
}
