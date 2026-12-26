using Spektor.Models;

namespace Spektor.Services;

/// <summary>
/// Pure state for one editor session: main-video parts, working crop, saved clips, In/Out handles for the
/// selected clip and timeline layers. No WPF types and no I/O, so the checks can cover every rule.
/// </summary>
public sealed class EditorDocument
{
    public const double MinLayerLength = 0.1;
    public const double DefaultTextLayerDuration = 3.0;
    public const double DefaultEmptyLayerDuration = 5.0;
    public const double DefaultClipWindowSeconds = 5.0;
    public const int MinHistoryLimit = 1;
    public const int MaxHistoryLimit = 200;
    public const int DefaultHistoryLimit = 20;

    private readonly List<EditorSnapshot> _undo = new();
    private readonly List<EditorSnapshot> _redo = new();
    private int _historyLimit = DefaultHistoryLimit;
    private string? _historyGestureKey;
    private bool _historyGestureRecorded;
    private EditorSnapshot? _historyGestureBefore;
    private bool _applyingHistory;

    private int _nextClipId = 1;
    private int _nextNumber = 1;
    private int _nextLayerId = 1;
    private readonly int[] _nextLayerNumber = { 1, 1, 1 };
    private int _nextMainId = 1;
    private int _nextMainNumber = 1;

    public EditorDocument(string sourcePath, int sourceWidth, int sourceHeight, double fps, double duration, bool hasVideo)
    {
        SourcePath = sourcePath ?? "";
        SourceWidth = Math.Max(2, sourceWidth & ~1);
        SourceHeight = Math.Max(2, sourceHeight & ~1);
        Fps = double.IsFinite(fps) && fps > 0 ? fps : 25.0;
        Duration = double.IsFinite(duration) && duration > 0 ? duration : 0;
        HasVideo = hasVideo;
        WorkingCrop = CropSettings.Default(SourceWidth, SourceHeight);
        ResetMainVideo();
    }

    public string SourcePath { get; }
    public int SourceWidth { get; }
    public int SourceHeight { get; }
    public double Fps { get; }
    public double Duration { get; }
    public bool HasVideo { get; }

    public double MinClipLength => Math.Max(0.02, 1.0 / Fps);

    public List<EditorMainSegment> MainSegments { get; } = new();
    public int? SelectedMainSegmentId { get; private set; }
    public EditorMainSegment? SelectedMainSegment => SelectedMainSegmentId is { } id ? MainSegments.FirstOrDefault(s => s.Id == id) : null;

    public List<EditorClip> Clips { get; } = new();
    public int? SelectedClipId { get; private set; }
    public EditorClip? SelectedClip => SelectedClipId is { } id ? Clips.FirstOrDefault(c => c.Id == id) : null;
    public double? InPoint { get; private set; }
    public double? OutPoint { get; private set; }
    public CropSettings WorkingCrop { get; private set; }
    public bool IsCropPreview { get; set; }

    public List<EditorLayer> Layers { get; } = new();
    public int? SelectedLayerId { get; private set; }
    public EditorLayer? SelectedLayer => SelectedLayerId is { } id ? Layers.FirstOrDefault(l => l.Id == id) : null;
    public ClipboardClip? Clipboard { get; private set; }
    public EditorLayer? ClipboardLayer { get; private set; }

    /// <summary>Last message for the toast bar. Read and clear it with <see cref="ConsumeNotice"/>.</summary>
    public string? PendingNotice { get; private set; }

    /// <summary>Raised after Undo or Redo changes, and after a new history step is saved or dropped.</summary>
    public event EventHandler? HistoryChanged;

