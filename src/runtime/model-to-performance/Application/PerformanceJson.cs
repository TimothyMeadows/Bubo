using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

internal static class PerformanceJson
{
    internal const int MaximumBytes = 64 * 1024 * 1024;
    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 32,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    static readonly JsonSerializerOptions CompactOptions = new(Options) { WriteIndented = false };

    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static void RequireMetadataPath(string path)
    {
        if (path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A private WAV cannot be used as a performance metadata descriptor.");
    }

    internal static Packet<T> Load<T>(Workspace workspace, FileIdentity reference, int maximum = MaximumBytes,
        Action<JsonElement>? validateShape = null, CancellationToken cancellation = default)
        => LoadIdentified<T>(workspace, reference, maximum, validateShape, cancellation, null);

    internal static Packet<T> LoadRegistered<T>(Workspace workspace, FileIdentity reference, string kind,
        int maximum, Action<JsonElement>? validateShape = null, CancellationToken cancellation = default)
    {
        RequireMetadataPath(reference.Path);
        maximum = checked((int)workspace.HostContext!.RegisteredReferenceByteLimit(reference.Path, kind, reference.Sha256, maximum));
        return LoadIdentified<T>(workspace, reference, maximum, validateShape, cancellation,
            () => workspace.HostContext!.OpenRegisteredReference(reference.Path, kind, reference.Sha256, cancellation));
    }

    static Packet<T> LoadIdentified<T>(Workspace workspace, FileIdentity reference, int maximum,
        Action<JsonElement>? validateShape, CancellationToken cancellation, Func<Stream>? open)
    {
        ValidateIdentity(reference);
        var result = Read<T>(workspace, reference.Path, maximum, validateShape, cancellation, open);
        if (result.Identity != reference)
            throw new InvalidOperationException("Performance reference digest changed: " + reference.Path);
        return result;
    }

    internal static Packet<T> Load<T>(Workspace workspace, string path, int maximum = MaximumBytes,
        Action<JsonElement>? validateShape = null, CancellationToken cancellation = default)
        => Read<T>(workspace, path, maximum, validateShape, cancellation, null);

    static Packet<T> Read<T>(Workspace workspace, string path, int maximum, Action<JsonElement>? validateShape,
        CancellationToken cancellation, Func<Stream>? open)
    {
        cancellation.ThrowIfCancellationRequested();
        ValidatePath(path);
        using var stream = open is null
            ? workspace.HostContext?.OpenWorkspaceFile(path) ?? File.OpenRead(workspace.Resolve(path))
            : open();
        var length = stream.Length;
        if (length < 1 || length > maximum) throw new InvalidOperationException("Performance input byte budget exceeded.");
        var bytes = new byte[checked((int)length)];
        for (var offset = 0; offset < bytes.Length;)
        {
            cancellation.ThrowIfCancellationRequested();
            var count = stream.Read(bytes.AsSpan(offset, Math.Min(65_536, bytes.Length - offset)));
            if (count == 0) throw new EndOfStreamException("Performance input ended before its recorded length.");
            offset += count;
        }
        cancellation.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1) throw new InvalidOperationException("Performance input changed while being read.");
        cancellation.ThrowIfCancellationRequested();
        var packet = new Packet<T>(new FileIdentity(path, Hash(bytes)), Decode<T>(bytes, validateShape));
        cancellation.ThrowIfCancellationRequested();
        return packet;
    }

    internal static T Decode<T>(byte[] bytes, Action<JsonElement>? validateShape = null)
    {
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicates(document.RootElement);
        validateShape?.Invoke(document.RootElement);
        return document.RootElement.Deserialize<T>(Options)
            ?? throw new InvalidOperationException("Performance JSON is empty.");
    }

    internal static byte[] Encode<T>(T value, bool indented = true)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, indented ? Options : CompactOptions);
        if (bytes.Length > MaximumBytes) throw new InvalidOperationException("Performance output byte budget exceeded.");
        return bytes;
    }

    internal static FileIdentity Write<T>(Workspace workspace, string path, T value)
    {
        ValidatePath(path);
        var bytes = Encode(value);
        var file = workspace.ResolveWrite(path);
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
        return new FileIdentity(path, Hash(bytes));
    }

    static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw new JsonException("Duplicate performance JSON property.");
                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var entry in element.EnumerateArray()) RejectDuplicates(entry);
    }

    internal static void ValidateIdentity(FileIdentity identity)
    {
        if (identity is null || !Mixer.IsDigest(identity.Sha256))
            throw new InvalidOperationException("A digest-bound performance reference is required.");
        ValidatePath(identity.Path);
    }

    internal static void ValidatePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 2048 || path.Contains('\\') || path.Contains(':')
            || path.Any(char.IsControl) || path.Split('/').Any(segment =>
                segment is "" or "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ')))
            throw new InvalidOperationException("A canonical project-relative performance path is required.");
    }
}

internal sealed record Packet<T>(FileIdentity Identity, T Value);
