using System.Text;
using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

internal static class InferredPerformanceTests
{
    static readonly LivePerformanceLimits Limits = new(
        Rate: 24_000, AudioChannels: 1, Capacity: 8, MaximumBlock: 4, FacialCapacity: 4,
        MinimumFaceInterval: 2, LookAhead: 2, Hold: 1, Release: 2, MaximumFrames: 12,
        Lifetime: TimeSpan.FromSeconds(10), Underrun: LiveUnderrun.HoldThenRelease);

    public static void Run(Action<bool, string> check, Action<Action, string> reject)
    {
        ProviderCadence(check, reject);
        AheadOfTheClient(check, reject);
        Backpressure(check, reject);
        Underrun(check);
        EndAndAuthority(check, reject);
        InvalidProviderData(check);
        PinnedPipe(check, reject);
    }

    static void ProviderCadence(Action<bool, string> check, Action<Action, string> reject)
    {
        var clock = new Clock(24_000, At(2_400));
        var profile = Limits with { Capacity = 256, MaximumBlock = 64, FacialCapacity = 193,
            MinimumFaceInterval = 1, LookAhead = 192, MaximumFrames = clock.Length.Value };
        var ticket = new BufferedPerformanceTicket(Guid.NewGuid(), 1);
        PerformanceLiveSession.ValidateProfile(ticket.Session, ticket.Generation, profile, [.1f]);
        reject(() => InferredPerformanceTransport.ValidateProviderCadence(clock, profile, 16_000),
            "provider admission refuses a generically valid profile whose ring fills before the next 60 Hz face");

        profile = profile with { Capacity = 656 };
        InferredPerformanceTransport.ValidateProviderCadence(clock, profile, 16_000);
        reject(() => InferredPerformanceTransport.ValidateProviderCadence(clock, profile with { Capacity = 655 }, 16_000),
            "provider admission accounts for the full block crossing the latest possible startup face");
        var source = new FakeSource();
        source.AddMastered(2_400, 191, .3f);
        source.AddMastered(2_400, 593, .7f);
        var samples = Enumerable.Repeat(.4f, 2400).ToArray();
        using var live = Open(ticket, new TestClock(), source, samples, profile);
        var audio = new float[64];
        _ = live.PushAudio(ticket, 0, At(0), 16);
        for (var index = 0; index < 9; index++)
            _ = live.PushAudio(ticket, index + 1, At(16 + index * 64), 64);
        check(live.Progress().Queued == At(592) && live.ReadForPlayback(ticket, audio) == 0
            && live.PushAudio(ticket, 10, At(592), 64).Status == LiveInputResult.Accepted
            && live.ReadForPlayback(ticket, audio) == 64 && audio.All(value => Near(value, .4f)),
            "an admitted ring accepts the worst-case partial starting sequence and releases the exact audio once a face arrives");

        var fastOnset = profile with { Capacity = 656, MinimumFaceInterval = 399, FacialCapacity = 3 };
        InferredPerformanceTransport.ValidateProviderCadence(clock, fastOnset, 16_000);
        reject(() => InferredPerformanceTransport.ValidateProviderCadence(clock, fastOnset with { FacialCapacity = 2 }, 16_000),
            "startup needs room for the derived origin and two measured poses when the first is earlier than look-ahead");
        var onsetSource = new FakeSource();
        long Master(long provider) => Timeline.Convert(provider, 16_000, 24_000);
        onsetSource.AddMastered(2_400, Master(-133), 0);
        onsetSource.AddMastered(2_400, Master(133), 1);
        onsetSource.AddMastered(2_400, Master(400), 0);
        using var onset = Open(ticket, new TestClock(), onsetSource, samples.ToArray(), fastOnset);
        for (var index = 0; index < 4; index++)
            _ = onset.PushAudio(ticket, index, At(index * 64), 64);
        for (var index = 0; index < 4; index++)
            check(onset.ReadForPlayback(ticket, audio) == 64, "startup retains the first measured face before playing PCM");
        var pose = new float[1];
        check(Master(133) == 200 && onset.Present(ticket, At(0), pose) == LivePoseResult.Applied && Near(pose[0], .5f)
            && onset.Present(ticket, At(200), pose) == LivePoseResult.Applied && Near(pose[0], 1f),
            "a derived tick-zero key preserves the valid measured peak inside the first nominal callback interval");
        var nominalSpacing = fastOnset with { Capacity = 1024, MinimumFaceInterval = 400 };
        reject(() => InferredPerformanceTransport.ValidateProviderCadence(clock, nominalSpacing, 16_000),
            "a 266-sample 16 kHz callback can have only 399 samples between poses on the master clock");
        InferredPerformanceTransport.ValidateProviderCadence(clock, nominalSpacing, 48_000);
        reject(() => InferredPerformanceTransport.ValidateProviderCadence(clock, nominalSpacing, 7_999),
            "an out-of-profile provider sample rate is rejected before opening a live worker");

        var rounded = nominalSpacing with { MinimumFaceInterval = 399, LookAhead = 401 };
        var roundedBatch = Audio2FaceStreamTests.RoundedStartupBatch();
        check(roundedBatch.Frames.Select(frame => frame.Tick.Value).SequenceEqual(new long[] { 1, 400, 800, 1200, 1600, 2000 }),
            "the packet decoder admits the 399-sample opening interval on the 24 kHz master clock");
        PerformanceLiveSession.ValidateProfile(ticket.Session, ticket.Generation, rounded, [.1f]);
        reject(() => InferredPerformanceTransport.ValidateProviderCadence(clock, rounded, 24_000),
            "three slots cannot fit the derived origin, both measured frames before look-ahead and the first ready frame");
        rounded = rounded with { FacialCapacity = 4 };
        InferredPerformanceTransport.ValidateProviderCadence(clock, rounded, 24_000);
        var roundedSource = new FakeSource();
        foreach (var frame in roundedBatch.Frames)
            roundedSource.Add(new(roundedBatch.AcceptedAtMaster, new BufferedFaceFrame(frame.Tick, frame.Values.ToArray())));
        using var roundedLive = Open(ticket, new TestClock(), roundedSource, samples.ToArray(), rounded);
        check(Enumerable.Range(0, 12).All(index =>
            roundedLive.PushAudio(ticket, index, At(index * 64), 64).Status == LiveInputResult.Accepted),
            "the exact startup packet sequence retains authorized PCM before playback");
        check(roundedLive.ReadForPlayback(ticket, audio) == 0
            && roundedLive.PushAudio(ticket, 12, At(768), 64).Status == LiveInputResult.Accepted
            && roundedLive.ReadForPlayback(ticket, audio) == 64 && audio.All(value => Near(value, .4f)),
            "the fourth facial slot allows startup as soon as the tick 800 packet is backed by approved PCM");
    }

