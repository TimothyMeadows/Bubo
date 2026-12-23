using System.Security.Cryptography;
using System.ComponentModel;
using System.Buffers.Binary;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;

static class Audio2FacePacketCaptureFixtures
{
    const string FirstFrame = "frames-00000000.bin", SecondFrame = "frames-00000001.bin";

    internal static async Task Run(Action<bool, string> check)
    {
        await VerifyLegacySpeechPort(check);
        if (!PerformanceDirectoryMove.NativePlatformSupported) return;
        var root = Directory.CreateTempSubdirectory("bubo-audio2face-packets-");
        try
        {
            if (OperatingSystem.IsWindows()) await VerifyWindowsSharing(root.FullName, check);
            VerifyOwnedWave(root.FullName, check);
            VerifyOfflineCallbackBoundaries(check);
            var shared = Directory.CreateDirectory(Path.Combine(root.FullName, "shared")).FullName;
            const UnixFileMode ownerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            const UnixFileMode ownerDirectory = ownerFile | UnixFileMode.UserExecute;
            if (OperatingSystem.IsWindows()) PrivateAttemptAclFixtures.Share(new DirectoryInfo(shared));
            else File.SetUnixFileMode(shared, ownerDirectory
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            var pcmAttempt = Path.Combine(shared, "attempt");
            Audio2FaceSpeech.CreateAttemptDirectory(pcmAttempt);
            var path = Path.Combine(pcmAttempt, "audio.pcm");
            float[] original = [-.25f, .75f, -.125f];
            using var expected = new MemoryStream();
            Audio2FaceTrack.WritePcm(expected, 16_000, original);
            var admitted = Audio2FaceSpeech.WriteOwnedPcm(path, "attempt/audio.pcm", 16_000, original);
            check(admitted.Path == "attempt/audio.pcm" && File.ReadAllBytes(path).AsSpan().SequenceEqual(expected.ToArray()),
                "Audio2Face hashes the exact existing PCM format as it writes the admitted samples");
            if (OperatingSystem.IsWindows())
            {
                var packets = Directory.CreateDirectory(Path.Combine(pcmAttempt, "packets"));
                File.WriteAllBytes(Path.Combine(packets.FullName, "open.bin"), [1]);
                PrivateAttemptAclFixtures.Check(pcmAttempt, check, "audio.pcm", "packets", Path.Combine("packets", "open.bin"));
                PrivateAttemptAclFixtures.ExistingDirectoryRemainsUntouched(shared, check);
            }
            else
                check(File.GetUnixFileMode(pcmAttempt) == ownerDirectory && File.GetUnixFileMode(path) == ownerFile,
                    "Audio2Face restricts the attempt directory and derived PCM despite a shared parent");
            File.Move(path, path + ".original");
            _ = Audio2FaceSpeech.WriteOwnedPcm(path, admitted.Path, 16_000, [.25f, .5f, .125f]);
            check(admitted.Sha256 == Convert.ToHexStringLower(SHA256.HashData(expected.ToArray()))
                && admitted.Sha256 != Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))),
                "replacing the PCM pathname cannot change the retained identity sent to the GPU guardian");

            var (closed, _) = await Capture(root.FullName, "closed", check);
            await Reject(() => closed.Read(Audio2FacePacketKind.Complete, 0, default), "inventory verification", check);
            await closed.VerifyClosed(2, default);
            check((await closed.Read(Audio2FacePacketKind.Complete, 0, default)) is [4],
                "Audio2Face releases the exact completion bytes after validating the retired packet inventory");

            var (stopped, stoppedPath) = await Capture(root.FullName, "stopped", check);
            Task VerifyStop()
            {
                stopped.VerifyStopped(default);
                return Task.CompletedTask;
            }
            await Reject(VerifyStop, "contradicts cooperative stop", check);
            File.Move(Path.Combine(stoppedPath, "complete.bin"), Path.Combine(stoppedPath, "complete.bin.pending"));
            await Reject(VerifyStop, "contradicts cooperative stop", check);
            File.Delete(Path.Combine(stoppedPath, "complete.bin.pending"));
            stopped.VerifyStopped(default);
            check(File.Exists(Path.Combine(stoppedPath, FirstFrame)),
                "an incomplete retired stream retains its work without a normal completion marker");

