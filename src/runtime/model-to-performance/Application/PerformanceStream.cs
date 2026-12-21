using System.Text.Json;
using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed partial class PerformanceService
{
    async Task<object> StreamBuffered(BufferedStreamRequest selection, FileIdentity request, CancellationToken cancellation)
    {
        if (!selection.OptIn)
            throw new InvalidOperationException("The buffered stream operation requires explicit opt-in.");
        BufferedPerformancePipe.ValidateEndpoint(selection.Endpoint);
        var open = Registered<BufferedPerformanceOpen>(selection.Open, "input", 65_536);
        if (open.SchemaVersion != "bubo-buffered-live-open/v1" || !open.OptIn)
            throw new InvalidOperationException("The registered buffered request must opt into this prepared take.");
        cancellation.ThrowIfCancellationRequested();
        var folder = context.StateRoot + "/buffered-live/" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(workspace.ResolveWrite(folder));
        var started = PerformanceJson.Write(workspace, folder + "/started.json", new
        {
            schemaVersion = "bubo-buffered-live-attempt/v1", request, selection.Open, open.Ticket,
            hostContextSha256 = context.ContextSha256, runtimeBuildSha256 = buildSha256, startedAt = DateTimeOffset.UtcNow
        });
        BufferedPipeOutcome outcome;
        try
        {
            outcome = await BufferedPerformancePipe.ServeOnce(workspace, selection.Endpoint,
                cancellation: cancellation, expectedOpen: selection.Open);
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or JsonException or OperationCanceledException)
        {
            WriteOutcome(folder, started, error is OperationCanceledException ? "interrupted" : "failed", null);
            throw;
        }
        var evidence = WriteOutcome(folder, started, outcome.Terminal, outcome);
        return new { stage = "buffered-session-ended", profile = "prepared-mono-pcm", outcome.Terminal, outcome.Ticket,
            outcome.Progress, evidence };
    }

    FileIdentity WriteOutcome(string folder, FileIdentity started, string terminal, BufferedPipeOutcome? outcome) =>
        PerformanceJson.Write(workspace, folder + "/outcome.json", new
        {
            schemaVersion = "bubo-buffered-live-outcome/v1", started, terminal, outcome, finishedAt = DateTimeOffset.UtcNow
        });
}
