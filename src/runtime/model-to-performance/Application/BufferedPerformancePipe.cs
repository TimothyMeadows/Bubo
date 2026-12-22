using System.Buffers;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

public sealed record BufferedPipeOutcome(string Terminal, BufferedPerformanceTicket? Ticket,
    BufferedPerformanceProgress? Progress);

internal interface ILocalPerformanceTransport : IDisposable
{
    BufferedPerformanceInfo Info { get; }
    BufferedAudioAck PushAudio(BufferedPerformanceTicket active, long sequence, Tick start, int count);
    int ReadForPlayback(BufferedPerformanceTicket active, Span<float> target);
    LivePoseResult Present(BufferedPerformanceTicket active, Tick played, Span<float> pose);
    Tick Flush(BufferedPerformanceTicket active);
    bool Cancel(BufferedPerformanceTicket active);
    bool Close(BufferedPerformanceTicket active);
    BufferedPerformanceProgress Progress();
}

internal delegate ILocalPerformanceTransport OpenLocalPerformanceTransport(
    Workspace workspace, FileIdentity request, TimeProvider? time, CancellationToken cancellation);

/// <summary>One opt-in line over a current-user-only, local, bounded named pipe.</summary>
public static class BufferedPerformancePipe
{
    public const string EndpointPrefix = "bubo-face-";
    const string RequestSchema = "bubo-buffered-live-command/v1";
    const string ResponseSchema = "bubo-buffered-live-response/v1";
    const int MaximumCommandBytes = 8192;
    const int MaximumReplyBytes = 98_304;
    const int MaximumWireFrames = 4096;
    const long MaximumPortableGeneration = 9_007_199_254_740_991;
    static readonly byte[] Newline = [(byte)'\n'];

    sealed record Command(string SchemaVersion, string Operation, FileIdentity? Request = null,
        BufferedPerformanceTicket? Ticket = null, long? Sequence = null, Tick? Position = null, int? Frames = null);

    sealed record Reply(string SchemaVersion, string Operation, string Status, object? Data = null, string? Error = null);

    public static string CreateEndpoint() => EndpointPrefix + Guid.NewGuid().ToString("N");

    public static Task<BufferedPipeOutcome> ServeOnce(Workspace workspace, string endpoint,
        TimeProvider? time = null, CancellationToken cancellation = default, FileIdentity? expectedOpen = null) =>
        ServeOnce(workspace, endpoint, time, cancellation, expectedOpen, null);

    internal static async Task<BufferedPipeOutcome> ServeOnce(Workspace workspace, string endpoint,
        TimeProvider? time, CancellationToken cancellation, FileIdentity? expectedOpen,
        Action<BufferedPerformanceProgress>? retainProgress, OpenLocalPerformanceTransport? openTransport = null,
        Action? verifyAuthority = null, Action<string>? verifyTerminal = null)
    {
        ValidateEndpoint(endpoint);
        CheckTransportSelection(expectedOpen, openTransport);
        var context = workspace.HostContext ?? throw new InvalidOperationException("The local port requires protected host admission.");
        if (context.InspectionOnly || context.MediaOnly)
            throw new InvalidOperationException("The local port requires full art host context.");
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        overall.CancelAfter(TimeSpan.FromSeconds(Math.Min(context.TimeoutSeconds, TimeSpan.FromMinutes(15).TotalSeconds)));
        await using var pipe = OperatingSystem.IsWindows()
            ? WindowsBufferedPipe.Create(endpoint)
            : new NamedPipeServerStream(endpoint, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);
        await pipe.WaitForConnectionAsync(overall.Token);
        return await ServeConnected(workspace, pipe, time, overall.Token, expectedOpen, retainProgress, openTransport,
            verifyAuthority, verifyTerminal);
    }

    internal static async Task<BufferedPipeOutcome> ServeConnected(Workspace workspace, Stream pipe, TimeProvider? time,
        CancellationToken overall, FileIdentity? expectedOpen, Action<BufferedPerformanceProgress>? retainProgress,
        OpenLocalPerformanceTransport? openTransport = null, Action? verifyAuthority = null, Action<string>? verifyTerminal = null)
    {
        CheckTransportSelection(expectedOpen, openTransport);
        var input = new CommandReader();
        var packet = await input.Read(pipe, overall);
        if (packet is null) return new BufferedPipeOutcome("disconnected", null, null);
        var open = DecodeCommand(packet, opening: true).Request!;
        if (expectedOpen is not null && open != expectedOpen)
            throw new InvalidOperationException("The first local command must select the exact protected buffered open request.");
        using var transport = openTransport is null
            ? new PreparedTransport(BufferedPerformanceTransport.Open(workspace, open, time, overall))
            : openTransport(workspace, open, time, overall);
        return await RunSession(pipe, input, transport, overall, retainProgress, verifyAuthority, verifyTerminal);
    }