            var (extra, extraPath) = await Capture(root.FullName, "extra", check);
            File.WriteAllBytes(Path.Combine(extraPath, "frames-00000002.bin"), [5]);
            await Reject(() => extra.VerifyClosed(2, default), "unexpected entry", check);
            var (pending, pendingPath) = await Capture(root.FullName, "pending", check);
            File.WriteAllBytes(Path.Combine(pendingPath, "frames-00000002.bin.pending"), [5]);
            await Reject(() => pending.VerifyClosed(2, default), "unexpected entry", check);
            var (gap, gapPath) = await Capture(root.FullName, "gap", check);
            File.Delete(Path.Combine(gapPath, FirstFrame));
            await Reject(() => gap.VerifyClosed(2, default), "directory is incomplete", check);
            var (mutation, mutatedPath) = await Capture(root.FullName, "mutation", check);
            File.WriteAllBytes(Path.Combine(mutatedPath, SecondFrame), [0]);
            await Reject(() => mutation.VerifyClosed(2, default), "differs from the captured stream", check);
            var (replaced, replacedPath) = await Capture(root.FullName, "replacement", check);
            Directory.Move(replacedPath, replacedPath + "-original");
            Directory.CreateDirectory(replacedPath);
            foreach (var member in Directory.EnumerateFiles(replacedPath + "-original"))
                File.Copy(member, Path.Combine(replacedPath, Path.GetFileName(member)));
            await Reject(() => replaced.VerifyClosed(2, default), "retained physical Audio2Face packet directory", check);
            var (attempt, attemptPackets) = await Capture(root.FullName, "attempt-replacement", check);
            var attemptPath = Path.GetDirectoryName(attemptPackets)!;
            Directory.Move(attemptPath, attemptPath + "-original");
            Directory.CreateDirectory(attemptPath);
            Directory.Move(Path.Combine(attemptPath + "-original", "packets"), attemptPackets);
            await Reject(() => attempt.VerifyClosed(2, default), "retained physical Audio2Face packet directory", check);
        }
        finally { root.Delete(recursive: true); }
    }

    static async Task VerifyLegacySpeechPort(Action<bool, string> check)
    {
        var file = new FileIdentity("inputs/fixture.json", new string('a', 64));
        var installation = new SpeechInstallation("bubo-audio2face-installation/v1", "fixture", "win-x64", "regression", "fixture",
            "tools/face", file, file, [file], 16_000);
        var clock = new Clock(16_000, new Tick(1));
        var input = new SpeechNativeInput("state/fixture", installation, file, file, file, file, file,
            new Audio2FaceMap("bubo-audio2face-map/v1", []), clock, new Tick(0), new Tick(1), 1);
        var events = new List<string>();
        IPerformanceSpeech worker = new LegacySpeechWorker(events);
        Func<SpeechNativeInput, Func<CancellationToken, Task>, CancellationToken, Task<Audio2FaceProjection>> existing = worker.Generate;
        Task Reserve(CancellationToken _) { events.Add("reserve"); return Task.CompletedTask; }
        _ = await existing(input, Reserve, default);
        _ = await worker.Generate(input, () => events.Add("authority"), Reserve, default);
        check(events.SequenceEqual(["worker", "reserve", "authority", "worker", "reserve"]),
            "a legacy speech implementation and three-argument method group remain usable with the guarded overload");
    }

    sealed class LegacySpeechWorker(List<string> events) : IPerformanceSpeech
    {
        public async Task<Audio2FaceProjection> Generate(SpeechNativeInput input, Func<CancellationToken, Task> reserve,
            CancellationToken cancellation)
        {
            events.Add("worker");
            await reserve(cancellation);
            return new Audio2FaceProjection(new Track("bubo-face-track/v1", "speech", input.Clock, []), 0, new FrameRate(60, 1), 16_000, 0, 0, []);
        }
    }

    static void VerifyOfflineCallbackBoundaries(Action<bool, string> check)
    {
        static MemoryStream Packet(long[] positions, long moving)
        {
            var output = new MemoryStream();
            using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write("BUBOA2F1"u8);
            writer.Write(48_000);
            writer.Write(60);
            writer.Write(1);
            writer.Write(4800);
            writer.Write(1);
            writer.Write(positions.Length - 1);
            writer.Write((byte)0);
            writer.Write((byte)3);
            writer.Write("Jaw"u8);
            for (var index = 0; index < positions.Length - 1; index++)
            {
                writer.Write(positions[index]);
                writer.Write(positions[index + 1]);
                writer.Write(positions[index] == moving ? 1f : 0f);
            }
            output.Position = 0;
            return output;
        }

        var clock = new Clock(16_000, new Tick(1600));
        var map = new Audio2FaceMap("bubo-audio2face-map/v1", [new("skin", "Jaw", "jaw", 0)]);
        foreach (var (positions, moving) in new (long[], long)[]
        {
            ([-1, 799, 1599, 2399, 3199, 3999, 4799, 4800], -1),
            ([0, 800, 1600, 2400, 3200, 4000, 4800, 4801], 4800),
            ([0, 800, 1600, 2400, 3200, 4000, 4801, 4900], 4801)
        })
        {
            using var packet = Packet(positions, moving);
            try
            {
                _ = Audio2FaceTrack.Decode(packet, clock, 48_000, 4800, map);
                throw new Exception("Expected raw provider motion outside the approved half-open interval to be rejected.");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("measurable articulation", StringComparison.Ordinal))
            { check(true, "offline speech cannot count raw sample " + moving + " as measured even when it rounds into the master interval"); }
        }
        using var measured = Packet([-1, 799, 1599, 2399, 3199, 3999, 4799, 4800], 4799);
        var projected = Audio2FaceTrack.Decode(measured, clock, 48_000, 4800, map);
        check(projected.Track.Channels[0].Keys[^1] == new TrackKey(new Tick(1600), 1),
            "offline speech preserves a real in-range provider callback that rounds to the master endpoint");
    }

    internal static void VerifyOwnedCallbacks(byte[] packet, Audio2FaceMap map, Action<bool, string> check)
    {
        var substituted = packet.ToArray();
        BinaryPrimitives.WriteSingleLittleEndian(substituted.AsSpan(substituted.Length - sizeof(float)), .125f);
        using var source = new ReplacedAtSnapshotEnd(packet, substituted);
        var clock = new Clock(24_000, new Tick(2400));
        const string path = "attempt/result.bin";
        var projection = Audio2FaceSpeech.DecodeOwnedCallbacks(source, path, clock, 16_000, 1600, map, default);
        check(source.ToArray().AsSpan().SequenceEqual(substituted)
            && projection.Callbacks == new FileIdentity(path, Convert.ToHexStringLower(SHA256.HashData(packet)))
            && projection.Track.Channels.Single(channel => channel.Id == "jaw").Keys[^1].Value == .75,
            "Audio2Face binds the exact callback bytes used by decoding after the original stream changes");

        using var oversized = new MemoryStream();
        oversized.SetLength(Audio2FaceTrack.MaximumOutputBytes + 1);
        try
        {
            _ = Audio2FaceSpeech.DecodeOwnedCallbacks(oversized, path, clock, 16_000, 1600, map, default);
            throw new Exception("Expected Audio2Face callback snapshot byte ceiling.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("byte ceiling", StringComparison.Ordinal))
        { check(oversized.Position == 0, "Audio2Face rejects oversized callback snapshots before any body read"); }
    }

    sealed class ReplacedAtSnapshotEnd(byte[] original, byte[] substituted) : MemoryStream(original.ToArray())
    {
        public override int ReadByte()
        {
            var result = base.ReadByte();
            if (result == -1)
            {
                Position = 0;
                Write(substituted);
            }
            return result;
        }
    }

    static void VerifyOwnedWave(string root, Action<bool, string> check)
    {
        static byte[] Wave(float first)
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            writer.Write("RIFF"u8);
            writer.Write(44);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((ushort)3);
            writer.Write((ushort)1);
            writer.Write(16_000);
            writer.Write(64_000);
            writer.Write((ushort)4);
            writer.Write((ushort)32);
            writer.Write("data"u8);
            writer.Write(8);
            writer.Write(first);
            writer.Write(.25f);
            return buffer.ToArray();
        }

        var original = Wave(.5f);
        var replacement = Wave(-.75f);
        var digest = Convert.ToHexStringLower(SHA256.HashData(original));
        var file = Path.Combine(root, "audio.wav");
        File.WriteAllBytes(file, original);
        var authorized = true;
        var opens = 0;
        void Revalidate()
        {
            if (!authorized) throw new InvalidOperationException("Offline speech source grant was withdrawn.");
        }
        Stream Open()
        {
            opens++;
            return NativePerformanceDirectoryMover.OpenSingleLinkInput(file);
        }
        Revalidate();
        // Withdrawal can occur before the installation closure has finished verifying.
        authorized = false;
        try
        {
            _ = Audio2FaceSpeech.ReadAuthorizedWave(Open, digest, 0, 1, null, default, Revalidate);
            throw new Exception("Expected the revoked offline grant to prevent opening the WAV.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("grant was withdrawn", StringComparison.Ordinal))
        { check(opens == 0, "offline waveform preparation rechecks withdrawn rights before opening the original WAV"); }

        var rejectedPcm = Path.Combine(root, "revoked-speech.pcm");
        try
        {
            _ = Audio2FaceSpeech.WriteOwnedPcm(rejectedPcm, "revoked-speech.pcm", 16_000, [.5f], default, Revalidate);
            throw new Exception("Expected the revoked offline grant to prevent writing PCM.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("grant was withdrawn", StringComparison.Ordinal))
        { check(!File.Exists(rejectedPcm), "offline preparation does not create a private PCM packet after the exact grant is withdrawn"); }

        authorized = true;
        var allowed = Audio2FaceSpeech.ReadAuthorizedWave(Open, digest, 0, 1, null, default, Revalidate);
        check(opens == 1 && allowed.Samples.SequenceEqual([.5f]), "current offline authorization opens the exact physical WAV and decodes its authenticated bytes");
        var growingPath = Path.Combine(root, "growth-after-preflight.wav");
        File.WriteAllBytes(growingPath, original);
        using (var growing = new GrowingWaveDescriptor(growingPath))
        {
            var capped = false;
            try { _ = Audio2FaceSpeech.ReadAuthorizedWave(() => growing, digest, 0, 1, null, default, Revalidate, original.Length); }
            catch (InvalidOperationException error) when (error.Message.Contains("exact WAV size", StringComparison.Ordinal))
            { capped = true; }
            check(capped && growing.LengthChecks == 2 && growing.ReadAttempts == 0 && new FileInfo(growingPath).Length == original.Length + 1,
                "native WAV preparation applies its admitted ceiling to the snapshot after actual file growth");
        }
        using (var wave = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var completedReadChecks = 0;
            var result = Audio2FaceSpeech.DecodeOwnedWave(wave, digest, 0, 1, original.Length + sizeof(float), default,
                () =>
                {
                    if (wave.Position == wave.Length && ++completedReadChecks == 2)
                        File.WriteAllBytes(file, replacement);
                });
            check(result.Samples is [.5f] && File.ReadAllBytes(file).AsSpan().SequenceEqual(replacement),
                "Audio2Face decodes its verified WAV snapshot after an in-place source edit at the decode boundary");
        }

        using var substituted = new MemoryStream(replacement, writable: false);
        var checks = 0;
        try
        {
            _ = Audio2FaceSpeech.DecodeOwnedWave(substituted, digest, 0, 1, null, default, () => checks++);
            throw new Exception("Expected Audio2Face snapshot digest rejection.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("authorized identity", StringComparison.Ordinal))
        { check(checks == 2, "Audio2Face checks authority before its body and EOF reads and rejects a substituted WAV before entering its decoder"); }

        using var oversized = new MemoryStream(original, writable: false);
        try
        {
            _ = Audio2FaceSpeech.DecodeOwnedWave(oversized, digest, 0, 1, original.Length + sizeof(float) - 1, default);
            throw new Exception("Expected Audio2Face snapshot budget rejection.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("memory budget", StringComparison.Ordinal))
        { check(oversized.Position == 0, "WAV snapshot admission counts the complete encoded file plus live decoded samples before reading"); }

        File.WriteAllBytes(file, original);
        foreach (var buffered in new[] { false, true })
        foreach (var boundary in new[] { "short read", "before EOF" })
        foreach (var cancel in new[] { false, true })
        {
            using var token = new CancellationTokenSource();
            var current = true;
            using var physical = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
            using var observed = new ShortWaveRead(physical, total =>
            {
                if (boundary == "short read" ? total == ShortWaveRead.BlockSize : total == original.Length)
                {
                    if (cancel) token.Cancel();
                    else current = false;
                }
            });
            void Authority()
            {
                if (!current) throw new InvalidOperationException("Exact fixture authority withdrawn.");
            }
            var rejected = false;
            try
            {
                _ = buffered ? BufferedPerformanceTransport.DecodeWave(observed, 0, 1, DateTimeOffset.UtcNow.AddMinutes(5),
                    TimeProvider.System, token.Token, digest, Authority)
                    : Audio2FaceSpeech.DecodeOwnedWave(observed, digest, 0, 1, null, token.Token, Authority);
            }
            catch (InvalidOperationException error) when (!cancel && error.Message == "Exact fixture authority withdrawn.") { rejected = true; }
            catch (OperationCanceledException) when (cancel && token.IsCancellationRequested) { rejected = true; }
            var expectedBytes = boundary == "short read" ? ShortWaveRead.BlockSize : original.Length;
            check(rejected && observed.BodyBytes == expectedBytes && observed.EndChecks == 0,
                $"{(buffered ? "Prepared" : "Offline")} authenticated WAV stops at {boundary} after {(cancel ? "cancellation" : "withdrawal")}");
        }
    }

    sealed class ShortWaveRead(FileStream physical, Action<long> afterRead) : Stream
    {
        internal const int BlockSize = 17;
        internal long BodyBytes { get; private set; }
        internal int EndChecks { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => physical.Length;
        public override long Position { get => physical.Position; set => physical.Position = value; }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => physical.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var count = physical.Read(buffer[..Math.Min(buffer.Length, BlockSize)]);
            BodyBytes += count;
            afterRead(BodyBytes);
            return count;
        }

        public override int ReadByte()
        {
            EndChecks++;
            return physical.ReadByte();
        }
    }

    static async Task VerifyWindowsSharing(string root, Action<bool, string> check)
    {
        var attempt = Directory.CreateDirectory(Path.Combine(root, "publication-sharing"));
        var packets = Path.Combine(attempt.FullName, "packets");
        var capture = new Audio2FacePacketCapture(packets);
        Directory.CreateDirectory(packets);
        var packet = Path.Combine(packets, "open.bin");
        Task<byte[]?> read;
        using (var publication = new FileStream(packet + ".pending", FileMode.CreateNew, FileAccess.Write,
                   FileShare.Read | FileShare.Delete))
        {
            publication.WriteByte(7);
            publication.Flush();
            File.Move(packet + ".pending", packet);
            using var stop = new CancellationTokenSource();
            var canceled = capture.Read(Audio2FacePacketKind.Open, 0, stop.Token);
            check(!canceled.IsCompleted, "a visible packet with a live writer waits for compatible Windows sharing");
            stop.Cancel();
            try { await canceled; throw new Exception("Packet sharing wait ignored cancellation."); }
            catch (OperationCanceledException error) when (error.CancellationToken == stop.Token)
            { check(true, "a canceled Windows sharing wait preserves the caller's cancellation"); }
            try
            {
                await capture.Read(Audio2FacePacketKind.Open, 0, default);
                throw new Exception("A persistent packet sharing conflict was accepted.");
            }
            catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 32 })
            { check(true, "a persistent packet sharing conflict returns the original Windows error"); }
            read = capture.Read(Audio2FacePacketKind.Open, 0, default);
            check(!read.IsCompleted, "the conflicting publication handle is still held before the successful retry");
        }
        check(await read is [7], "the held-directory retry reads the original packet after the writer closes");
        File.WriteAllBytes(Path.Combine(packets, FirstFrame), [2]);
        File.WriteAllBytes(Path.Combine(packets, "complete.bin"), [3]);
        await capture.Read(Audio2FacePacketKind.Frames, 0, default);
        await capture.VerifyClosed(1, default);
        check(await capture.Read(Audio2FacePacketKind.Complete, 0, default) is [3],
            "the retried packet participates in the complete retired inventory and digest checks");
    }

    static async Task<(Audio2FacePacketCapture Capture, string Packets)> Capture(string root, string session, Action<bool, string> check)
    {
        var attempt = Directory.CreateDirectory(Path.Combine(root, session));
        var packets = Path.Combine(attempt.FullName, "packets");
        var capture = new Audio2FacePacketCapture(packets);
        check(await capture.Read(Audio2FacePacketKind.Open, 0, default) is null, "a fresh Audio2Face attempt waits for its packet directory");
        Directory.CreateDirectory(packets);
        File.WriteAllBytes(Path.Combine(packets, "open.bin"), [1]);
        File.WriteAllBytes(Path.Combine(packets, FirstFrame), [2]);
        File.WriteAllBytes(Path.Combine(packets, SecondFrame), [3]);
        File.WriteAllBytes(Path.Combine(packets, "complete.bin"), [4]);
        foreach (var (kind, index, expected) in new[] { (Audio2FacePacketKind.Open, 0, 1),
            (Audio2FacePacketKind.Frames, 0, 2), (Audio2FacePacketKind.Frames, 1, 3) })
            check((await capture.Read(kind, index, default)) is { Length: 1 } packet && packet[0] == expected,
                "the owned Audio2Face packet directory publishes its expected packet by name");
        return (capture, packets);
    }

    static async Task Reject(Func<Task> action, string message, Action<bool, string> check)
    {
        try { await action(); }
        catch (Exception error) when ((error is InvalidOperationException or IOException) && error.Message.Contains(message, StringComparison.Ordinal))
        {
            check(true, "Audio2Face refuses an invalid retired packet set: " + message);
            return;
        }
        throw new InvalidOperationException("Expected Audio2Face packet rejection: " + message);
    }
}
