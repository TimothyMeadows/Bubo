using System.Threading.Channels;
using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

/// <summary>Connects one owned regression worker to the bounded playback port.</summary>
internal sealed class Audio2FacePacketSource : IIncrementalFaceSource
{
    readonly Audio2FaceLiveWorker worker;
    readonly CancellationTokenSource retirement;
    readonly Channel<InferredFaceUpdate> updates;
    int offered;

    public Audio2FacePacketSource(Audio2FaceLiveWorker worker, SpeechNativeInput input, string[] channels,
        float[] neutral, int capacity, CancellationTokenSource retirement)
    {
        this.worker = worker;
        this.retirement = retirement;
        updates = Channel.CreateBounded<InferredFaceUpdate>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
        });
        Completion = ReadPackets(input, channels, neutral, retirement.Token);
    }

    public Task Completion { get; }

    public bool TryOffer(ReadOnlyMemory<float> pcm)
    {
        if (retirement.IsCancellationRequested) return false;
        // The owned worker already receives this exact completed take through the pinned
        // PCM packet. This cursor limits which part the game has submitted for playback.
        if (pcm.IsEmpty || pcm.Length > worker.PlayableAudio.Samples.Length - offered
            || !pcm.Span.SequenceEqual(worker.PlayableAudio.Samples.AsSpan(offered, pcm.Length)))
            throw new InvalidOperationException("Incremental playback must offer exact samples from the admitted take.");
        offered += pcm.Length;
        return true;
    }

    public bool TryCompleteInput() => !retirement.IsCancellationRequested && offered == worker.PlayableAudio.Samples.Length;

    public bool TryRead(out InferredFaceUpdate update)
    {
        update = default;
        if (retirement.IsCancellationRequested) return false;
        if (Completion.IsFaulted) throw new IOException("The owned Audio2Face stream failed.", Completion.Exception);
        return updates.Reader.TryRead(out update);
    }

    public void Dispose() => retirement.Cancel();

    async Task ReadPackets(SpeechNativeInput input, string[] channels, float[] neutral, CancellationToken cancellation)
    {
        try
        {
            using var header = new MemoryStream(await ReadOpen(cancellation), writable: false);
            var decoder = Audio2FaceStreamDecoder.Open(header, input.Clock, input.Installation.SamplingRate,
                worker.ProviderSampleCount, input.Mapping);
            if (!decoder.Channels.SequenceEqual(channels, StringComparer.Ordinal) || !decoder.Neutral.Span.SequenceEqual(neutral))
                throw new InvalidOperationException("The worker did not supply every approved live speech channel with its mapped neutral value.");

            var sawExit = false;
            for (var sequence = 0; !decoder.IsComplete;)
            {
                cancellation.ThrowIfCancellationRequested();
                var next = await worker.ReadPacket(Audio2FacePacketKind.Frames, sequence, cancellation);
                if (next is not null)
                {
                    using var packet = new MemoryStream(next, writable: false);
                    var batch = decoder.ReadBatch(packet, cancellation);
                    if (sequence == 0 && decoder.FirstCallback is not <= 0)
                        throw new InvalidOperationException("The Audio2Face worker did not prove coverage from provider sample zero.");
                    sequence++;
                    if (batch.Frames.Count == 0)
                        await updates.Writer.WriteAsync(new(batch.AcceptedAtMaster), cancellation);
                    foreach (var frame in batch.Frames)
                        await updates.Writer.WriteAsync(new(batch.AcceptedAtMaster, ToFrame(frame)), cancellation);
                    continue;
                }

                if (sawExit)
                {
                    await worker.VerifyClosedPackets(sequence, cancellation);
                    var end = await worker.ReadPacket(Audio2FacePacketKind.Complete, 0, cancellation)
                        ?? throw new InvalidOperationException("The Audio2Face worker exited without completing its stream.");
                    using var completion = new MemoryStream(end, writable: false);
                    var completed = decoder.Complete(completion);
                    // Clock conversion can round a short provider interval up to the endpoint.
                    if (completed.FinalCallbackEnd < completed.InputSampleCount
                        || completed.CoveredMasterEnd != input.Clock.Length)
                        throw new InvalidOperationException("The Audio2Face worker did not prove coverage to the approved playable endpoint.");
                    var terminal = completed.TerminalFrame is { } frame ? ToFrame(frame) : null;
                    await updates.Writer.WriteAsync(new(input.Clock.Length, terminal, completed.CoveredMasterEnd), cancellation);
                    continue;
                }

                // Observe the owned process before concluding that an absent packet
                // is terminal, then poll the directory once more after its last rename.
                if (worker.Completion.IsCompleted)
                {
                    await worker.Completion;
                    sawExit = true;
                }
                else await Task.Delay(10, cancellation);
            }
        }
        finally { updates.Writer.TryComplete(); }
    }

    async Task<byte[]> ReadOpen(CancellationToken cancellation)
    {
        var sawExit = false;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var header = await worker.ReadPacket(Audio2FacePacketKind.Open, 0, cancellation);
            if (header is not null) return header;
            if (sawExit) throw new InvalidOperationException("The Audio2Face worker exited before publishing its stream layout.");
            if (worker.Completion.IsCompleted)
            {
                await worker.Completion;
                sawExit = true;
            }
            else await Task.Delay(10, cancellation);
        }
    }

    static BufferedFaceFrame ToFrame(Audio2FaceStreamFrame frame) => new(frame.Tick, frame.Values.ToArray());
}