    static void CheckTransportSelection(FileIdentity? expectedOpen, OpenLocalPerformanceTransport? openTransport)
    {
        if (openTransport is not null && expectedOpen is null)
            throw new InvalidOperationException("A selected local transport requires an exact protected open request.");
    }

    static async Task<BufferedPipeOutcome> RunSession(Stream pipe, CommandReader input, ILocalPerformanceTransport transport,
        CancellationToken overall, Action<BufferedPerformanceProgress>? retainProgress, Action? verifyAuthority, Action<string>? verifyTerminal)
    {
        long delivered = 0;
        BufferedPerformanceProgress Progress() => transport.Progress() with { HandedToPlayback = new Tick(delivered) };

        try
        {
            if (transport.Info.Ticket.Generation > MaximumPortableGeneration)
                throw new InvalidOperationException("The buffered pipe actor generation exceeds its portable integer range.");
            using var session = CancellationTokenSource.CreateLinkedTokenSource(overall);
            session.CancelAfter(transport.Info.Lifetime);
            var token = session.Token;
            var maximumBlock = Math.Min(MaximumWireFrames, transport.Info.MaximumBlock);
            verifyAuthority?.Invoke();
            await Send(pipe, new Reply(ResponseSchema, "open", "accepted", new { transport.Info, maximumWireFrames = maximumBlock }), token);

            while (await input.Read(pipe, token) is { } packet)
            {
                var command = DecodeCommand(packet);
                if (command.Ticket == transport.Info.Ticket && command.Operation != "cancel") verifyAuthority?.Invoke();
                Reply result;
                int audioFrames;
                try { result = Execute(transport, command, maximumBlock, out audioFrames); }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException)
                {
                    audioFrames = 0;
                    result = new Reply(ResponseSchema, command.Operation, "rejected", Error: "invalid-command-or-state");
                }
                if (audioFrames != 0 || result is { Operation: "close" or "present", Status: "accepted" })
                    verifyAuthority?.Invoke();
                var terminal = result is { Operation: "cancel" or "close", Status: "accepted" };
                if (terminal) verifyTerminal?.Invoke(result.Operation);
                await Send(pipe, result, token);
                delivered += audioFrames;
                if (terminal)
                    return new BufferedPipeOutcome(result.Operation == "close" ? "closed" : "canceled",
                        transport.Info.Ticket, Progress());
            }
            return new BufferedPipeOutcome("disconnected", transport.Info.Ticket, Progress());
        }
        finally { retainProgress?.Invoke(Progress()); }
    }

    static Command DecodeCommand(byte[] packet, bool opening = false)
    {
        var command = PerformanceJson.Decode<Command>(packet, fields =>
        {
            if (fields.ValueKind != JsonValueKind.Object
                || fields.EnumerateObject().Any(field => field.Value.ValueKind == JsonValueKind.Null))
                throw new JsonException("Buffered pipe commands require an object with no explicitly null fields.");
        });
        if (command.SchemaVersion != RequestSchema)
            throw new JsonException("Invalid buffered pipe command schema.");
        if (opening)
        {
            if (command is not { Operation: "open", Request: not null, Ticket: null, Sequence: null, Position: null, Frames: null })
                throw new JsonException("The first buffered pipe command must contain only the exact open request.");
            PerformanceJson.ValidateIdentity(command.Request);
            return command;
        }

        if (command.Request is not null || command.Ticket is not { } ticket
            || ticket.Session == Guid.Empty || ticket.Generation is < 1 or > MaximumPortableGeneration)
            throw new JsonException("Invalid buffered session command identity.");
        var correctFields = command.Operation switch
        {
            "push-audio" => command is { Sequence: >= 0, Position: { Value: >= 0 }, Frames: > 0 and <= MaximumWireFrames },
            "read-audio" => command is { Sequence: null, Position: null, Frames: > 0 and <= MaximumWireFrames },
            "present" => command is { Sequence: null, Position: { Value: >= 0 }, Frames: null },
            "flush" or "cancel" or "close" => command is { Sequence: null, Position: null, Frames: null },
            _ => false
        };
        if (!correctFields) throw new JsonException("Buffered pipe command has an unknown operation or missing, out-of-range or inapplicable fields.");
        return command;
    }

    internal static void ValidateEndpoint(string endpoint)
    {
        if (endpoint is null || !endpoint.StartsWith(EndpointPrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(endpoint[EndpointPrefix.Length..], "N", out var id) || id == Guid.Empty)
            throw new InvalidOperationException("Use a fresh local buffered performance endpoint.");
        if (OperatingSystem.IsLinux() && UnixSocketPathBytes(Path.GetTempPath(), endpoint) > 107)
            throw new InvalidOperationException("Select a shorter owned temporary directory for the local Linux pipe.");
    }

    static int UnixSocketPathBytes(string temporaryRoot, string endpoint) =>
        Encoding.UTF8.GetByteCount(Path.Combine(temporaryRoot, "CoreFxPipe_" + endpoint));

    static Reply Execute(ILocalPerformanceTransport transport, Command command, int maximumBlock, out int audioFrames)
    {
        audioFrames = 0;
        var ticket = command.Ticket!;
        if (ticket != transport.Info.Ticket)
            return new Reply(ResponseSchema, command.Operation, "stale", new { ticket });
        if (command.Frames > maximumBlock)
            throw new InvalidOperationException("The command exceeds this session's negotiated audio block.");
        object result;
        string status = "accepted";
        switch (command.Operation)
        {
            case "push-audio":
                var ack = transport.PushAudio(ticket, command.Sequence!.Value, command.Position!.Value, command.Frames!.Value);
                result = ack;
                status = ack.Status switch
                {
                    LiveInputResult.Accepted => "accepted",
                    LiveInputResult.Backpressure => "backpressure",
                    _ => "stale"
                };
                break;
            case "read-audio":
                var samples = new float[command.Frames!.Value];
                audioFrames = transport.ReadForPlayback(ticket, samples);
                result = new { ticket, frames = audioFrames, samples = samples[..audioFrames] };
                break;
            case "present":
                var face = new float[transport.Info.Channels.Count];
                var presentation = transport.Present(ticket, command.Position!.Value, face);
                result = new { ticket, pose = presentation.ToString(), values = face };
                if (presentation == LivePoseResult.Stale) status = "stale";
                break;
            case "flush":
                var end = transport.Flush(ticket);
                result = new { ticket, end };
                if (end.Value == 0) status = "stale";
                break;
            case "cancel" or "close":
                if (!(command.Operation == "cancel" ? transport.Cancel(ticket) : transport.Close(ticket))) status = "stale";
                result = new { ticket };
                break;
            default:
                throw new NotSupportedException("A validated buffered operation has no handler.");
        }
        return new Reply(ResponseSchema, command.Operation, status, result);
    }

    sealed class PreparedTransport(BufferedPerformanceTransport transport) : ILocalPerformanceTransport
    {
        public BufferedPerformanceInfo Info => transport.Info;
        public BufferedAudioAck PushAudio(BufferedPerformanceTicket active, long sequence, Tick start, int count) =>
            transport.PushAudio(active, sequence, start, count);
        public int ReadForPlayback(BufferedPerformanceTicket active, Span<float> target) =>
            transport.ReadForPlayback(active, target);
        public LivePoseResult Present(BufferedPerformanceTicket active, Tick played, Span<float> pose) =>
            transport.Present(active, played, pose);
        public Tick Flush(BufferedPerformanceTicket active) => transport.Flush(active);
        public bool Cancel(BufferedPerformanceTicket active) => transport.Cancel(active);
        public bool Close(BufferedPerformanceTicket active) => transport.Close(active);
        public BufferedPerformanceProgress Progress() => transport.Progress();
        public void Dispose() => transport.Dispose();
    }

    static async Task Send(Stream pipe, Reply reply, CancellationToken token)
    {
        var bytes = PerformanceJson.Encode(reply, indented: false);
        if (bytes.Length > MaximumReplyBytes)
            throw new InvalidOperationException("The prepared local response exceeded its bound.");
        await pipe.WriteAsync(bytes, token);
        await pipe.WriteAsync(Newline, token);
        await pipe.FlushAsync(token);
    }

    sealed class CommandReader
    {
        readonly byte[] buffer = new byte[4096];
        int next, available;

        internal async Task<byte[]?> Read(Stream pipe, CancellationToken token)
        {
            var line = new ArrayBufferWriter<byte>();
            while (true)
            {
                if (next == available)
                {
                    next = 0;
                    available = await pipe.ReadAsync(buffer, token);
                    if (available == 0)
                        return line.WrittenCount == 0 ? null : throw new JsonException("The buffered command was truncated.");
                }
                var newline = Array.IndexOf(buffer, (byte)'\n', next, available - next);
                var end = newline < 0 ? available : newline;
                var bytes = end - next;
                if (line.WrittenCount + bytes > MaximumCommandBytes)
                    throw new JsonException("The buffered command exceeded its byte bound.");
                line.Write(buffer.AsSpan(next, bytes));
                next = newline < 0 ? end : end + 1;
                if (newline >= 0) return line.WrittenMemory.ToArray();
            }
        }
    }
}
