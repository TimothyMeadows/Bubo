using Bubo.Performance.Domain;

internal static class PerformanceLiveTests
{
    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        var id = Guid.NewGuid();
        var time = new TestClock();
        var limits = new LivePerformanceLimits(
            Rate: 24_000, AudioChannels: 1, Capacity: 8, MaximumBlock: 4, FacialCapacity: 8,
            MinimumFaceInterval: 1, LookAhead: 2, Hold: 1, Release: 2, MaximumFrames: 30, Lifetime: TimeSpan.FromSeconds(2),
            Underrun: LiveUnderrun.HoldThenRelease);
        var live = new PerformanceLiveSession(id, 1, limits, [.1f], time);
        var rejectedCapacity = false;
        try { _ = new PerformanceLiveSession(id, 1, limits with { FacialCapacity = 2, LookAhead = 3 }, [.1f], time); }
        catch (ArgumentException error) { rejectedCapacity = error.Message.Contains("look-ahead", StringComparison.Ordinal); }
        check(rejectedCapacity, "live rejects a face queue too small to reach startup look-ahead");
        var rejectedAudioCapacity = false;
        try { _ = new PerformanceLiveSession(id, 1, limits with { Capacity = 3, MaximumBlock = 3,
            MinimumFaceInterval = 2, LookAhead = 3 }, [.1f], time); }
        catch (ArgumentException error) { rejectedAudioCapacity = error.Message.Contains("audio buffer", StringComparison.Ordinal); }
        check(rejectedAudioCapacity, "live requires enough audio capacity to reach the startup face watermark");
        rejectedAudioCapacity = false;
        try { _ = new PerformanceLiveSession(id, 1, limits with { Capacity = 4, MaximumBlock = 3,
            FacialCapacity = 3, MinimumFaceInterval = 2, LookAhead = 3 }, [.1f], time); }
        catch (ArgumentException error) { rejectedAudioCapacity = error.Message.Contains("entire block", StringComparison.Ordinal); }
        check(rejectedAudioCapacity, "live startup capacity includes all samples in the crossing block");
        var buffer = new float[4];
        var pose = new float[1];
        check(live.PushAudio(id, 1, 0, 0, [.1f, .2f, .3f, .4f]) == LiveInputResult.Accepted
            && live.ReadForPlayback(id, 1, buffer) == 0 && live.ReadForSolver(id, 1, buffer) == 4,
            "live waits for the selected sample look-ahead while the local solver can pre-read");
        check(live.PushFace(id, 1, 0, [.1f]) == LiveInputResult.Accepted
            && live.PushFace(id, 1, 2, [.9f]) == LiveInputResult.Accepted
            && live.ReadForPlayback(id, 1, buffer) == 4 && buffer[3] == .4f
            && live.Present(id, 1, 1, pose) == LivePoseResult.Applied && Math.Abs(pose[0] - .5f) < 1e-6,
            "live copies and interpolates exact face timestamps from played audio");
        reject(() => live.PushAudio(id, 1, 2, 4, [.4f]), "live refuses an out-of-order audio packet");
        reject(() => live.PushFace(id, 1, 2, [.9f]), "live refuses duplicate facial timestamps");
        check(live.PushAudio(id, 1, 1, 4, [.5f, .6f, .7f]) == LiveInputResult.Accepted
            && live.PushAudio(id, 1, 2, 7, [.8f, .9f, 1f, -.1f]) == LiveInputResult.Accepted
            && live.PushAudio(id, 1, 3, 11, [.2f, .3f]) == LiveInputResult.Backpressure,
            "live ring wraps and backpressures without dropping a pending block");
        check(live.ReadForSolver(id, 1, buffer) == 4 && buffer.SequenceEqual(new[] {.5f, .6f, .7f, .8f})
            && live.ReadForPlayback(id, 1, buffer) == 4 && buffer[3] == .8f
            && live.PushAudio(id, 1, 3, 11, [.2f, .3f]) == LiveInputResult.Accepted,
            "live readers independently drain audio and retry the exact block after backpressure");
        check(live.Present(id, 1, 3, pose) == LivePoseResult.Held && pose[0] == .9f
            && live.Present(id, 1, 4, pose) == LivePoseResult.Released && Math.Abs(pose[0] - .5f) < 1e-6
            && live.Present(id, 1, 6, pose) == LivePoseResult.Released && Math.Abs(pose[0] - .1f) < 1e-6,
            "live underrun holds briefly and releases to the exact neutral");
        check(live.Cancel(id, 1) && live.Cancel(id, 1) && !live.Close(id, 1)
            && live.ReadForPlayback(id, 1, buffer) == 0 && live.PushFace(id, 1, 4, [.8f]) == LiveInputResult.Stale,
            "retiring live sessions invalidates late callbacks and releases buffered state");

        var replacement = new PerformanceLiveSession(id, 2, limits with { Underrun = LiveUnderrun.Pause }, [.1f], time);
        check(replacement.PushAudio(id, 1, 0, 0, [.4f]) == LiveInputResult.Stale
            && !replacement.Cancel(id, 1) && replacement.PushAudio(id, 2, 0, 0, [.1f, .2f, .3f, .4f]) == LiveInputResult.Accepted,
            "a late session generation cannot write to or cancel the replacement");
        _ = replacement.ReadForSolver(id, 2, buffer);
        _ = replacement.PushFace(id, 2, 0, [.2f]);
        _ = replacement.PushFace(id, 2, 2, [.8f]);
        check(replacement.Flush(id, 2) == 4 && replacement.ReadForPlayback(id, 2, buffer) == 4
            && replacement.Present(id, 2, 3, pose) == LivePoseResult.Pause,
            "live alternative underrun explicitly asks the playback device to pause");
        check(replacement.Present(id, 2, 4, pose) == LivePoseResult.Ended && replacement.Close(id, 2) && replacement.Close(id, 2),
            "live flush and close retire a drained line");
        var expiring = new PerformanceLiveSession(id, 3, limits, [.1f], time);
        time.Advance(TimeSpan.FromSeconds(3));
        check(expiring.PushAudio(id, 3, 0, 0, [.1f, .2f]) == LiveInputResult.Stale && !expiring.Close(id, 3),
            "live monotonic deadline retires abandoned sessions");
    }

    sealed class TestClock : TimeProvider
    {
        long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Advance(TimeSpan duration) => ticks += duration.Ticks;
    }
}