    /// <summary>How many changes Undo keeps. Older steps drop off the bottom of the history.</summary>
    public int HistoryLimit
    {
        get => _historyLimit;
        set
        {
            _historyLimit = Math.Clamp(value, MinHistoryLimit, MaxHistoryLimit);
            TrimHistory(_undo);
            TrimHistory(_redo);
        }
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    /// <summary>
    /// Starts one undo step for a continuous action like a drag or typing. Every edit that passes
    /// <c>coalesce: true</c> until <see cref="EndHistoryGesture"/> becomes a single change.
    /// </summary>
    public void BeginHistoryGesture(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        if (_historyGestureKey is not null && !string.Equals(_historyGestureKey, key, StringComparison.Ordinal))
        {
            EndHistoryGesture();
        }

        if (_historyGestureKey is null)
        {
            _historyGestureKey = key;
            _historyGestureRecorded = false;
        }
    }

    public void EndHistoryGesture()
    {
        var before = _historyGestureBefore;
        var recorded = _historyGestureRecorded;
        _historyGestureKey = null;
        _historyGestureRecorded = false;
        _historyGestureBefore = null;

        // A drag that goes away and comes back to its start adds no real change: drop the dead step.
        if (recorded && before is not null &&
            _undo.Count > 0 && ReferenceEquals(_undo[^1], before) &&
            SnapshotEquals(before, CaptureSnapshot()))
        {
            _undo.RemoveAt(_undo.Count - 1);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Steps back one change. Returns false when there is nothing to undo.</summary>
    public bool Undo()
    {
        EndHistoryGesture();
        if (_undo.Count == 0)
        {
            return false;
        }

        var current = CaptureSnapshot();
        var target = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        PushBounded(_redo, current);
        ApplySnapshot(target);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Steps forward one change again. Returns false when there is nothing to redo.</summary>
    public bool Redo()
    {
        EndHistoryGesture();
        if (_redo.Count == 0)
        {
            return false;
        }

        var current = CaptureSnapshot();
        var target = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        PushBounded(_undo, current);
        ApplySnapshot(target);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void RecordEdit(EditorSnapshot before, bool coalesce = false)
    {
        if (_applyingHistory)
        {
            return;
        }

        if (coalesce && _historyGestureKey is not null && _historyGestureRecorded)
        {
            return;
        }

        if (SnapshotEquals(before, CaptureSnapshot()))
        {
            if (!coalesce)
            {
                EndHistoryGesture();
            }

            return;
        }

        if (coalesce && _historyGestureKey is not null)
        {
            if (_historyGestureRecorded)
            {
                return;
            }

            _historyGestureRecorded = true;
            _historyGestureBefore = before;
        }
        else if (!coalesce)
        {
            EndHistoryGesture();
        }
        else
        {
            _historyGestureRecorded = false;
        }

        PushBounded(_undo, before);
        _redo.Clear();
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PushBounded(List<EditorSnapshot> stack, EditorSnapshot snapshot)
    {
        stack.Add(snapshot);
        TrimHistory(stack);
    }

    private void TrimHistory(List<EditorSnapshot> stack)
    {
        while (stack.Count > _historyLimit)
        {
            stack.RemoveAt(0);
        }
    }

    private void ResetHistory()
    {
        _undo.Clear();
        _redo.Clear();
        _historyGestureKey = null;
        _historyGestureRecorded = false;
        _historyGestureBefore = null;
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private EditorSnapshot CaptureSnapshot() => new()
    {
        MainSegments = MainSegments.Select(s => s.Clone()).ToList(),
        Clips = Clips.Select(c => c.Clone()).ToList(),
        Layers = Layers.Select(l => l.Clone()).ToList(),
        SelectedMainSegmentId = SelectedMainSegmentId,
        SelectedClipId = SelectedClipId,
        SelectedLayerId = SelectedLayerId,
        InPoint = InPoint,
        OutPoint = OutPoint,
        WorkingCrop = WorkingCrop,
        IsCropPreview = IsCropPreview,
        NextClipId = _nextClipId,
        NextNumber = _nextNumber,
        NextLayerId = _nextLayerId,
        NextLayerNumber = (int[])_nextLayerNumber.Clone(),
        NextMainId = _nextMainId,
        NextMainNumber = _nextMainNumber
    };

    private static bool SnapshotEquals(EditorSnapshot a, EditorSnapshot b)
    {
        if (a.SelectedMainSegmentId != b.SelectedMainSegmentId ||
            a.SelectedClipId != b.SelectedClipId ||
            a.SelectedLayerId != b.SelectedLayerId ||
            a.InPoint != b.InPoint ||
            a.OutPoint != b.OutPoint ||
            a.WorkingCrop != b.WorkingCrop ||
            a.IsCropPreview != b.IsCropPreview ||
            a.NextClipId != b.NextClipId ||
            a.NextNumber != b.NextNumber ||
            a.NextLayerId != b.NextLayerId ||
            a.NextMainId != b.NextMainId ||
            a.NextMainNumber != b.NextMainNumber ||
            !a.NextLayerNumber.AsSpan().SequenceEqual(b.NextLayerNumber) ||
            a.MainSegments.Count != b.MainSegments.Count ||
            a.Clips.Count != b.Clips.Count ||
            a.Layers.Count != b.Layers.Count)
        {
            return false;
        }

        for (var i = 0; i < a.MainSegments.Count; i++)
        {
            var x = a.MainSegments[i];
            var y = b.MainSegments[i];
            if (x.Id != y.Id || x.Number != y.Number || x.StartSeconds != y.StartSeconds || x.EndSeconds != y.EndSeconds || x.SourceStartSeconds != y.SourceStartSeconds)
            {
                return false;
            }
        }

        for (var i = 0; i < a.Clips.Count; i++)
        {
            var x = a.Clips[i];
            var y = b.Clips[i];
            if (x.Id != y.Id || x.Number != y.Number || x.StartSeconds != y.StartSeconds || x.EndSeconds != y.EndSeconds || x.Crop != y.Crop)
            {
                return false;
            }
        }

        for (var i = 0; i < a.Layers.Count; i++)
        {
            if (!SameLayer(a.Layers[i], b.Layers[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameLayer(EditorLayer a, EditorLayer b) =>
        a.Id == b.Id &&
        a.Kind == b.Kind &&
        string.Equals(a.Name, b.Name, StringComparison.Ordinal) &&
        string.Equals(a.SourcePath, b.SourcePath, StringComparison.Ordinal) &&
        string.Equals(a.SourceFileName, b.SourceFileName, StringComparison.Ordinal) &&
        a.SourceDurationSeconds == b.SourceDurationSeconds &&
        a.SourceHasVideo == b.SourceHasVideo &&
        a.SourceHasAudio == b.SourceHasAudio &&
        a.SourceWidth == b.SourceWidth &&
        a.SourceHeight == b.SourceHeight &&
        a.StartSeconds == b.StartSeconds &&
        a.EndSeconds == b.EndSeconds &&
        a.SourceInSeconds == b.SourceInSeconds &&
        a.Volume == b.Volume &&
        a.Muted == b.Muted &&
        a.Hidden == b.Hidden &&
        a.PipCorner == b.PipCorner &&
        a.PipWidthPercent == b.PipWidthPercent &&
        string.Equals(a.Text, b.Text, StringComparison.Ordinal) &&
        a.TextSize == b.TextSize &&
        a.TextPlacement == b.TextPlacement &&
        string.Equals(a.TextColor, b.TextColor, StringComparison.Ordinal) &&
        a.TextPixelSize == b.TextPixelSize &&
        a.TextX == b.TextX &&
        a.TextY == b.TextY &&
        string.Equals(a.TextFont, b.TextFont, StringComparison.Ordinal) &&
        a.TextBold == b.TextBold &&
        string.Equals(a.TextBackgroundColor, b.TextBackgroundColor, StringComparison.Ordinal) &&
        a.TextBackgroundOpacity == b.TextBackgroundOpacity &&
        a.AudioSpeed == b.AudioSpeed &&
        a.AudioPitchSemitones == b.AudioPitchSemitones &&
        a.AudioFilter == b.AudioFilter;

    private void ApplySnapshot(EditorSnapshot snapshot)
    {
        _applyingHistory = true;
        try
        {
            MainSegments.Clear();
            MainSegments.AddRange(snapshot.MainSegments.Select(s => s.Clone()));
            Clips.Clear();
            Clips.AddRange(snapshot.Clips.Select(c => c.Clone()));
            Layers.Clear();
            Layers.AddRange(snapshot.Layers.Select(l => l.Clone()));
            SelectedMainSegmentId = snapshot.SelectedMainSegmentId;
            SelectedClipId = snapshot.SelectedClipId;
            SelectedLayerId = snapshot.SelectedLayerId;
            InPoint = snapshot.InPoint;
            OutPoint = snapshot.OutPoint;
            WorkingCrop = snapshot.WorkingCrop;
            IsCropPreview = snapshot.IsCropPreview;
            _nextClipId = snapshot.NextClipId;
            _nextNumber = snapshot.NextNumber;
            _nextLayerId = snapshot.NextLayerId;
            Array.Copy(snapshot.NextLayerNumber, _nextLayerNumber, _nextLayerNumber.Length);
            _nextMainId = snapshot.NextMainId;
            _nextMainNumber = snapshot.NextMainNumber;
            PendingNotice = null;
        }
        finally
        {
            _applyingHistory = false;
            EndHistoryGesture();
        }
    }

    private sealed class EditorSnapshot
    {
        public List<EditorMainSegment> MainSegments { get; init; } = new();
        public List<EditorClip> Clips { get; init; } = new();
        public List<EditorLayer> Layers { get; init; } = new();
        public int? SelectedMainSegmentId { get; init; }
        public int? SelectedClipId { get; init; }
        public int? SelectedLayerId { get; init; }
        public double? InPoint { get; init; }
        public double? OutPoint { get; init; }
        public CropSettings WorkingCrop { get; init; } = null!;
        public bool IsCropPreview { get; init; }
        public int NextClipId { get; init; }
        public int NextNumber { get; init; }
        public int NextLayerId { get; init; }
        public int[] NextLayerNumber { get; init; } = Array.Empty<int>();
        public int NextMainId { get; init; }
        public int NextMainNumber { get; init; }
    }

    public string? ConsumeNotice()
    {
        var notice = PendingNotice;
        PendingNotice = null;
        return notice;
    }

    public bool HasSelection => SelectedClipId is not null || SelectedLayerId is not null || SelectedMainSegmentId is not null;

    /// <summary>True when the main track no longer holds only the untouched full source video.</summary>
    public bool HasMainEdits =>
        MainSegments.Count != 1 ||
        (MainSegments.Count == 1 &&
         (Math.Abs(MainSegments[0].StartSeconds) > 0.0005 ||
          Math.Abs(MainSegments[0].EndSeconds - Round(Duration)) > 0.0005 ||
          Math.Abs(MainSegments[0].SourceStartSeconds) > 0.0005));

    public bool HasWork =>
        Clips.Count > 0 ||
        Layers.Count > 0 ||
        HasMainEdits ||
        !WorkingCrop.IsDefaultFor(SourceWidth, SourceHeight);

    public double? RangeStart => SelectedClip?.StartSeconds ?? SelectedMainSegment?.StartSeconds;
    public double? RangeEnd => SelectedClip?.EndSeconds ?? SelectedMainSegment?.EndSeconds;

    // Start and end marks exist only for a selected clip. Creating a clip is done with the clip tool.
    public void SetIn(double seconds)
    {
        if (!double.IsFinite(seconds) || SelectedClip is not { } clip)
        {
            return;
        }

        var before = CaptureSnapshot();
        var upper = Math.Max(0, clip.EndSeconds - MinClipLength);
        var value = Round(Clamp(Clamp(seconds, 0, Duration), 0, upper));
        clip.StartSeconds = value;
        InPoint = value;
        RecordEdit(before);
    }

    public void SetOut(double seconds)
    {
        if (!double.IsFinite(seconds) || SelectedClip is not { } clip)
        {
            return;
        }

        var before = CaptureSnapshot();
        var lower = Math.Min(Duration, clip.StartSeconds + MinClipLength);
        var value = Round(Clamp(Clamp(seconds, 0, Duration), lower, Duration));
        clip.EndSeconds = value;
        OutPoint = value;
        RecordEdit(before);
    }

    /// <summary>Handle-drag path for In: clamps to the range without moving Out.</summary>
    public void NudgeIn(double seconds, bool coalesce = false)
    {
        if (!double.IsFinite(seconds) || SelectedClip is not { } clip)
        {
            return;
        }

        var before = CaptureSnapshot();
        var upper = Math.Max(0, clip.EndSeconds - MinClipLength);
        var value = Round(Clamp(Clamp(seconds, 0, Duration), 0, upper));
        clip.StartSeconds = value;
        InPoint = value;
        RecordEdit(before, coalesce);
    }

    /// <summary>Handle-drag path for Out: clamps to the range without moving In.</summary>
    public void NudgeOut(double seconds, bool coalesce = false)
    {
        if (!double.IsFinite(seconds) || SelectedClip is not { } clip)
        {
            return;
        }

        var before = CaptureSnapshot();
        var lower = Math.Min(Duration, clip.StartSeconds + MinClipLength);
        var value = Round(Clamp(Clamp(seconds, 0, Duration), lower, Duration));
        clip.EndSeconds = value;
        OutPoint = value;
        RecordEdit(before, coalesce);
    }

    /// <summary>Sets the working crop and writes it to the selected clip when one is selected.</summary>
    public void SetCrop(CropSettings crop, bool coalesce = false)
    {
        if (crop is null)
        {
            return;
        }

        var before = CaptureSnapshot();
        WorkingCrop = crop;
        if (SelectedClip is { } clip)
        {
            clip.Crop = crop;
        }

        RecordEdit(before, coalesce);
    }

    public void SelectClip(int id)
    {
        var clip = Clips.FirstOrDefault(c => c.Id == id);
        if (clip is null)
        {
            return;
        }

        SelectedClipId = clip.Id;
        SelectedLayerId = null;
        SelectedMainSegmentId = null;
        InPoint = clip.StartSeconds;
        OutPoint = clip.EndSeconds;
        WorkingCrop = clip.Crop;
        IsCropPreview = false;
    }

    /// <summary>Clears the selection and the clip handles. No object is selected afterwards.</summary>
    public void ClearSelection()
    {
        SelectedClipId = null;
        SelectedLayerId = null;
        SelectedMainSegmentId = null;
        InPoint = null;
        OutPoint = null;
        WorkingCrop = CropSettings.Default(SourceWidth, SourceHeight);
        IsCropPreview = false;
    }

    /// <summary>Equivalent to <see cref="ClearSelection"/>; kept for the New clip action.</summary>
    public void NewClip() => ClearSelection();

    public bool DeleteSelectedClip()
    {
        var clip = SelectedClip;
        if (clip is null)
        {
            return false;
        }

        var before = CaptureSnapshot();
        var index = Clips.IndexOf(clip);
        Clips.RemoveAt(index);
        if (Clips.Count == 0)
        {
            NewClip();
            RecordEdit(before);
            return true;
        }

        var next = index < Clips.Count ? Clips[index] : Clips[index - 1];
        SelectClip(next.Id);
        RecordEdit(before);
        return true;
    }

    /// <summary>The export item for the selected clip or main-video part. Null when nothing exportable is selected.</summary>
    public ClipExportRequestItem? BuildSelectionExportItem()
    {
        if (SelectedClip is { } clip)
        {
            return new ClipExportRequestItem(clip.Number, clip.StartSeconds, clip.EndSeconds, clip.Crop);
        }

        if (SelectedMainSegment is { } main)
        {
            return new ClipExportRequestItem(main.Number, main.SourceStartSeconds, main.SourceEndSeconds, CropSettings.Default(SourceWidth, SourceHeight), main.StartSeconds);
        }

        return null;
    }

    /// <summary>
    /// Every range to export: edited main-video parts first, then saved clips. A pristine main video is not
    /// exported by itself; it is the source video. Numbers are sequential so output names do not clash.
    /// </summary>
    public IReadOnlyList<ClipExportRequestItem> BuildAllExportItems()
    {
        var items = new List<ClipExportRequestItem>();
        if (HasMainEdits)
        {
            foreach (var segment in OrderedMainSegments())
            {
                items.Add(new ClipExportRequestItem(0, segment.SourceStartSeconds, segment.SourceEndSeconds, CropSettings.Default(SourceWidth, SourceHeight), segment.StartSeconds));
            }
        }

        foreach (var clip in Clips)
        {
            items.Add(new ClipExportRequestItem(0, clip.StartSeconds, clip.EndSeconds, clip.Crop));
        }

        return items.Select((item, index) => item with { ClipNumber = index + 1 }).ToList();
    }

    // =====================================================================
    // Clip editing: trim, move, split, copy, paste
    // =====================================================================

    /// <summary>Trims the left edge of a saved clip to a new start time. Returns false when the id is unknown.</summary>
    public bool TrimClipStart(int id, double newStart, bool coalesce = false)
    {
        var clip = Clips.FirstOrDefault(c => c.Id == id);
        if (clip is null || !double.IsFinite(newStart))
        {
            return false;
        }

        var before = CaptureSnapshot();
        var value = Round(Clamp(newStart, 0, Math.Max(0, clip.EndSeconds - MinClipLength)));
        clip.StartSeconds = value;
        if (SelectedClipId == id)
        {
            InPoint = value;
        }

        RecordEdit(before, coalesce);
        return true;
    }

    /// <summary>Trims the right edge of a saved clip to a new end time. Returns false when the id is unknown.</summary>
    public bool TrimClipEnd(int id, double newEnd, bool coalesce = false)
    {
        var clip = Clips.FirstOrDefault(c => c.Id == id);
        if (clip is null || !double.IsFinite(newEnd))
        {
            return false;
        }

        var before = CaptureSnapshot();
        var lower = Math.Min(Duration, clip.StartSeconds + MinClipLength);
        var value = Round(Clamp(newEnd, lower, Duration));
        clip.EndSeconds = value;
        if (SelectedClipId == id)
        {
            OutPoint = value;
        }

        RecordEdit(before, coalesce);
        return true;
    }

    /// <summary>Moves a saved clip along the main track. Its length stays the same.</summary>
    public bool MoveClipTo(int id, double newStart, bool coalesce = false)
    {
        var clip = Clips.FirstOrDefault(c => c.Id == id);
        if (clip is null || !double.IsFinite(newStart))
        {
            return false;
        }

        var length = clip.Duration;
        if (length <= 0)
        {
            return false;
        }

        var before = CaptureSnapshot();
        var start = Round(Clamp(newStart, 0, Math.Max(0, Duration - length)));
        clip.StartSeconds = start;
        clip.EndSeconds = Round(Math.Min(Duration, start + length));
        if (SelectedClipId == id)
        {
            InPoint = clip.StartSeconds;
            OutPoint = clip.EndSeconds;
        }

        RecordEdit(before, coalesce);
        return true;
    }

    /// <summary>Splits the selected clip at a timeline time. The left part stays selected; the right part is returned.</summary>
    public EditorClip? SplitSelectedClipAt(double seconds)
    {
        var clip = SelectedClip;
        if (clip is null || !double.IsFinite(seconds))
        {
            return null;
        }

        var pos = Round(seconds);
        if (pos - clip.StartSeconds < MinClipLength - 1e-9 || clip.EndSeconds - pos < MinClipLength - 1e-9)
        {
            return null;
        }

        var before = CaptureSnapshot();
        var right = new EditorClip
        {
            Id = _nextClipId++,
            Number = _nextNumber++,
            StartSeconds = pos,
            EndSeconds = clip.EndSeconds,
            Crop = clip.Crop
        };
        clip.EndSeconds = pos;
        var index = Clips.IndexOf(clip);
        Clips.Insert(index + 1, right);
        InPoint = clip.StartSeconds;
        OutPoint = clip.EndSeconds;
        WorkingCrop = clip.Crop;
        IsCropPreview = false;
        RecordEdit(before);
        return right;
    }

    /// <summary>Copies the selected clip (length and crop) for a later paste. Returns false when no clip is selected.</summary>
    public bool CopySelectedClip()
    {
        var clip = SelectedClip;
        if (clip is null || clip.Duration < MinClipLength - 1e-9)
        {
            PendingNotice = "Select a clip to copy.";
            return false;
        }

        Clipboard = new ClipboardClip(clip.Duration, clip.Crop);
        ClipboardLayer = null;
        return true;
    }

    /// <summary>Pastes the copied clip at a timeline time. The clip is trimmed if it would pass the end of the video.</summary>
    public EditorClip? PasteClipAt(double seconds)
    {
        if (Clipboard is null)
        {
            PendingNotice = "Copy a clip first.";
            return null;
        }

        var length = Math.Min(Clipboard.Duration, Duration);
        if (length < MinClipLength - 1e-9 || !double.IsFinite(seconds))
        {
            PendingNotice = "There is no room to paste this clip.";
            return null;
        }

        var start = Round(Clamp(seconds, 0, Math.Max(0, Duration - length)));
        var end = Round(Math.Min(Duration, start + length));
        if (end - start < MinClipLength - 1e-9)
        {
            PendingNotice = "There is no room to paste this clip.";
            return null;
        }

        var before = CaptureSnapshot();
        var clip = new EditorClip
        {
            Id = _nextClipId++,
            Number = _nextNumber++,
            StartSeconds = start,
            EndSeconds = end,
            Crop = Clipboard.Crop
        };
        Clips.Add(clip);
        SelectedClipId = clip.Id;
        SelectedLayerId = null;
        SelectedMainSegmentId = null;
        InPoint = start;
        OutPoint = end;
        WorkingCrop = clip.Crop;
        IsCropPreview = false;
        RecordEdit(before);
        return clip;
    }

    // =====================================================================
    // Layers
    // =====================================================================

    /// <summary>
    /// Adds a layer item at a timeline time. Media layers start with the whole file up to the end of the video;
    /// text layers start with three seconds. Returns null when the source cannot supply the layer at that time.
    /// </summary>
    public EditorLayer? AddLayer(
        LayerKind kind,
        string? sourcePath,
        string sourceFileName,
        double sourceDurationSeconds,
        bool hasVideo,
        bool hasAudio,
        double startSeconds,
        int sourceWidth = 0,
        int sourceHeight = 0)
    {
        if (Duration < MinLayerLength)
        {
            return null;
        }

        var start = Round(Clamp(double.IsFinite(startSeconds) ? startSeconds : 0, 0, Math.Max(0, Duration - MinLayerLength)));
        double end;
        if (kind == LayerKind.Text)
        {
            var length = Math.Min(DefaultTextLayerDuration, Duration - start);
            if (length < MinLayerLength - 1e-9)
            {
                return null;
            }

            end = Round(start + length);
        }
        else
        {
            if (!double.IsFinite(sourceDurationSeconds) || sourceDurationSeconds < MinLayerLength - 1e-9)
            {
                return null;
            }

            if (kind == LayerKind.Video && !hasVideo)
            {
                return null;
            }

            if (kind == LayerKind.Audio && !hasAudio)
            {
                return null;
            }

            var length = Math.Min(Math.Round(sourceDurationSeconds, 3), Duration - start);
            if (length < MinLayerLength - 1e-9)
            {
                return null;
            }

            end = Round(start + length);
        }

        var before = CaptureSnapshot();
        var layer = new EditorLayer
        {
            Id = _nextLayerId++,
            Kind = kind,
            Name = NextLayerName(kind),
            SourcePath = kind == LayerKind.Text ? "" : sourcePath ?? "",
            SourceFileName = kind == LayerKind.Text ? "" : sourceFileName ?? "",
            SourceDurationSeconds = kind == LayerKind.Text ? 0 : Math.Round(sourceDurationSeconds, 3),
            SourceHasVideo = hasVideo,
            SourceHasAudio = hasAudio,
            SourceWidth = Math.Max(0, sourceWidth),
            SourceHeight = Math.Max(0, sourceHeight),
            StartSeconds = start,
            EndSeconds = end,
            SourceInSeconds = 0,
            Text = "Title"
        };
        if (kind == LayerKind.Text)
        {
            ApplyDefaultTextStyle(layer);
        }

        Layers.Add(layer);
        SelectedLayerId = layer.Id;
        SelectedClipId = null;
        SelectedMainSegmentId = null;
        InPoint = null;
        OutPoint = null;
        WorkingCrop = CropSettings.Default(SourceWidth, SourceHeight);
        IsCropPreview = false;
        RecordEdit(before);
        return layer;
    }

    /// <summary>Default pixel size for a text layer: 7.5% of the video height, at least 12 px.</summary>
    public static int DefaultTextPixelSize(int sourceWidth, int sourceHeight) =>
        Math.Max(12, (int)Math.Round(Math.Max(2, sourceHeight) * 0.075));

    /// <summary>Approximate top-left pixel position of a centered, bottom-placed text box (h*0.93 - text height).</summary>
    public static (double X, double Y) DefaultTextBox(int sourceWidth, int sourceHeight, string? text, int pixelSize)
    {
        var width = Math.Max(2, sourceWidth);
        var height = Math.Max(2, sourceHeight);
        var size = Math.Max(4, pixelSize);
        var length = Math.Max(1, (text ?? "").Length);
        var boxWidth = Math.Min(width, length * size * 0.58);
        var boxHeight = size * 1.35;
        var x = Math.Max(0, (width - boxWidth) / 2.0);
        var y = Math.Max(0, height * 0.93 - boxHeight);
        return (Math.Round(x), Math.Round(y));
    }

    private void ApplyDefaultTextStyle(EditorLayer layer)
    {
        var size = DefaultTextPixelSize(SourceWidth, SourceHeight);
        var (x, y) = DefaultTextBox(SourceWidth, SourceHeight, layer.Text, size);
        layer.TextPixelSize = size;
        layer.TextX = x;
        layer.TextY = y;
        layer.TextFont = "Segoe UI";
        layer.TextBold = true;
        layer.TextBackgroundColor = LayerTextColors.DefaultBackground;
        layer.TextBackgroundOpacity = 35;
    }

    private string NextLayerName(LayerKind kind)
    {
        var number = _nextLayerNumber[(int)kind]++;
        var label = kind switch
        {
            LayerKind.Video => "Video",
            LayerKind.Audio => "Audio",
            _ => "Text"
        };
        return label + " " + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Adds an empty video or audio layer at a timeline time. Media comes later from the + button, the right-click
    /// "Add object…" menu, or a file dropped on the layer.
    /// </summary>
    public EditorLayer? AddEmptyLayer(LayerKind kind, double startSeconds, double lengthSeconds = DefaultEmptyLayerDuration)
    {
        if (kind == LayerKind.Text || Duration < MinLayerLength)
        {
            return null;
        }

        var start = Round(Clamp(double.IsFinite(startSeconds) ? startSeconds : 0, 0, Math.Max(0, Duration - MinLayerLength)));
        var wanted = double.IsFinite(lengthSeconds) && lengthSeconds > 0 ? lengthSeconds : DefaultEmptyLayerDuration;
        var length = Math.Min(Math.Max(MinLayerLength, wanted), Duration - start);
        if (length < MinLayerLength - 1e-9)
        {
            return null;
        }

        var before = CaptureSnapshot();
        var layer = new EditorLayer
        {
            Id = _nextLayerId++,
            Kind = kind,
            Name = NextLayerName(kind),
            StartSeconds = start,
            EndSeconds = Round(start + length),
            SourceInSeconds = 0
        };
        Layers.Add(layer);
        SelectedLayerId = layer.Id;
        SelectedClipId = null;
        SelectedMainSegmentId = null;
        InPoint = null;
        OutPoint = null;
        WorkingCrop = CropSettings.Default(SourceWidth, SourceHeight);
        IsCropPreview = false;
        RecordEdit(before);
        return layer;
    }

    /// <summary>
    /// Gives a media file to a video or audio layer (empty or not). The layer then spans the file from its start,
    /// clamped to the end of the video. Returns false when the file does not fit the layer kind.
    /// </summary>
    public bool SetLayerSource(
        int id,
        string sourcePath,
        string sourceFileName,
        double sourceDurationSeconds,
        bool hasVideo,
        bool hasAudio,
        double startSeconds,
        int sourceWidth = 0,
        int sourceHeight = 0)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind == LayerKind.Text)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(sourcePath) || !double.IsFinite(sourceDurationSeconds) || sourceDurationSeconds < MinLayerLength - 1e-9)
        {
            return false;
        }

        if (layer.Kind == LayerKind.Video && !hasVideo)
        {
            return false;
        }

        if (layer.Kind == LayerKind.Audio && !hasAudio)
        {
            return false;
        }

        var start = Round(Clamp(double.IsFinite(startSeconds) ? startSeconds : layer.StartSeconds, 0, Math.Max(0, Duration - MinLayerLength)));
        var length = Math.Min(Math.Round(sourceDurationSeconds, 3), Duration - start);
        if (length < MinLayerLength - 1e-9)
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.SourcePath = sourcePath;
        layer.SourceFileName = string.IsNullOrWhiteSpace(sourceFileName) ? FileNameOf(sourcePath) : sourceFileName;
        layer.SourceDurationSeconds = Math.Round(sourceDurationSeconds, 3);
        layer.SourceHasVideo = hasVideo;
        layer.SourceHasAudio = hasAudio;
        layer.SourceWidth = Math.Max(0, sourceWidth);
        layer.SourceHeight = Math.Max(0, sourceHeight);
        layer.StartSeconds = start;
        layer.EndSeconds = Round(start + length);
        layer.SourceInSeconds = 0;
        RecordEdit(before);
        return true;
    }

    private static string FileNameOf(string path)
    {
        var index = path.LastIndexOfAny(new[] { '/', '\\' });
        return index >= 0 && index + 1 < path.Length ? path[(index + 1)..] : path;
    }

    /// <summary>
    /// Starts a new clip around a timeline time: the clip runs from center - window to center + window, clamped to the
    /// video. The new clip is selected and returned.
    /// </summary>
    public EditorClip? NewClipAround(double centerSeconds, double halfWindowSeconds = DefaultClipWindowSeconds)
    {
        if (Duration < MinClipLength - 1e-9)
        {
            return null;
        }

        var before = CaptureSnapshot();
        NewClip();
        var center = double.IsFinite(centerSeconds) ? Clamp(centerSeconds, 0, Duration) : 0;
        var half = double.IsFinite(halfWindowSeconds) && halfWindowSeconds > 0 ? halfWindowSeconds : DefaultClipWindowSeconds;
        var start = Round(Clamp(center - half, 0, Duration));
        var end = Round(Clamp(center + half, 0, Duration));
        if (end - start < MinClipLength)
        {
            // Near a file edge the window can be too short: slide it inside the file.
            if (start <= 0)
            {
                end = Round(Math.Min(Duration, MinClipLength));
            }
            else if (end >= Duration)
            {
                start = Round(Math.Max(0, Duration - MinClipLength));
            }
        }

        if (end - start < MinClipLength - 1e-9)
        {
            return null;
        }

        var clip = new EditorClip
        {
            Id = _nextClipId++,
            Number = _nextNumber++,
            StartSeconds = start,
            EndSeconds = end,
            Crop = CropSettings.Default(SourceWidth, SourceHeight)
        };
        Clips.Add(clip);
        SelectClip(clip.Id);
        RecordEdit(before);
        return clip;
    }

    public bool SelectLayer(int id)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null)
        {
            return false;
        }

        SelectedLayerId = layer.Id;
        SelectedClipId = null;
        SelectedMainSegmentId = null;
        InPoint = null;
        OutPoint = null;
        WorkingCrop = CropSettings.Default(SourceWidth, SourceHeight);
        IsCropPreview = false;
        return true;
    }

    // =====================================================================
    // Main video object: one piece at start, then trimmed, moved and split parts
    // =====================================================================

    private void ResetMainVideo()
    {
        MainSegments.Clear();
        SelectedMainSegmentId = null;
        if (Duration > 0)
        {
            MainSegments.Add(new EditorMainSegment
            {
                Id = 1,
                Number = 1,
                StartSeconds = 0,
                EndSeconds = Round(Duration),
                SourceStartSeconds = 0
            });
            _nextMainId = Math.Max(_nextMainId, 2);
            _nextMainNumber = Math.Max(_nextMainNumber, 2);
        }
    }

    public bool SelectMainSegment(int id)
    {
        var segment = MainSegments.FirstOrDefault(s => s.Id == id);
        if (segment is null)
        {
            return false;
        }

        SelectedMainSegmentId = segment.Id;
        SelectedClipId = null;
        SelectedLayerId = null;
        InPoint = null;
        OutPoint = null;
        WorkingCrop = CropSettings.Default(SourceWidth, SourceHeight);
        IsCropPreview = false;
        return true;
    }

    /// <summary>Main-video parts in timeline order.</summary>
    public IReadOnlyList<EditorMainSegment> OrderedMainSegments() =>
        MainSegments.OrderBy(s => s.StartSeconds).ThenBy(s => s.Id).ToList();

    /// <summary>The main-video part at a timeline time, or null in a gap. The end of a part belongs to the next part.</summary>
    public EditorMainSegment? MainSegmentAtTimeline(double timelineSeconds)
    {
        if (!double.IsFinite(timelineSeconds))
        {
            return null;
        }

        return OrderedMainSegments().LastOrDefault(s =>
            timelineSeconds >= s.StartSeconds - 1e-6 && timelineSeconds < s.EndSeconds - 1e-6);
    }

    /// <summary>
    /// The empty gap that holds a timeline time: from the previous part's end (or 0) to the next
    /// part's start (or the source end). Null inside a part, at the very end, or on a pristine track.
    /// </summary>
    public (double StartSeconds, double EndSeconds)? MainGapAtTimeline(double timelineSeconds)
    {
        if (!double.IsFinite(timelineSeconds) || !HasMainEdits)
        {
            return null;
        }

        var time = Clamp(timelineSeconds, 0, Duration);
        if (time >= Duration - 1e-6 || MainSegmentAtTimeline(time) is not null)
        {
            return null;
        }

        var ordered = OrderedMainSegments();
        var start = ordered.LastOrDefault(s => s.EndSeconds <= time + 1e-6)?.EndSeconds ?? 0;
        var end = ordered.FirstOrDefault(s => s.StartSeconds >= time - 1e-6)?.StartSeconds ?? Duration;
        start = Clamp(start, 0, Duration);
        end = Clamp(end, 0, Duration);
        return end - start > 1e-6 ? (start, end) : null;
    }

    /// <summary>
    /// Source second played at a timeline time. Returns null when the main track has no part there.
    /// A pristine main track maps timeline time straight to source time.
    /// </summary>
    public double? SourceTimeAtTimeline(double timelineSeconds)
    {
        if (!double.IsFinite(timelineSeconds))
        {
            return null;
        }

        if (!HasMainEdits)
        {
            return Clamp(timelineSeconds, 0, Duration);
        }

        var segment = MainSegmentAtTimeline(timelineSeconds);
        if (segment is null)
        {
            return null;
        }

        return Clamp(segment.SourceStartSeconds + (timelineSeconds - segment.StartSeconds), 0, Duration);
    }

    /// <summary>The main-video part whose source range holds a source second.</summary>
    public EditorMainSegment? MainSegmentAtSource(double sourceSeconds, int? preferredId = null)
    {
        if (!double.IsFinite(sourceSeconds))
        {
            return null;
        }

        var ordered = OrderedMainSegments();
        if (preferredId is int id && ordered.FirstOrDefault(s => s.Id == id) is { } preferred &&
            sourceSeconds >= preferred.SourceStartSeconds - 0.05 && sourceSeconds <= preferred.SourceEndSeconds + 0.05)
        {
            return preferred;
        }

        return ordered.FirstOrDefault(s =>
            sourceSeconds >= s.SourceStartSeconds - 0.05 && sourceSeconds <= s.SourceEndSeconds + 0.05);
    }

    /// <summary>Timeline place of a source second inside one main-video part.</summary>
    public double? TimelineTimeAtSource(int segmentId, double sourceSeconds)
    {
        var segment = MainSegments.FirstOrDefault(s => s.Id == segmentId);
        if (segment is null || !double.IsFinite(sourceSeconds))
        {
            return null;
        }

        return Clamp(segment.StartSeconds + (sourceSeconds - segment.SourceStartSeconds), segment.StartSeconds, segment.EndSeconds);
    }

    /// <summary>The next main-video part after this one in timeline order, skipping any gap.</summary>
    public EditorMainSegment? NextMainSegmentAfter(EditorMainSegment segment)
    {
        return OrderedMainSegments()
            .Where(s => s.Id != segment.Id && s.StartSeconds >= segment.EndSeconds - 0.05)
            .FirstOrDefault();
    }

    /// <summary>Moves a main-video part along the timeline. Its length and source range stay the same.</summary>
    public bool MoveMainSegmentTo(int id, double newStart, bool coalesce = false)
    {
        var segment = MainSegments.FirstOrDefault(s => s.Id == id);
        if (segment is null || !double.IsFinite(newStart))
        {
            return false;
        }

        var length = segment.Duration;
        if (length <= 0)
        {
            return false;
        }

        var before = CaptureSnapshot();
        var start = Round(Clamp(newStart, 0, Math.Max(0, Duration - length)));
        segment.StartSeconds = start;
        segment.EndSeconds = Round(Math.Min(Duration, start + length));
        RecordEdit(before, coalesce);
        return true;
    }

    /// <summary>Trims the left edge of a main-video part: the start moves in the timeline and in the source.</summary>
    public bool TrimMainSegmentStart(int id, double newStart, bool coalesce = false)
    {
        var segment = MainSegments.FirstOrDefault(s => s.Id == id);
        if (segment is null || !double.IsFinite(newStart))
        {
            return false;
        }

        var before = CaptureSnapshot();
        var oldStart = segment.StartSeconds;
        var upper = Math.Max(0, segment.EndSeconds - MinClipLength);
        // The source cannot go before 0, so the timeline start cannot go further left than the source start allows.
        var lower = Math.Max(0, oldStart - segment.SourceStartSeconds);
        var start = Round(Clamp(newStart, Math.Min(lower, upper), upper));
        var delta = start - oldStart;
        var sourceStart = Round(Clamp(segment.SourceStartSeconds + delta, 0, Math.Max(0, Duration - (segment.EndSeconds - start))));
        segment.StartSeconds = start;
        segment.SourceStartSeconds = sourceStart;
        RecordEdit(before, coalesce);
        return true;
    }

    /// <summary>Trims the right edge of a main-video part: the end moves in the timeline and in the source.</summary>
    public bool TrimMainSegmentEnd(int id, double newEnd, bool coalesce = false)
    {
        var segment = MainSegments.FirstOrDefault(s => s.Id == id);
        if (segment is null || !double.IsFinite(newEnd))
        {
            return false;
        }

        var lower = segment.StartSeconds + MinClipLength;
        var sourceLeft = Math.Max(0, Duration - segment.SourceStartSeconds);
        var upper = Math.Min(Duration, segment.StartSeconds + sourceLeft);
        if (Duration < lower - 1e-9 || upper < lower - 1e-9)
        {
            return false;
        }

        var before = CaptureSnapshot();
        segment.EndSeconds = Round(Clamp(newEnd, Math.Min(lower, upper), upper));
        RecordEdit(before, coalesce);
        return true;
    }

    /// <summary>Splits the selected main-video part at a timeline time. The source range splits at the same point.</summary>
    public EditorMainSegment? SplitSelectedMainAt(double seconds)
    {
        var segment = SelectedMainSegment;
        if (segment is null || !double.IsFinite(seconds))
        {
            return null;
        }

        var pos = Round(seconds);
        if (pos - segment.StartSeconds < MinClipLength - 1e-9 || segment.EndSeconds - pos < MinClipLength - 1e-9)
        {
            return null;
        }

        var before = CaptureSnapshot();
        var splitSource = segment.SourceStartSeconds + (pos - segment.StartSeconds);
        var right = new EditorMainSegment
        {
            Id = _nextMainId++,
            Number = _nextMainNumber++,
            StartSeconds = pos,
            EndSeconds = segment.EndSeconds,
            SourceStartSeconds = Round(splitSource)
        };
        segment.EndSeconds = pos;
        var index = MainSegments.IndexOf(segment);
        MainSegments.Insert(index + 1, right);
        RecordEdit(before);
        return right;
    }

    public bool DeleteSelectedMainSegment()
    {
        var segment = SelectedMainSegment;
        if (segment is null)
        {
            return false;
        }

        var before = CaptureSnapshot();
        MainSegments.Remove(segment);
        SelectedMainSegmentId = null;
        RecordEdit(before);
        return true;
    }

    /// <summary>Puts the whole untouched source video back on the main track and selects it.</summary>
    public EditorMainSegment? RestoreMainVideo()
    {
        var before = CaptureSnapshot();
        ClearSelection();
        _nextMainId = 1;
        _nextMainNumber = 1;
        ResetMainVideo();
        var segment = MainSegments.FirstOrDefault();
        if (segment is not null)
        {
            SelectedMainSegmentId = segment.Id;
            InPoint = null;
            OutPoint = null;
            WorkingCrop = CropSettings.Default(SourceWidth, SourceHeight);
            IsCropPreview = false;
        }

        RecordEdit(before);
        return segment;
    }

    public bool RemoveLayer(int id)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null)
        {
            return false;
        }

        var before = CaptureSnapshot();
        Layers.Remove(layer);
        if (SelectedLayerId == id)
        {
            SelectedLayerId = null;
        }

        RecordEdit(before);
        return true;
    }

    /// <summary>Moves a layer item along the timeline. Its length stays the same.</summary>
    public bool MoveLayerTo(int id, double newStart, bool coalesce = false)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || !double.IsFinite(newStart))
        {
            return false;
        }

        var length = layer.TimelineDuration;
        if (length <= 0)
        {
            return false;
        }

        var before = CaptureSnapshot();
        var start = Round(Clamp(newStart, 0, Math.Max(0, Duration - length)));
        layer.StartSeconds = start;
        layer.EndSeconds = Round(Math.Min(Duration, start + length));
        RecordEdit(before, coalesce);
        return true;
    }

    /// <summary>
    /// Trims the left edge of a layer item. For media layers, the visible source start moves with the edge so the
    /// item cannot show source before 0.
    /// </summary>
    public bool TrimLayerStart(int id, double newStart, bool coalesce = false)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || !double.IsFinite(newStart))
        {
            return false;
        }

        var before = CaptureSnapshot();
        var oldStart = layer.StartSeconds;
        var end = layer.EndSeconds;
        var value = Round(Math.Min(newStart, end - MinLayerLength));
        if (layer.Kind == LayerKind.Text)
        {
            value = Clamp(value, 0, Math.Max(0, end - MinLayerLength));
        }
        else
        {
            var earliest = Math.Max(0, oldStart - layer.SourceInSeconds);
            value = Clamp(value, earliest, Math.Max(earliest, end - MinLayerLength));
            if (layer.Kind == LayerKind.Video || layer.Kind == LayerKind.Audio)
            {
                var maxSource = layer.SourceDurationSeconds > 0 ? layer.SourceDurationSeconds : double.MaxValue;
                var newSourceIn = layer.SourceInSeconds - (oldStart - value);
                // Leaving the same source window in view: the end of the source still fits because only the start moved.
                layer.SourceInSeconds = Round(Math.Clamp(newSourceIn, 0, maxSource));
            }
        }

        layer.StartSeconds = Round(value);
        if (layer.EndSeconds - layer.StartSeconds < MinLayerLength - 1e-9)
        {
            layer.EndSeconds = Round(layer.StartSeconds + MinLayerLength);
        }

        RecordEdit(before, coalesce);
        return true;
    }

    /// <summary>Trims the right edge of a layer item. Media layers cannot pass the end of their source file.</summary>
    public bool TrimLayerEnd(int id, double newEnd, bool coalesce = false)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || !double.IsFinite(newEnd))
        {
            return false;
        }

        var before = CaptureSnapshot();
        var minEnd = layer.StartSeconds + MinLayerLength;
        var maxEnd = Duration;
        if (layer.Kind != LayerKind.Text && layer.SourceDurationSeconds > 0)
        {
            maxEnd = Math.Min(maxEnd, layer.StartSeconds + Math.Max(0, layer.SourceDurationSeconds - layer.SourceInSeconds));
        }

        if (maxEnd < minEnd - 1e-9)
        {
            return false;
        }

        layer.EndSeconds = Round(Clamp(newEnd, minEnd, maxEnd));
        RecordEdit(before, coalesce);
        return true;
    }