    static void AheadOfTheClient(Action<bool, string> check, Action<Action, string> reject)
    {
        var clock = new TestClock();
        var ticket = new BufferedPerformanceTicket(Guid.NewGuid(), 4);
        var source = new FakeSource();
        var exact = Samples();
        using var live = Open(ticket, clock, source, exact);
        source.AddMastered(12, -2, .2f);
        source.AddMastered(12, 2, .6f);
        source.AddMastered(12, 4, .8f);
        source.AddMastered(12, 6, .7f);
        source.AddMastered(12, 8, .5f);
        source.AddMastered(12, 10, .3f);
        source.Add(new InferredFaceUpdate(At(12), new BufferedFaceFrame(At(12), [.3f]), At(12)));
        var audio = new float[4];
        var pose = new float[1];
        check(live.ReadForPlayback(ticket, audio) == 0 && audio.All(value => value == 0)
            && live.Present(ticket, At(0), pose) == LivePoseResult.Waiting && Near(pose[0], .1f)
            && source.Offered.Count == 0, "an inferred worker ahead of the client cannot release unpushed audio or a face pose");
        var first = live.PushAudio(ticket, 0, At(0), 3);
        check(first.Status == LiveInputResult.Accepted && first.NextStart == At(3) && first.NextSequence == 1
            && live.ReadForPlayback(ticket, audio) == 3
            && audio.AsSpan(0, 3).SequenceEqual(exact.AsSpan(0, 3)) && audio[3] == 0,
            "an inferred transport releases only the exact approved same-take slice");
        check(live.Present(ticket, At(0), pose) == LivePoseResult.Applied && Near(pose[0], .4f)
            && live.Present(ticket, At(1), pose) == LivePoseResult.Applied && Near(pose[0], .5f),
            "signed preroll and the first observed positive frame interpolate a distinct mastered pose at zero");
        reject(() => live.Present(ticket, At(4), pose), "an inferred actor cannot present samples it was never given");
        reject(() => live.Flush(ticket), "an early inferred flush cannot authorize unpushed samples");

        _ = live.PushAudio(ticket, 1, At(3), 4);
        check(live.ReadForPlayback(ticket, audio) == 4 && audio.SequenceEqual(exact.Skip(3).Take(4))
            && live.Present(ticket, At(5), pose) == LivePoseResult.Applied && Near(pose[0], .75f),
            "inferred poses remain aligned to played samples across the second authorized input block");
        _ = live.PushAudio(ticket, 2, At(7), 4);
        _ = live.PushAudio(ticket, 3, At(11), 1);
        check(live.Flush(ticket) == At(12) && live.ReadForPlayback(ticket, audio) == 4
            && audio.SequenceEqual(exact.Skip(7).Take(4))
            && live.Present(ticket, At(11), pose) == LivePoseResult.Applied && Near(pose[0], .3f)
            && live.ReadForPlayback(ticket, audio) == 1 && Near(audio[0], exact[11])
            && live.Present(ticket, At(12), pose) == LivePoseResult.Ended && Near(pose[0], .1f)
            && live.Progress() == new BufferedPerformanceProgress(At(12), At(12), At(12))
            && live.Close(ticket) && live.Close(ticket) && source.DisposeCount == 1,
            "the inferred session flushes and closes only after genuine full coverage and the exact playback endpoint");
        check(source.Offered.SequenceEqual(Samples()) && exact.All(value => value == 0),
            "the source sees immutable authorized slices in order and retirement clears the owned decoded PCM");
    }

