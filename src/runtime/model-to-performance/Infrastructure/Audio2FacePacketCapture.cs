using System.Security.Cryptography;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using static Bubo.Performance.Infrastructure.NativePerformanceDirectoryMover;

namespace Bubo.Performance.Infrastructure;

/// <summary>Captures one worker's atomically published packets in the original attempt directory.</summary>
internal sealed class Audio2FacePacketCapture
{
    // The protocol publishes at most one batch per callback and permits up to 24,004 callbacks.
    const int MaximumFrameBatches = 24_004;
    const string OpenName = "open.bin", CompleteName = "complete.bin";
    readonly string directory;
    readonly PerformanceDirectoryIdentity attempt;
    readonly Dictionary<string, byte[]> captured = new(StringComparer.Ordinal);
    PerformanceDirectoryIdentity? owner;
    byte[]? verifiedComplete;

    public Audio2FacePacketCapture(string directory)
    {
        this.directory = directory;
        attempt = Inspect(Path.GetDirectoryName(directory)!);
        using var existing = PhysicalPacketDirectory.TryOpen(directory, attempt, null);
        if (existing is not null) throw new IOException("The Audio2Face packet directory must be fresh.");
    }

    public async Task<byte[]?> Read(Audio2FacePacketKind kind, int sequence, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (kind == Audio2FacePacketKind.Complete && sequence == 0)
            return verifiedComplete ?? throw new InvalidOperationException("The Audio2Face completion packet needs final inventory verification.");
        if (kind == Audio2FacePacketKind.Frames && sequence == MaximumFrameBatches) return null;
        var (name, maximum) = kind switch
        {
            Audio2FacePacketKind.Open when sequence == 0 => (OpenName, Audio2FaceStreamDecoder.MaximumOpenBytes),
            Audio2FacePacketKind.Frames when sequence is >= 0 and < MaximumFrameBatches =>
                (FrameName(sequence), Audio2FaceStreamDecoder.MaximumBatchBytes),
            _ => throw new InvalidOperationException("The requested Audio2Face packet is outside the owned result stream.")
        };
        using var held = OpenDirectory();
        if (held is null) return null;
        var packet = await ReadPacket(held, name, maximum, cancellation);
        held.VerifyCurrent();
        if (packet is null) return null;
        var digest = SHA256.HashData(packet);
        if (!captured.TryAdd(name, digest) && !digest.AsSpan().SequenceEqual(captured[name]))
            throw new IOException("An Audio2Face packet changed after it was captured.");
        return packet;
    }

    public async Task VerifyClosed(int count, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        verifiedComplete = null;
        if (count is < 1 or > MaximumFrameBatches || captured.Count != count + 1 || !captured.ContainsKey(OpenName))
            throw new InvalidOperationException("The Audio2Face packet count differs from the captured stream.");
        for (var sequence = 0; sequence < count; sequence++)
            if (!captured.ContainsKey(FrameName(sequence)))
                throw new InvalidOperationException("The captured Audio2Face packet sequence has a gap.");

        using var held = OpenDirectory() ?? throw new IOException("The retired Audio2Face packet directory is missing.");
        VerifyNames(held, cancellation);
        foreach (var (name, digest) in captured)
        {
            cancellation.ThrowIfCancellationRequested();
            var maximum = name == OpenName ? Audio2FaceStreamDecoder.MaximumOpenBytes : Audio2FaceStreamDecoder.MaximumBatchBytes;
            var packet = await ReadPacket(held, name, maximum, cancellation);
            if (packet is null || !SHA256.HashData(packet).AsSpan().SequenceEqual(digest))
                throw new IOException("A retired Audio2Face packet differs from the captured stream.");
        }
        var completion = await ReadPacket(held, CompleteName, Audio2FaceStreamDecoder.MaximumCompletionBytes, cancellation)
            ?? throw new InvalidOperationException("The Audio2Face worker exited without completing its stream.");
        VerifyNames(held, cancellation);
        held.VerifyCurrent();
        verifiedComplete = completion;
    }

    public void VerifyStopped(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var held = OpenDirectory() ?? throw new IOException("The stopped Audio2Face packet directory is missing.");
        foreach (var name in held.Names())
        {
            cancellation.ThrowIfCancellationRequested();
            if (name.Equals(CompleteName, StringComparison.OrdinalIgnoreCase)
                || name.Equals(CompleteName + ".pending", StringComparison.OrdinalIgnoreCase))
                throw new IOException("A completed Audio2Face callback stream contradicts cooperative stop.");
        }
        held.VerifyCurrent();
    }

    void VerifyNames(PhysicalPacketDirectory held, CancellationToken cancellation)
    {
        var expected = new HashSet<string>(captured.Keys, StringComparer.Ordinal) { CompleteName };
        foreach (var name in held.Names())
        {
            cancellation.ThrowIfCancellationRequested();
            if (!expected.Remove(name)) throw new IOException("The retired Audio2Face packet directory has an unexpected entry: " + name);
        }
        if (expected.Count != 0) throw new IOException("The retired Audio2Face packet directory is incomplete.");
    }

    PhysicalPacketDirectory? OpenDirectory()
    {
        var held = PhysicalPacketDirectory.TryOpen(directory, attempt, owner);
        if (held is not null) owner ??= held.Identity;
        return held;
    }

    static string FrameName(int sequence) => FormattableString.Invariant($"frames-{sequence:D8}.bin");

    static async Task<byte[]?> ReadPacket(PhysicalPacketDirectory directory, string name, int maximum,
        CancellationToken cancellation)
    {
        using var stream = await directory.TryOpenRead(name, cancellation);
        if (stream is null) return null;
        var size = stream.Length;
        if (size is < 1 || size > maximum) throw new InvalidOperationException("An Audio2Face stream packet exceeds its byte bound.");
        var packet = new byte[(int)size];
        await stream.ReadExactlyAsync(packet, cancellation);
        if (stream.Length != size) throw new IOException("The owned Audio2Face packet changed during capture.");
        return packet;
    }
}
