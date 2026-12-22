using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed partial class PerformanceService
{
    async Task<object> StreamBuffered(BufferedStreamRequest selection, FileIdentity request, string requestId, CancellationToken cancellation)
    {
        if (!selection.OptIn)
            throw new InvalidOperationException("The buffered stream operation requires explicit opt-in.");
        BufferedPerformancePipe.ValidateEndpoint(selection.Endpoint);
        if (selection.Profile == Audio2FaceRegressionBackend)
        {
            PerformanceAudioContext.RequireLocalSpeechContext(context);
            return await StreamInferredSpeech(selection, request, requestId, cancellation);
        }
        if (selection.Profile is not null)
            throw new InvalidOperationException("Select a declared local performance stream profile.");
        var open = Registered<BufferedPerformanceOpen>(selection.Open, "input", 65_536, cancellation: cancellation);
        if (open.SchemaVersion != "bubo-buffered-live-open/v1" || !open.OptIn)
            throw new InvalidOperationException("The registered buffered request must opt into this prepared take.");
        PerformanceAudioContext.RequireWaveReference(context, open.Wav,
            "The selected buffered WAV differs from its registered input identity.");
        cancellation.ThrowIfCancellationRequested();
        var folder = context.StateRoot + "/buffered-live/" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(workspace.ResolveWrite(folder));
        var started = PerformanceJson.Write(workspace, folder + "/started.json", new
        {
            schemaVersion = "bubo-buffered-live-attempt/v1", request, selection.Open, open.Ticket,
            hostContextSha256 = context.ContextSha256, runtimeBuildSha256 = buildSha256, startedAt = DateTimeOffset.UtcNow
        });
        BufferedPerformanceProgress progress = new(new Tick(0), new Tick(0), new Tick(0));
        BufferedPipeOutcome outcome;
        try
        {
            outcome = await BufferedPerformancePipe.ServeOnce(workspace, selection.Endpoint, null,
                cancellation, selection.Open, counters => progress = counters);
        }
        catch (Exception error)
        {
            var terminal = error is OperationCanceledException ? "interrupted" : "failed";
            WriteOutcome(folder, started, new BufferedPipeOutcome(terminal, open.Ticket, progress));
            throw;
        }
        outcome = outcome with { Ticket = open.Ticket, Progress = progress };
        var evidence = WriteOutcome(folder, started, outcome);
        return new { stage = "buffered-session-ended", profile = "prepared-mono-pcm", outcome.Terminal, outcome.Ticket,
            outcome.Progress, evidence };
    }

    FileIdentity WriteOutcome(string folder, FileIdentity started, BufferedPipeOutcome outcome) =>
        PerformanceJson.Write(workspace, folder + "/outcome.json", new
        {
            schemaVersion = "bubo-buffered-live-outcome/v1", started, terminal = outcome.Terminal, outcome, finishedAt = DateTimeOffset.UtcNow
        });
}