    static void Backpressure(Action<bool, string> check, Action<Action, string> reject)
    {
        var clock = new TestClock();
        var ticket = new BufferedPerformanceTicket(Guid.NewGuid(), 2);
        var source = new FakeSource { HoldOffers = true };
        using var live = Open(ticket, clock, source, Samples(), Limits with { FacialCapacity = 2 });
        var audio = new float[4];
        var pose = new float[1];
        _ = live.PushAudio(ticket, 0, At(0), 4);
        _ = live.PushAudio(ticket, 1, At(4), 4);
        var retry = live.PushAudio(ticket, 2, At(8), 4);
        check(retry.Status == LiveInputResult.Backpressure && retry.NextSequence == 2
            && retry.NextStart == At(8) && retry.AvailableFrames == 0 && source.Offered.Count == 0,
            "the independent inferred solver and playback readers hold backpressure without dropping or reordering input");
        reject(() => live.PushAudio(ticket, 3, At(8), 4), "inferred backpressure does not allow an advanced sequence");
        source.HoldOffers = false;
        source.AddMastered(4, 2, .7f);
        source.AddMastered(4, 4, .3f);
        source.AddMastered(8, 6, .9f);
        check(live.ReadForPlayback(ticket, audio) == 4 && source.Offered.SequenceEqual(Samples().Take(8))
            && live.ReadForPlayback(ticket, audio) == 0
            && live.Present(ticket, At(0), pose) == LivePoseResult.Applied && Near(pose[0], .7f),
            "a first observed pose establishes a held zero while playback stalls at the acknowledged watermark");
        var acceptedRetry = live.PushAudio(ticket, 2, At(8), 4);
        check(acceptedRetry.Status == LiveInputResult.Accepted && source.Offered.SequenceEqual(Samples())
            && live.Present(ticket, At(4), pose) == LivePoseResult.Applied && Near(pose[0], .3f)
            && live.ReadForPlayback(ticket, audio) == 4
            && live.Present(ticket, At(6), pose) == LivePoseResult.Applied && Near(pose[0], .9f),
            "a bounded pending face update survives queue pressure and arrives at its next render position");
        var replacement = ticket with { Generation = 3 };
        var countBefore = source.ReadCount;
        check(!live.Cancel(replacement) && live.PushAudio(replacement, 0, At(0), 1).Status == LiveInputResult.Stale
            && live.Present(replacement, At(0), pose) == LivePoseResult.Stale
            && source.DisposeCount == 0 && source.ReadCount == countBefore,
            "a different actor generation cannot pump or retire the inferred source");
        check(live.Cancel(ticket) && live.Cancel(ticket) && source.DisposeCount == 1
            && live.ReadForPlayback(ticket, audio) == 0 && audio.All(value => value == 0),
            "same-generation cancellation requests source retirement once and clears audio");
    }

