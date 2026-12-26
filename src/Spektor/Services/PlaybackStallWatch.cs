namespace Spektor.Services;

/// <summary>What the stall watchdog wants the session to do after one position sample.</summary>
public enum StallDecision
{
    /// <summary>The position moved; the watch is anchored at the new position.</summary>
    Moving,

    /// <summary>Nothing to do yet.</summary>
    Waiting,

    /// <summary>The position has been still for the stall window; reload the stream once.</summary>
    Reload,

    /// <summary>Another stall inside the reload cooldown; tell the user, do not reload.</summary>
    Notice
}

/// <summary>
/// Pure stall detector for streaming playback: tracks the last position that advanced and reports
/// when the position has not moved for <see cref="StallSeconds"/> while it should be playing.
/// The caller decides when the watch applies (not paused, not buffering, not seeking, not loading).
/// Times are milliseconds from any monotonic clock.
/// </summary>
public sealed class PlaybackStallWatch
{
    public const double StallSeconds = 9.0;
    public const long ReloadCooldownMs = 60_000;
    private const double ProgressSeconds = 0.05;

    private double _anchorPosition = double.NaN;
    private long _anchorMs;
    private long _lastReloadMs;
    private bool _noticeShown;

    /// <summary>True from the moment a reload is requested until <see cref="EndRecovery"/> is called.</summary>
    public bool RecoveryInProgress { get; private set; }

    /// <summary>Forgets the position anchor (pause, seek, buffer, reload). Keeps the reload cooldown.</summary>
    public void Reset()
    {
        _anchorPosition = double.NaN;
        _anchorMs = 0;
    }

    /// <summary>Forgets everything, including the reload cooldown. Use when a new user-driven load starts.</summary>
    public void ResetAll()
    {
        Reset();
        _lastReloadMs = 0;
        _noticeShown = false;
        RecoveryInProgress = false;
    }

    /// <summary>Marks the end of the reload task, whether it worked or not.</summary>
    public void EndRecovery()
    {
        RecoveryInProgress = false;
        Reset();
    }

    /// <summary>Feeds one playback position sample in seconds with the current time in milliseconds.</summary>
    public StallDecision Check(double position, long nowMs)
    {
        if (double.IsNaN(_anchorPosition) || Math.Abs(position - _anchorPosition) >= ProgressSeconds)
        {
            _anchorPosition = position;
            _anchorMs = nowMs;
            _noticeShown = false;
            return StallDecision.Moving;
        }

        if (nowMs - _anchorMs < (long)(StallSeconds * 1000))
        {
            return StallDecision.Waiting;
        }

        _anchorMs = nowMs;
        if (RecoveryInProgress)
        {
            return StallDecision.Waiting;
        }

        if (_lastReloadMs != 0 && nowMs - _lastReloadMs < ReloadCooldownMs)
        {
            if (_noticeShown)
            {
                return StallDecision.Waiting;
            }

            _noticeShown = true;
            return StallDecision.Notice;
        }

        _lastReloadMs = nowMs;
        _noticeShown = true;
        RecoveryInProgress = true;
        return StallDecision.Reload;
    }
}
