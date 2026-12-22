using Bubo.Performance.Domain;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

namespace Bubo.Performance.Application;

/// <summary>Applies exact audio operation limits before generic host reference validation.</summary>
public static class PerformanceAudioContext
{
    const int MetadataMaximum = 65_536;
    const int FaceMaximum = 16 * 1024 * 1024;

    public static HostExecutionContext Load(string root, string path, string operation, string requestPath,
        Func<string, Stream> openWave, CancellationToken cancellation)
        => Load(root, path, operation, requestPath, openWave, File.OpenRead, cancellation);

    internal static HostExecutionContext Load(string root, string path, string operation, string requestPath,
        Func<string, Stream> openWave, Func<string, Stream> openMetadata, CancellationToken cancellation)
    {
        var audio = new HostExecutionContext.ReferenceVerification(PcmWave.MaximumBytes,
            file => IsWavePath(file) ? openWave(file) : openMetadata(file), IsPrivateWave);
        return HostExecutionContext.Load(root, path, audio, cancellation, context =>
        {
            var workspace = new Workspace(context.Root, context);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var registry = context.References.ToDictionary(reference => reference.Path, comparer);
            var bounds = new Dictionary<Bubo.Host.HostFileReference, long>();
            void Bound(FileIdentity identity, string kind, long maximumBytes)
            {
                PerformanceJson.ValidateIdentity(identity);
                RequireMetadataPath(identity.Path);
                if (!registry.TryGetValue(identity.Path, out var reference) || reference.Kind != kind || reference.Sha256 != identity.Sha256)
                    throw new InvalidOperationException("A matching registered performance metadata identity is required.");
                bounds[reference] = Math.Min(maximumBytes, bounds.GetValueOrDefault(reference, long.MaxValue));
            }

            RequireMetadataPath(requestPath);
            var sha = context.HashReference(requestPath, "input", cancellation, MetadataMaximum);
            var requestRef = new FileIdentity(requestPath, sha);
            Bound(requestRef, "input", MetadataMaximum);
            var request = PerformanceJson.Load<PerformanceRequest>(workspace, requestRef, MetadataMaximum,
                PerformanceRequests.ValidateShape, cancellation).Value;
            PerformanceRequests.Validate(request, operation);
            if (request.Stream is { } stream)
            {
                Bound(stream.Open, "input", MetadataMaximum);
                context.VerifyBoundedReference(stream.Open.Path, "input", stream.Open.Sha256, MetadataMaximum, cancellation);
                if (stream.Profile is null)
                {
                    var open = PerformanceJson.Load<BufferedPerformanceOpen>(workspace, stream.Open, MetadataMaximum,
                        cancellation: cancellation).Value;
                    Bound(open.Admission, "rights", MetadataMaximum);
                    Bound(open.Face, "input", FaceMaximum);
                }
                else if (stream.Profile == PerformanceService.Audio2FaceRegressionBackend)
                {
                    var open = PerformanceJson.Load<Audio2FaceLiveOpen>(workspace, stream.Open, MetadataMaximum,
                        cancellation: cancellation).Value;
                    Bound(open.Admission, "rights", MetadataMaximum);
                }
                else throw new InvalidOperationException("Select a declared local performance stream profile.");
            }
            return audio with { MaximumVerifiedBytes = reference => bounds.TryGetValue(reference, out var limit) ? limit : null };
        });
    }

    public static HostExecutionContext.ReferenceVerification WaveVerification(Func<string, Stream> openWave) =>
        new(PcmWave.MaximumBytes, file => IsWavePath(file) ? openWave(file) : File.OpenRead(file),
            IsPrivateWave);

    public static HostExecutionContext EnsureWaveCustody(HostExecutionContext context, CancellationToken cancellation,
        Func<string, Stream>? openWave = null, IReadOnlyDictionary<FileIdentity, long>? metadata = null)
    {
        var needsDeferral = context.References.Any(reference => IsPrivateWave(reference)
            && !context.IsDeferredReference(reference.Path, reference.Kind, reference.Sha256));
        var needsBounds = metadata is not null && context.References.Any(reference =>
            metadata.TryGetValue(new FileIdentity(reference.Path, reference.Sha256), out var bound)
            && context.RegisteredReferenceByteLimit(reference.Path, reference.Kind, reference.Sha256, long.MaxValue) > bound);
        if (!needsDeferral && !needsBounds) return context;
        var verification = WaveVerification(openWave ?? File.OpenRead) with
        {
            MaximumVerifiedBytes = reference =>
                metadata is not null && metadata.TryGetValue(new(reference.Path, reference.Sha256), out var bound) ? bound : null
        };
        return context.WithDeferredReferences(verification, cancellation);
    }

    static bool IsPrivateWave(Bubo.Host.HostFileReference reference) => reference.Kind == "input" && IsWavePath(reference.Path);

    static bool IsWavePath(string path) => path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);

    static void RequireMetadataPath(string path)
    {
        if (IsWavePath(path)) throw new InvalidOperationException("A private WAV cannot be selected as performance metadata.");
    }
}