    static void Underrun(Action<bool, string> check)
    {
        foreach (var policy in new[] { LiveUnderrun.HoldThenRelease, LiveUnderrun.Pause })
        {
            var clock = new TestClock();
            var ticket = new BufferedPerformanceTicket(Guid.NewGuid(), 5);
            var source = new FakeSource();
            using var live = Open(ticket, clock, source, Samples(), Limits with { Underrun = policy });
            source.AddMastered(6, 0, .3f);
            source.AddMastered(6, 2, .8f);
            _ = live.PushAudio(ticket, 0, At(0), 4);
            var audio = new float[4];
            var pose = new float[1];
            var onset = policy == LiveUnderrun.Pause ? LivePoseResult.Pause : LivePoseResult.Held;
            check(live.ReadForPlayback(ticket, audio) == 4
                && live.Present(ticket, At(3), pose) == onset && Near(pose[0], .8f),
                "live inferred output applies the configured underrun response to actual played samples");
            if (policy != LiveUnderrun.HoldThenRelease) continue;
            _ = live.PushAudio(ticket, 1, At(4), 2);
            check(live.ReadForPlayback(ticket, audio) == 2
                && live.Present(ticket, At(5), pose) == LivePoseResult.Released && Near(pose[0], .1f),
                "an inferred underrun releases to the negotiated neutral without inventing a provider frame");
        }
    }

    static void EndAndAuthority(Action<bool, string> check, Action<Action, string> reject)
    {
        var clock = new TestClock();
        var ticket = new BufferedPerformanceTicket(Guid.NewGuid(), 9);
        var source = new FakeSource();
        var exact = Samples()[..2];
        using var live = Open(ticket, clock, source, exact, Limits with { LookAhead = 4 });
        source.AddMastered(2, 0, .2f);
        source.AddMastered(2, 2, .8f);
        _ = live.PushAudio(ticket, 0, At(0), 2);
        var audio = new float[4];
        var pose = new float[1];
        check(live.ReadForPlayback(ticket, audio) == 0 && live.Flush(ticket) == At(2)
            && live.ReadForPlayback(ticket, audio) == 1 && live.Present(ticket, At(1), pose) == LivePoseResult.Applied
            && live.ReadForPlayback(ticket, audio) == 0,
            "the shorter flushed take starts without releasing its final sample on input acceptance alone");
        reject(() => live.Close(ticket), "an input watermark alone cannot claim successful inferred face completion");
        check(source.CompletedInputs == 1 && source.DisposeCount == 0,
            "an unverified terminal remains open for its independently observed EOF");
        source.Add(new InferredFaceUpdate(At(2), CoveredEnd: At(2)));
        check(live.ReadForPlayback(ticket, audio) == 1 && live.Present(ticket, At(2), pose) == LivePoseResult.Ended
            && live.Close(ticket) && source.DisposeCount == 1,
            "verified terminal coverage releases the last audio sample before closing the inferred actor");

        source = new FakeSource();
        exact = Samples();
        using var expiring = Open(ticket, clock, source, exact, expiresAt: clock.GetUtcNow().AddSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        check(expiring.Info.Lifetime == TimeSpan.FromSeconds(1)
            && expiring.PushAudio(ticket, 0, At(0), 1).Status == LiveInputResult.Stale
            && source.ReadCount == 0 && source.Offered.Count == 0 && source.DisposeCount == 1
            && exact.All(value => value == 0), "an expired inferred authorization retires before reading or offering private audio");

        using var cancel = new CancellationTokenSource();
        source = new FakeSource();
        using var interrupted = Open(ticket, clock, source, Samples(), cancellation: cancel.Token);
        cancel.Cancel();
        try
        {
            _ = interrupted.ReadForPlayback(ticket, audio);
            check(false, "owned cancellation must interrupt an inferred session");
        }
        catch (OperationCanceledException)
        {
            check(source.ReadCount == 0 && source.DisposeCount == 1,
                "owned cancellation retires the inferred source before any additional provider read");
        }
    }

    static void InvalidProviderData(Action<bool, string> check)
    {
        var malformed = new InferredFaceUpdate[][]
        {
            [new(At(13))],
            [new(At(4)), new(At(3))],
            [new(At(1), new BufferedFaceFrame(At(2), [.3f]))],
            [new(At(4), new BufferedFaceFrame(At(0), [float.NaN]))],
            [new(At(12), CoveredEnd: At(12))],
            [new(At(4), new BufferedFaceFrame(At(-1), [.3f])), new(At(4), new BufferedFaceFrame(At(-1), [.3f]))]
        };
        foreach (var packets in malformed)
        {
            var clock = new TestClock();
            var ticket = new BufferedPerformanceTicket(Guid.NewGuid(), 2);
            var source = new FakeSource();
            var exact = Samples();
            using var live = Open(ticket, clock, source, exact);
            foreach (var packet in packets) source.Add(packet);
            try
            {
                _ = live.PushAudio(ticket, 0, At(0), 4);
                check(false, "invalid inferred source data must terminate before playback");
            }
            catch (InvalidDataException)
            {
                check(source.DisposeCount == 1 && exact.All(value => value == 0)
                    && live.ReadForPlayback(ticket, new float[4]) == 0,
                    "invalid inferred source data retires the worker and clears its pending take");
            }
        }
    }

    static void PinnedPipe(Action<bool, string> check, Action<Action, string> reject)
    {
        var folder = Path.Combine(Environment.CurrentDirectory, ".bubo", "inferred-pipe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var workspace = new Workspace(folder);
        var time = new TestClock();
        var ticket = new BufferedPerformanceTicket(Guid.NewGuid(), 1);
        var request = new FileIdentity("input/open.json", new string('a', 64));
        var source = new FakeSource();
        var calls = 0;
        ILocalPerformanceTransport Factory(Workspace actual, FileIdentity open, TimeProvider? selected,
            CancellationToken cancellation)
        {
            calls++;
            check(actual == workspace && open == request && selected == time && !cancellation.IsCancellationRequested,
                "selected transport factory receives only the exact pinned open binding");
            return Open(ticket, time, source, Samples());
        }

        byte[] Lines(FileIdentity selected) => Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { schemaVersion = "bubo-buffered-live-command/v1", operation = "open", request = selected },
                JsonSerializerOptions.Web) + "\n"
            + JsonSerializer.Serialize(new { schemaVersion = "bubo-buffered-live-command/v1", operation = "cancel", ticket },
                JsonSerializerOptions.Web) + "\n");
        var commands = Lines(request);
        using var pipe = new MemoryStream();
        pipe.Write(commands);
        pipe.Position = 0;
        var result = BufferedPerformancePipe.ServeConnected(workspace, pipe, time, CancellationToken.None,
            request, null, Factory).GetAwaiter().GetResult();
        check(result.Terminal == "canceled" && result.Ticket == ticket && calls == 1 && source.DisposeCount == 1,
            "the same bounded pipe can route an explicitly pinned inferred transport without changing its prepared default");
        using var wrong = new MemoryStream(Lines(request with { Sha256 = new string('b', 64) }));
        reject(() => BufferedPerformancePipe.ServeConnected(workspace, wrong, time, CancellationToken.None,
            request, null, Factory).GetAwaiter().GetResult(), "the inferred pipe rejects another request before constructing its transport");
        reject(() => BufferedPerformancePipe.ServeConnected(workspace, Stream.Null, time, CancellationToken.None,
            null, null, Factory).GetAwaiter().GetResult(), "an alternate transport factory cannot receive an unpinned open request");
        check(calls == 1, "neither unpinned alternate route can instantiate an inferred worker");
    }