    public bool SetLayerVolume(int id, double volume, bool coalesce = false)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || !double.IsFinite(volume))
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.Volume = Math.Round(Math.Clamp(volume, 0, 200), 1);
        RecordEdit(before, coalesce);
        return true;
    }

    public bool SetLayerMuted(int id, bool muted)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null)
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.Muted = muted;
        RecordEdit(before);
        return true;
    }

    public bool SetLayerHidden(int id, bool hidden)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null)
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.Hidden = hidden;
        RecordEdit(before);
        return true;
    }

    public bool SetLayerPip(int id, PipCorner corner, int widthPercent)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind != LayerKind.Video)
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.PipCorner = corner;
        layer.PipWidthPercent = Math.Clamp(widthPercent, 20, 45);
        RecordEdit(before);
        return true;
    }

    public bool SetLayerText(int id, string text, TextSizeOption size, TextPlacement placement, string color)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind != LayerKind.Text)
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.Text = text ?? "";
        layer.TextSize = size;
        layer.TextPlacement = placement;
        layer.TextColor = string.IsNullOrWhiteSpace(color) ? LayerTextColors.Paper : color;
        RecordEdit(before);
        return true;
    }

    public bool SetLayerAudioFx(int id, double speed, double pitchSemitones, LayerAudioFilter filter)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind == LayerKind.Text)
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.AudioSpeed = LayerAudioFx.ClampSpeed(speed);
        layer.AudioPitchSemitones = LayerAudioFx.ClampPitch(pitchSemitones);
        layer.AudioFilter = filter;

        // A faster layer needs more source per timeline second: keep the bar inside what the file can supply.
        if (layer.SourceDurationSeconds > 0 && layer.AudioSpeed > 0)
        {
            var remainingSource = Math.Max(0, layer.SourceDurationSeconds - layer.SourceInSeconds);
            var maxTimeline = remainingSource / layer.AudioSpeed;
            if (layer.EndSeconds - layer.StartSeconds > maxTimeline + 1e-9)
            {
                layer.EndSeconds = Round(layer.StartSeconds + Math.Max(MinLayerLength, maxTimeline));
            }
        }

        RecordEdit(before);
        return true;
    }

    // ----- Pixel-precise text properties -----

    public bool SetLayerTextContent(int id, string text, bool coalesce = false)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind != LayerKind.Text)
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.Text = text ?? "";
        RecordEdit(before, coalesce);
        return true;
    }

    public bool SetLayerTextPixels(int id, int pixelSize)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind != LayerKind.Text)
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.TextPixelSize = Math.Clamp(pixelSize, 4, 2000);
        RecordEdit(before);
        return true;
    }

    public bool SetLayerTextFont(int id, string? fontFamily, bool bold)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind != LayerKind.Text)
        {
            return false;
        }

        var cleaned = (fontFamily ?? "").Trim();
        if (cleaned.Length == 0)
        {
            cleaned = "Segoe UI";
        }

        var before = CaptureSnapshot();
        layer.TextFont = cleaned.Length > 80 ? cleaned[..80] : cleaned;
        layer.TextBold = bold;
        RecordEdit(before);
        return true;
    }

    public bool SetLayerTextColor(int id, string? color, bool coalesce = false)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind != LayerKind.Text)
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.TextColor = LayerTextColors.NormalizeHex(color, LayerTextColors.Paper);
        RecordEdit(before, coalesce);
        return true;
    }

    public bool SetLayerTextBackground(int id, string? color, double opacityPercent, bool coalesce = false)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind != LayerKind.Text)
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.TextBackgroundColor = LayerTextColors.NormalizeHex(color, LayerTextColors.DefaultBackground);
        layer.TextBackgroundOpacity = double.IsFinite(opacityPercent) ? Math.Round(Math.Clamp(opacityPercent, 0, 100), 1) : 0;
        RecordEdit(before, coalesce);
        return true;
    }

    public bool SetLayerTextPosition(int id, double x, double y, bool coalesce = false)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind != LayerKind.Text || !double.IsFinite(x) || !double.IsFinite(y))
        {
            return false;
        }

        var before = CaptureSnapshot();
        layer.TextX = Math.Round(Math.Clamp(x, 0, Math.Max(2, SourceWidth)));
        layer.TextY = Math.Round(Math.Clamp(y, 0, Math.Max(2, SourceHeight)));
        RecordEdit(before, coalesce);
        return true;
    }

    public bool ResetLayerTextPosition(int id)
    {
        var layer = Layers.FirstOrDefault(l => l.Id == id);
        if (layer is null || layer.Kind != LayerKind.Text)
        {
            return false;
        }

        var before = CaptureSnapshot();
        var size = layer.TextPixelSize > 0 ? layer.TextPixelSize : DefaultTextPixelSize(SourceWidth, SourceHeight);
        var (x, y) = DefaultTextBox(SourceWidth, SourceHeight, layer.Text, size);
        layer.TextX = x;
        layer.TextY = y;
        RecordEdit(before);
        return true;
    }

    // ----- Layer clipboard (right-click Copy, Cut, Paste) -----

    public bool CopySelectedLayer()
    {
        var layer = SelectedLayer;
        if (layer is null)
        {
            PendingNotice = "Select a layer to copy.";
            return false;
        }

        ClipboardLayer = layer.Clone();
        Clipboard = null;
        return true;
    }

    public bool CopyLayer(int id)
    {
        if (!SelectLayer(id))
        {
            return false;
        }

        return CopySelectedLayer();
    }

    public bool CutSelectedLayer()
    {
        var layer = SelectedLayer;
        if (layer is null)
        {
            PendingNotice = "Select a layer to cut.";
            return false;
        }

        var before = CaptureSnapshot();
        ClipboardLayer = layer.Clone();
        Clipboard = null;
        Layers.Remove(layer);
        if (SelectedLayerId == layer.Id)
        {
            SelectedLayerId = null;
        }

        RecordEdit(before);
        return true;
    }

    /// <summary>Pastes the copied layer at a timeline time. The pasted layer is selected and returned.</summary>
    public EditorLayer? PasteLayerAt(double seconds)
    {
        if (ClipboardLayer is null)
        {
            PendingNotice = "Copy a layer first.";
            return null;
        }

        if (Duration < MinLayerLength)
        {
            return null;
        }

        var start = Round(Clamp(double.IsFinite(seconds) ? seconds : 0, 0, Math.Max(0, Duration - MinLayerLength)));
        var wanted = Math.Max(MinLayerLength, ClipboardLayer.TimelineDuration);
        var length = Math.Min(wanted, Duration - start);
        if (length < MinLayerLength - 1e-9)
        {
            PendingNotice = "There is no room to paste this layer.";
            return null;
        }

        var before = CaptureSnapshot();
        var layer = ClipboardLayer.Clone();
        layer.Id = _nextLayerId++;
        layer.Name = NextLayerName(layer.Kind);
        layer.StartSeconds = start;
        layer.EndSeconds = Round(start + length);
        layer.SourceInSeconds = Math.Min(layer.SourceInSeconds, layer.SourceDurationSeconds > 0 ? layer.SourceDurationSeconds : layer.SourceInSeconds);
        Layers.Add(layer);
        SelectedLayerId = layer.Id;
        SelectedClipId = null;
        SelectedMainSegmentId = null;
        InPoint = null;
        OutPoint = null;
        WorkingCrop = CropSettings.Default(SourceWidth, SourceHeight);
        IsCropPreview = false;
        RecordEdit(before);
        return layer;
    }

    /// <summary>Cloned layers for the clip export dialog, so later edits cannot change a running export.</summary>
    public IReadOnlyList<EditorLayer> ExportLayers()
    {
        return Layers.Select(l => l.Clone()).ToList();
    }

    /// <summary>Copies of the clips for saving to the project cache.</summary>
    public List<EditorClip> CaptureClips()
    {
        return Clips.Select(c => c.Clone()).ToList();
    }

    /// <summary>Copies of the main-track parts for saving to the project cache.</summary>
    public List<EditorMainSegment> CaptureMainSegments()
    {
        return MainSegments.Select(s => s.Clone()).ToList();
    }

    /// <summary>
    /// Restores clips, layers and main-track parts from a saved project. Selection starts empty.
    /// A null mainSegments list means a version 1 project and restores the full untouched main video.
    /// </summary>
    public void RestoreProject(
        IEnumerable<EditorClip>? clips,
        IEnumerable<EditorLayer>? layers,
        double? inPoint = null,
        double? outPoint = null,
        CropSettings? workingCrop = null,
        IEnumerable<EditorMainSegment>? mainSegments = null)
    {
        ResetHistory();
        Clips.Clear();
        Layers.Clear();
        MainSegments.Clear();
        Clipboard = null;
        ClipboardLayer = null;
        SelectedClipId = null;
        SelectedLayerId = null;
        SelectedMainSegmentId = null;
        InPoint = null;
        OutPoint = null;
        WorkingCrop = workingCrop ?? CropSettings.Default(SourceWidth, SourceHeight);
        IsCropPreview = false;
        PendingNotice = null;

        _nextMainId = 1;
        _nextMainNumber = 1;
        if (mainSegments is null)
        {
            ResetMainVideo();
        }
        else
        {
            foreach (var segment in mainSegments)
            {
                if (segment is null || !double.IsFinite(segment.StartSeconds) || !double.IsFinite(segment.EndSeconds) || segment.EndSeconds <= segment.StartSeconds)
                {
                    continue;
                }

                var start = Round(Clamp(segment.StartSeconds, 0, Duration));
                var end = Round(Clamp(segment.EndSeconds, start, Duration));
                if (end - start < MinClipLength - 1e-9 || segment.Id <= 0)
                {
                    continue;
                }

                var number = segment.Number > 0 ? segment.Number : MainSegments.Count + 1;
                var length = end - start;
                var sourceStart = double.IsFinite(segment.SourceStartSeconds)
                    ? Round(Clamp(segment.SourceStartSeconds, 0, Math.Max(0, Duration - length)))
                    : 0;
                MainSegments.Add(new EditorMainSegment
                {
                    Id = segment.Id,
                    Number = number,
                    StartSeconds = start,
                    EndSeconds = end,
                    SourceStartSeconds = sourceStart
                });
                _nextMainId = Math.Max(_nextMainId, segment.Id + 1);
                _nextMainNumber = Math.Max(_nextMainNumber, number + 1);
            }

            if (MainSegments.Count == 0)
            {
                _nextMainId = 1;
                _nextMainNumber = 1;
            }
        }

        foreach (var clip in clips ?? Enumerable.Empty<EditorClip>())
        {
            if (clip is null || !double.IsFinite(clip.StartSeconds) || !double.IsFinite(clip.EndSeconds) || clip.EndSeconds <= clip.StartSeconds)
            {
                continue;
            }

            var start = Round(Clamp(clip.StartSeconds, 0, Duration));
            var end = Round(Clamp(clip.EndSeconds, 0, Duration));
            if (end - start < MinClipLength - 1e-9 || clip.Id <= 0 || clip.Number <= 0)
            {
                continue;
            }

            Clips.Add(new EditorClip
            {
                Id = clip.Id,
                Number = clip.Number,
                StartSeconds = start,
                EndSeconds = end,
                Crop = clip.Crop ?? CropSettings.Default(SourceWidth, SourceHeight)
            });
            _nextClipId = Math.Max(_nextClipId, clip.Id + 1);
            _nextNumber = Math.Max(_nextNumber, clip.Number + 1);
        }

        foreach (var layer in layers ?? Enumerable.Empty<EditorLayer>())
        {
            if (layer is null || layer.Id <= 0 || !double.IsFinite(layer.StartSeconds) || !double.IsFinite(layer.EndSeconds) || layer.EndSeconds <= layer.StartSeconds)
            {
                continue;
            }

            var copy = layer.Clone();
            copy.StartSeconds = Round(Clamp(copy.StartSeconds, 0, Duration));
            copy.EndSeconds = Round(Clamp(copy.EndSeconds, copy.StartSeconds + MinLayerLength, Duration));
            copy.AudioSpeed = LayerAudioFx.ClampSpeed(copy.AudioSpeed);
            copy.AudioPitchSemitones = LayerAudioFx.ClampPitch(copy.AudioPitchSemitones);
            if (copy.Kind == LayerKind.Text)
            {
                copy.TextColor = LayerTextColors.NormalizeHex(copy.TextColor, LayerTextColors.Paper);
            }
            copy.TextBackgroundColor = LayerTextColors.NormalizeHex(copy.TextBackgroundColor, LayerTextColors.DefaultBackground);
            copy.TextBackgroundOpacity = Math.Clamp(copy.TextBackgroundOpacity, 0, 100);
            Layers.Add(copy);
            _nextLayerId = Math.Max(_nextLayerId, copy.Id + 1);
            var kindIndex = (int)copy.Kind;
            if (kindIndex >= 0 && kindIndex < _nextLayerNumber.Length)
            {
                var number = ParseTrailingNumber(copy.Name);
                _nextLayerNumber[kindIndex] = Math.Max(_nextLayerNumber[kindIndex], number + 1);
            }
        }

        // Saved In/Out marks belong to a selected clip, and selection is not saved. Start with no handles.
        InPoint = null;
        OutPoint = null;
    }

    private static int ParseTrailingNumber(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return 0;
        }

        var parts = name.Trim().Split(' ');
        return parts.Length > 0 && int.TryParse(parts[^1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : 0;
    }

    public void Clear()
    {
        ResetHistory();
        Clips.Clear();
        Layers.Clear();
        Clipboard = null;
        ClipboardLayer = null;
        _nextMainId = 1;
        _nextMainNumber = 1;
        ResetMainVideo();
        NewClip();
        PendingNotice = null;
    }

    private static double Clamp(double value, double min, double max)
    {
        if (max < min)
        {
            max = min;
        }

        return Math.Clamp(value, min, max);
    }

    private static double Round(double seconds)
    {
        var rounded = Math.Round(seconds, 3, MidpointRounding.AwayFromZero);
        return Math.Abs(rounded) < 0.0005 ? 0 : rounded;
    }
}
