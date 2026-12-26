using System.IO;
using Spektor.Controls;
using Spektor.Models;
using Spektor.Services;

namespace Spektor.Checks;

internal static partial class Program
{
    // End-of-video timeline fixes: skips clamp at the total time, late mpv positions cannot pull the
    // ended timeline back, and a timeline seek from the end clears the end state and resumes.
    private static async Task SessionEndSeekChecks()
    {
        using var dir = new TempDir("session-end-seek");
        var video = Path.Combine(dir.Path, "clip.mp4");
        File.WriteAllText(video, "x");

        var engine = new FakePlaybackEngine();
        await using var session = await NewSessionAsync(engine, QuietSettings());
        var ended = new List<PlaybackEndedEventArgs>();
        session.PlaybackEnded += (_, e) => ended.Add(e);

        await session.LoadAsync(new[] { video }, PlaybackHeaders.Empty, false, VideoQuality.Best);
        engine.RaiseFileLoaded();
        await Task.Delay(40);
        engine.RaiseProperty("duration", "30");
        engine.RaiseProperty("time-pos", "28");

        // Skipping 5 s at 28 s of a 30 s video must land on 30, not ask mpv for 33.
        await session.SeekRelativeAsync(5);
        Equal(30d, session.Position, "skip past the end clamps the timeline to the total time");
        Equal(30d, engine.LastSeekAbs ?? -1, "skip past the end seeks to the duration");
        Check(engine.LastSeekRel is null, "skip past the end does not send an overshooting relative seek");

        // mpv can report a last-frame time-pos while seeking to the end. The end hold must win.
        engine.RaiseProperty("time-pos", "28");
        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(80);
        Check(session.IsEnded && session.IsPaused, "clamped skip still raises the normal end screen state");
        Check(ended.Count == 1 && ended[0].IsReplayAvailable, "clamped skip raises one replay end event");
        Equal(30d, session.Position, "ended timeline sits at the total time");
        engine.RaiseProperty("time-pos", "28");
        Equal(30d, session.Position, "late time-pos updates cannot move the ended timeline back");

        // Choosing an earlier time on the timeline after the end resumes playback from there.
        await session.SeekAbsoluteAsync(12);
        await Task.Delay(20);
        Check(!session.IsEnded && !session.IsPaused, "timeline seek from the end clears the end state and resumes");
        Equal(12d, session.Position, "timeline seek from the end moves the playhead");
        Equal(12d, engine.LastSeekAbs ?? -1, "timeline seek from the end seeks to the chosen time");
        Equal(false, engine.LastPaused, "timeline seek from the end unpauses mpv");
        engine.RaiseProperty("time-pos", "12.4");
        Equal(12.4d, session.Position, "normal time-pos updates work again after leaving the end");

        // Skipping backward near zero clamps to zero with an absolute seek.
        await session.SeekAbsoluteAsync(2);
        await session.SeekRelativeAsync(-10);
        Equal(0d, session.Position, "skip before the start clamps to zero");
        Equal(0d, engine.LastSeekAbs ?? -1, "skip before the start seeks to zero");

        // A skip that stays inside the duration keeps using a relative seek.
        engine.RaiseProperty("time-pos", "20");
        await session.SeekRelativeAsync(4);
        Equal(24d, session.Position, "in-range skip moves the position");
        Equal(4d, engine.LastSeekRel ?? -1, "in-range skip stays relative");

        // Held end after the engine session closed: a timeline seek reloads the item and seeks there.
        engine.RaiseProperty("time-pos", "30");
        engine.RaiseProperty("eof-reached", "true");
        await Task.Delay(80);
        Check(session.IsEnded, "item is ended before the closed-engine seek check");
        engine.HasActiveMedia = false;
        var loadsBeforeSeek = engine.LoadedPrimaries.Count;
        await session.SeekAbsoluteAsync(11);
        await Task.Delay(40);
        Check(engine.LoadedPrimaries.Count == loadsBeforeSeek + 1 && engine.LoadedPrimaries.Last() == video, "timeline seek without an open engine reloads the current item");
        engine.RaiseFileLoaded();
        engine.RaiseProperty("duration", "30");
        await Task.Delay(80);
        Check(!session.IsEnded && !session.IsPaused && session.HasMedia, "reloaded timeline seek plays from the chosen time");
        Equal(11d, session.Position, "reloaded timeline seek moves the playhead to the chosen time");
        Equal(11d, engine.LastSeekAbs ?? -1, "reloaded timeline seek seeks after the file loads");
    }

    // Editor timeline edge auto-scroll helpers: the drag clamps to the visible edge and the
    // scroll speed starts slowly at the hot zone and grows toward the edge / outside the window.
    private static Task TimelineEdgeScrollChecks()
    {
        Equal(0d, EditorTimeline.EdgeScrollSpeed(200, 400), "middle of the timeline does not auto-scroll");

        var innerLeft = EditorTimeline.EdgeScrollSpeed(20, 400);
        var outerLeft = EditorTimeline.EdgeScrollSpeed(0, 400);
        Check(innerLeft < 0 && outerLeft < 0, "left edge scrolls left");
        Check(Math.Abs(innerLeft) < Math.Abs(outerLeft), "left edge scroll speed grows toward the edge");
        Equal(-EditorTimeline.MaxEdgeScrollSpeed, outerLeft, "left edge reaches maximum speed at the edge");

        var innerRight = EditorTimeline.EdgeScrollSpeed(380, 400);
        var beyondRight = EditorTimeline.EdgeScrollSpeed(450, 400);
        Check(innerRight > 0 && beyondRight > 0, "right edge scrolls right");
        Check(Math.Abs(innerRight) < Math.Abs(beyondRight), "right edge scroll speed grows toward the edge");
        Equal(EditorTimeline.MaxEdgeScrollSpeed, beyondRight, "right edge stays at maximum speed outside the window");
        Equal(0d, EditorTimeline.EdgeScrollSpeed(20, 40), "narrow viewports still keep a dead zone in the middle");
        Equal(2190d, EditorTimeline.ClampScrollOffset(2190, 120, 120, 420), "zoom anchor offset is not clamped by the old extent");
        Equal(13980d, EditorTimeline.ClampScrollOffset(20000, 120, 120, 420), "scroll offset clamps to the full zoomed extent");
        Equal(0d, EditorTimeline.ClampScrollOffset(-50, 120, 120, 420), "scroll offset clamps at zero");

        Equal(120d, EditorTimeline.ClampDragContentX(120, 0, 300), "drag inside the viewport stays under the pointer");
        Equal(0d, EditorTimeline.ClampDragContentX(-25, 0, 300), "left drag stops at the left edge");
        Equal(300d, EditorTimeline.ClampDragContentX(520, 0, 300), "right drag stops at the right edge");
        Equal(900d, EditorTimeline.ClampDragContentX(1000, 600, 300), "edge clamp follows the scrolled offset");
        Equal(600d, EditorTimeline.ClampDragContentX(500, 600, 300), "left edge clamp follows the scrolled offset");
        return Task.CompletedTask;
    }
}