    static InferredPerformanceTransport Open(BufferedPerformanceTicket ticket, TestClock time, FakeSource source,
        float[] pcm, LivePerformanceLimits? limits = null, DateTimeOffset? expiresAt = null,
        CancellationToken cancellation = default) =>
        new(ticket, new Clock(24_000, At(pcm.Length)), new string('a', 64), ["jaw-open"], [.1f], pcm,
            limits ?? Limits, expiresAt ?? time.GetUtcNow().AddSeconds(10), source, time, cancellation);

    static Tick At(long sample) => new(sample);
    static bool Near(float actual, float expected) => Math.Abs(actual - expected) < 1e-6f;
    static float[] Samples() => Enumerable.Range(1, 12).Select(index => index / 20f).ToArray();

    sealed class FakeSource : IIncrementalFaceSource
    {
        readonly Queue<InferredFaceUpdate> pending = new();
        public List<float> Offered { get; } = [];
        public bool HoldOffers { get; set; }
        public int CompletedInputs { get; private set; }
        public int DisposeCount { get; private set; }
        public int ReadCount { get; private set; }

        public void Add(InferredFaceUpdate update) => pending.Enqueue(update);
        public void AddMastered(long accepted, long tick, float value) =>
            Add(new(At(accepted), new BufferedFaceFrame(At(tick), [value])));

        public bool TryOffer(ReadOnlyMemory<float> pcm)
        {
            if (HoldOffers) return false;
            Offered.AddRange(pcm.ToArray());
            return true;
        }

        public bool TryCompleteInput()
        {
            CompletedInputs++;
            return true;
        }

        public bool TryRead(out InferredFaceUpdate update)
        {
            ReadCount++;
            return pending.TryDequeue(out update);
        }

        public void Dispose() => DisposeCount++;
    }

    sealed class TestClock : TimeProvider
    {
        long ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(ticks);
        public override long GetTimestamp() => ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan elapsed) => ticks += elapsed.Ticks;
    }
}
