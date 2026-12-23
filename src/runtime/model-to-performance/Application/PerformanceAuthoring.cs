using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Bubo.Host;
using Bubo.Performance.Domain;

namespace Bubo.Performance.Application;

public sealed partial class PerformanceService
{
    const string PackageSchema = "hephaera-performance-package/v1";
    const string InspectionSchema = "bubo-performance-blender-inspection/v1";
    const string BindingsSchema = "bubo-performance-blender-bindings/v1";
    const string RigReceiptSchema = "bubo-performance-rig-receipt/v1";
    const string BakeReceiptSchema = "bubo-performance-bake-receipt/v1";
    const long ArtifactLimit = 512L * 1024 * 1024;
    const int NativeDurationSeconds = 600;
    const int NativeCurveKeyLimit = 100_000;
    const int NativePackedWeightLimit = 2_000_000;
    const int PortableBindingLimit = 512;
    const string Clip = "PerformanceFace";

    sealed record RigReceipt(string SchemaVersion, FileIdentity Manifest, FileIdentity Source, FileIdentity Authorization,
        string Blender, string BlenderSha256, string ResourceCatalogSha256, string Attempt, FileIdentity Inspection, string RigFingerprint);

    sealed record BakeReceipt(string SchemaVersion, FileIdentity Manifest, FileIdentity RigReceipt, FileIdentity RigReview,
        FileIdentity Curves, string Attempt, FileIdentity Blend, FileIdentity AuthoredGlb, FileIdentity AuthoredBindings,
        FileIdentity Package, FileIdentity Verification,
        string? BodyClip = null, AudioInterval? Audio = null, FileIdentity? MorphGeometry = null);

    sealed record PackageFile(string Path, string Sha256, long Bytes);
    sealed record Package(string SchemaVersion, string RigFingerprint, string Clip, Clock Clock, JsonArray Channels,
        PackageFile Glb, PackageFile Bindings, AudioInterval? Audio = null);

    static string RigReceiptPath(Manifest manifest) => manifest.Directory + "/rig-receipt.json";
    static string BakeReceiptPath(Manifest manifest) => manifest.Directory + "/bake-receipt.json";

    async Task<object> PrepareRig(PerformanceRequest request, Manifest manifest, Inputs inputs, CancellationToken cancellation)
    {
        var source = request.Source!;
        var authorization = request.Authorization!;
        var grant = AdmitRig(source, authorization);
        var executable = request.Blender!;
        var toolDigest = context.HashToolFile(executable);
        var catalogue = authoring.VerifyBundle();
        var receiptPath = RigReceiptPath(manifest);
        if (File.Exists(workspace.Resolve(receiptPath)))
        {
            var existing = ReadPreparedRig(request.Manifest!, manifest, inputs.Rig);
            MatchPreparedRig(existing.Value, request);
            return RigResult(request.Manifest!, existing);
        }

        var attempt = NewAttempt("rig");
        await RunBlender(executable, attempt, "inspect", source, cancellation);
        var report = ReadInspection(attempt + "/inspect/inspection.json", source, inputs.Rig);
        var receipt = new RigReceipt(RigReceiptSchema, request.Manifest!, source, authorization, executable,
            toolDigest, catalogue, attempt, report.Identity, inputs.Rig.RigFingerprint);
        CheckFresh(inputs, cancellation);
        RequireUnexpired(grant);
        VerifyTool(receipt);
        var identity = PublishReceipt(manifest, receiptPath, receipt, cancellation);
        return RigResult(request.Manifest!, new Packet<RigReceipt>(identity, receipt));
    }

    async Task<object> Bake(PerformanceRequest request, Manifest manifest, Inputs inputs, Curves curves,
        bool completedBake, CancellationToken cancellation)
    {
        if (curves.Clock.Length.Value > (long)curves.Clock.Rate * NativeDurationSeconds
            || curves.Channels.Sum(channel => (long)channel.Keys.Length) > NativeCurveKeyLimit)
            throw new InvalidOperationException("Blender performance profile permits at most 600 seconds and 100000 composed curve keys.");
        var grouped = curves.Channels.Where(channel => channel.Target.Kind == "shapeKeyWeight")
            .GroupBy(channel => channel.Target.Object, StringComparer.Ordinal);
        var expanded = curves.Channels.Where(channel => channel.Target.Kind == "boneRotation").Sum(channel => (long)channel.Keys.Length);
        var shapeSamples = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var group in grouped)
        {
            cancellation.ThrowIfCancellationRequested();
            var times = group.SelectMany(channel => channel.Keys).Select(key => key.Tick).Distinct().LongCount();
            expanded += times * group.LongCount();
            if (expanded > NativeCurveKeyLimit)
                throw new InvalidOperationException("Common morph sampler times exceed the Blender performance key limit.");
            shapeSamples.Add(group.Key, times);
        }
        var manifestRef = request.Manifest!;
        var rig = ReadPreparedRig(manifestRef, manifest, inputs.Rig);
        MatchPreparedRig(rig.Value, request);
        CheckRigReview(request.RigReview!, rig.Value.Inspection);
        CheckAudio(manifest.Mode, curves.Clock, request.Audio);
        _ = VerifyComposition(manifestRef, manifest, curves);
        var curveRef = CompositionCurves(manifest, curves);
        var receiptPath = BakeReceiptPath(manifest);
        if (completedBake || File.Exists(workspace.Resolve(receiptPath)))
        {
            var existing = ReadBakeReceipt(manifest, request.BakeReceipt);
            if (existing.Value.RigReview != request.RigReview || existing.Value.BodyClip != request.BodyClip || existing.Value.Audio != request.Audio)
                throw new InvalidOperationException("Baked stage inputs differ; initialize a new version.");
            return VerifyBaked(manifestRef, manifest, inputs, curves, existing, cancellation);
        }

        if (shapeSamples.Count != 0)
        {
            var inspected = PerformanceJson.Load<JsonObject>(workspace, rig.Value.Inspection, 1_048_576).Value["targets"]!.AsArray();
            var widths = inspected.OfType<JsonObject>().Where(target => Text(target, "kind") == "shapeKeyWeight"
                && target["exported"]?.GetValue<bool>() != false)
                .GroupBy(target => Text(target, "object"), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.LongCount(), StringComparer.Ordinal);
            // glTF packs the full mesh morph width, including every unbound target.
            if (shapeSamples.Sum(mesh => mesh.Value * widths[mesh.Key]) > NativePackedWeightLimit)
                throw new InvalidOperationException("Packed morph sampler weights exceed the Blender performance limit.");
        }
        var attempt = NewAttempt("bake");
        var source = rig.Value.Source;
        var executable = rig.Value.Blender;
        await RunBlender(executable, attempt, "bake", source, cancellation, curveRef, bodyClip: request.BodyClip);
        var report = PerformanceJson.Load<JsonObject>(workspace, attempt + "/bake/report.json", 1_048_576).Value;
        CheckBlenderReport(report, "bubo-performance-blender-bake/v1");
        if (ReadReference(report, "input") != source || Text(report, "rigFingerprint") != curves.RigFingerprint)
            throw new InvalidOperationException("Blender bake report source or rig identity differs.");
        var blend = ReadArtifact(report, "blend", attempt + "/bake/performance.blend");
        var glb = ReadArtifact(report, "glb", attempt + "/bake/performance.glb");
        var bindings = ReadArtifact(report, "bindings", attempt + "/bake/bindings.json");
        var geometry = ReadMorphGeometry(report, attempt, curves);
        var packet = ReadBindings(bindings, curves, request.BodyClip);
        await RunBlender(executable, attempt, "verify", glb, cancellation, curveRef, bindings, morphGeometry: geometry,
            geometrySource: geometry is null ? null : source);
        var verification = ReadVerification(attempt + "/verify/verification.json", glb, bindings, curveRef, geometry, source);
        _ = ReadFile(blend.Path, blend);

        var portable = attempt + "/portable";
        Directory.CreateDirectory(workspace.ResolveWrite(portable));
        var portableGlb = CopyArtifact(glb, portable + "/performance.glb");
        var portableBindings = CopyArtifact(bindings, portable + "/bindings.json");
        var package = new Package(PackageSchema, curves.RigFingerprint, Clip, curves.Clock,
            packet["channels"]!.AsArray(), portableGlb, portableBindings, request.Audio);
        var packageRef = PerformanceJson.Write(workspace, portable + "/package.json", package);
        var receipt = new BakeReceipt(BakeReceiptSchema, manifestRef, rig.Identity, request.RigReview!, curveRef,
            attempt, blend, glb, bindings, packageRef, verification.Identity, request.BodyClip, request.Audio, geometry);
        VerifyProduct(receipt, curves, source, cancellation);
        CheckFresh(inputs, cancellation);
        _ = AdmitRig(rig.Value.Source, rig.Value.Authorization);
        VerifyTool(rig.Value);
        CheckRigReview(receipt.RigReview, rig.Value.Inspection);
        var identity = PublishReceipt(manifest, receiptPath, receipt, cancellation);
        return BakedResult(manifest, receipt, identity);
    }

    object VerifyBaked(FileIdentity manifestRef, Manifest manifest, Inputs inputs, Curves curves,
        Packet<BakeReceipt> receipt, CancellationToken cancellation)
    {
        VerifyBakeEvidence(manifestRef, manifest, inputs, curves, receipt, cancellation);
        return BakedResult(manifest, receipt.Value, receipt.Identity);
    }

    void VerifyBakeEvidence(FileIdentity manifestRef, Manifest manifest, Inputs inputs, Curves curves,
        Packet<BakeReceipt> receipt, CancellationToken cancellation)
    {
        var data = receipt.Value;
        var rig = ReadPreparedRig(manifestRef, manifest, inputs.Rig);
        _ = VerifyComposition(manifestRef, manifest, curves);
        if (data.SchemaVersion != BakeReceiptSchema || data.Manifest != manifestRef || data.RigReceipt != rig.Identity
            || data.Curves != CompositionCurves(manifest, curves))
            throw new InvalidOperationException("Saved bake receipt differs from the exact manifest, rig or composition.");
        CheckAudio(manifest.Mode, curves.Clock, data.Audio);
        CheckRigReview(data.RigReview, rig.Value.Inspection);
        VerifyProduct(data, curves, rig.Value.Source, cancellation);
        CheckFresh(inputs, cancellation);
        _ = AdmitRig(rig.Value.Source, rig.Value.Authorization);
    }

    Packet<BakeReceipt> ReadBakeReceipt(Manifest manifest, FileIdentity? expectedReceipt)
    {
        if (expectedReceipt is null || expectedReceipt.Path != BakeReceiptPath(manifest))
            throw new InvalidOperationException("Supply the exact original bake receipt registered by the host.");
        try
        {
            if (context.HashReference(expectedReceipt.Path, "input") != expectedReceipt.Sha256)
                throw new InvalidOperationException("Supply the exact original bake receipt registered by the host.");
            return PerformanceJson.Load<BakeReceipt>(workspace, expectedReceipt, 65_536);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidOperationException("The exact registered bake receipt is missing.", error);
        }
    }

    void VerifyProduct(BakeReceipt receipt, Curves curves, FileIdentity authoringSource, CancellationToken cancellation)
    {
        CheckAttempt(receipt.Attempt, "bake");
        var portable = receipt.Attempt + "/portable";
        if (receipt.Blend.Path != receipt.Attempt + "/bake/performance.blend"
            || receipt.AuthoredGlb.Path != receipt.Attempt + "/bake/performance.glb"
            || receipt.AuthoredBindings.Path != receipt.Attempt + "/bake/bindings.json"
            || receipt.Package.Path != portable + "/package.json"
            || receipt.Verification.Path != receipt.Attempt + "/verify/verification.json")
            throw new InvalidOperationException("Bake receipt uses unexpected artifact paths.");
        var package = PerformanceJson.Load<Package>(workspace, receipt.Package, 1_048_576).Value;
        if (package.SchemaVersion != PackageSchema || package.RigFingerprint != curves.RigFingerprint
            || package.Clip != Clip || package.Clock != curves.Clock || package.Audio != receipt.Audio
            || package.Glb.Path != "performance.glb" || package.Bindings.Path != "bindings.json")
            throw new InvalidOperationException("Portable package identity differs from the exact verified composition.");
        var inventory = Directory.EnumerateFileSystemEntries(workspace.Resolve(portable)).Take(4)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal);
        if (!inventory.SequenceEqual(new[] {"bindings.json", "package.json", "performance.glb"}, StringComparer.Ordinal))
            throw new InvalidOperationException("Portable performance inventory contains missing or unexpected files.");

        cancellation.ThrowIfCancellationRequested();
        var glb = new FileIdentity(portable + "/" + package.Glb.Path, package.Glb.Sha256);
        var bindings = new FileIdentity(portable + "/" + package.Bindings.Path, package.Bindings.Sha256);
        if (ReadFile(glb.Path, glb) != package.Glb.Bytes || ReadFile(bindings.Path, bindings) != package.Bindings.Bytes)
            throw new InvalidOperationException("Portable artifact length differs.");
        _ = ReadFile(receipt.Blend.Path, receipt.Blend);
        if (receipt.AuthoredGlb.Sha256 != glb.Sha256 || receipt.AuthoredBindings.Sha256 != bindings.Sha256
            || ReadFile(receipt.AuthoredGlb.Path, receipt.AuthoredGlb) != package.Glb.Bytes
            || ReadFile(receipt.AuthoredBindings.Path, receipt.AuthoredBindings) != package.Bindings.Bytes)
            throw new InvalidOperationException("Portable artifact differs from the exact authored files.");
        var authored = ReadBindings(receipt.AuthoredBindings, curves, receipt.BodyClip);
        if (!JsonNode.DeepEquals(authored["channels"], package.Channels))
            throw new InvalidOperationException("Portable package channel map differs from measured GLB bindings.");
        if ((receipt.MorphGeometry is not null) != curves.Channels.Any(channel => channel.Target.Kind == "shapeKeyWeight"))
            throw new InvalidOperationException("The current shape bake requires exact private morph geometry evidence.");
        if (receipt.MorphGeometry is { } geometry)
        {
            if (geometry.Path != receipt.Attempt + "/bake/morph-geometry.json")
                throw new InvalidOperationException("Unexpected private morph geometry evidence path.");
            _ = ReadFile(geometry.Path, geometry);
        }
        if (ReadVerification(receipt.Verification.Path, receipt.AuthoredGlb, receipt.AuthoredBindings, receipt.Curves,
                receipt.MorphGeometry, authoringSource).Identity != receipt.Verification)
            throw new InvalidOperationException("Fresh-process Blender verification report changed.");
    }

    Packet<RigReceipt> ReadPreparedRig(FileIdentity manifestRef, Manifest manifest, Rig map)
    {
        var path = RigReceiptPath(manifest);
        if (!File.Exists(workspace.Resolve(path)))
            throw new InvalidOperationException("Prepare the exact rig before authoring performance.");
        var receipt = PerformanceJson.Load<RigReceipt>(workspace, path, 65_536);
        var data = receipt.Value;
        CheckAttempt(data.Attempt, "rig");
        if (data.SchemaVersion != RigReceiptSchema || data.Manifest != manifestRef || data.RigFingerprint != map.RigFingerprint
            || data.Inspection.Path != data.Attempt + "/inspect/inspection.json"
            || ReadInspection(data.Inspection.Path, data.Source, map).Identity != data.Inspection)
            throw new InvalidOperationException("Rig inspection differs from the exact registered source, manifest or map.");
        _ = AdmitRig(data.Source, data.Authorization);
        VerifyTool(data);
        return receipt;
    }

    InputAuthorization AdmitRig(FileIdentity source, FileIdentity authorization)
    {
        PerformanceJson.ValidateIdentity(source);
        if (!source.Path.EndsWith(".blend", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Performance authoring requires an exact editable .blend source.");
        var grant = ReadAuthorization(authorization, source);
        if (grant.Scope != "rig-authoring" || context.HashReference(source.Path, "input") != source.Sha256)
            throw new InvalidOperationException("The exact editable rig requires current rig-authoring rights.");
        _ = ReadFile(source.Path, source);
        return grant;
    }

    void VerifyTool(RigReceipt rig)
    {
        if (rig.BlenderSha256 != context.HashToolFile(rig.Blender) || rig.ResourceCatalogSha256 != authoring.VerifyBundle())
            throw new InvalidOperationException("The original authoring tool or audited resource closure changed.");
    }

    static void MatchPreparedRig(RigReceipt rig, PerformanceRequest request)
    {
        if (rig.Source != request.Source || rig.Authorization != request.Authorization || rig.Blender != request.Blender)
            throw new InvalidOperationException("The request changes the prepared rig source, authorization or tool; initialize a new version.");
    }

    void CheckRigReview(FileIdentity review, FileIdentity inspection)
    {
        var value = Registered<JsonObject>(review, "review", 65_536);
        if (Text(value, "kind") != "rig" || Text(value, "decision") != "approved" || value["human"]?.GetValue<bool>() != false
            || Text(value, "reason").Length < 8 || Text(value, "fingerprint") != inspection.Sha256)
            throw new InvalidOperationException("An independent model rig decision must approve the current exact inspection.");
        ModelReview.CheckEnvelope(value, "rig", inspection.Sha256, Text(value, "reviewer"), null);
    }

    static void CheckAudio(string mode, Clock clock, AudioInterval? audio)
    {
        if (mode is ("generated" or "hybrid") && audio is null || mode == "directed" && audio is not null)
            throw new InvalidOperationException("Portable audio selection is incompatible with the performance mode.");
        if (audio is not null && (!PerformanceRequests.Id().IsMatch(audio.AssetId) || audio.PlayableStart.Value < 0
            || audio.PlayableEnd.Value <= audio.PlayableStart.Value || audio.PlayableEnd.Value - audio.PlayableStart.Value != clock.Length.Value))
            throw new InvalidOperationException("The authorized playable audio interval must match the master clock length.");
    }

    Packet<JsonObject> ReadInspection(string path, FileIdentity source, Rig rig)
    {
        var packet = PerformanceJson.Load<JsonObject>(workspace, path, 1_048_576);
        var report = packet.Value;
        CheckBlenderReport(report, InspectionSchema);
        if (ReadReference(report, "input") != source || Text(report, "rigFingerprint") != rig.RigFingerprint
            || report["targets"] is not JsonArray targets || targets.Count > 16_384)
            throw new InvalidOperationException("Blender inspection source or rig fingerprint differs from the declared calibrated map.");
        foreach (var channel in rig.Channels)
        {
            var matches = targets.OfType<JsonObject>().Where(target => Text(target, "object") == channel.Target.Object
                && Text(target, "name") == channel.Target.Name && Text(target, "kind") == channel.Target.Kind).ToArray();
            if (matches.Length != 1)
                throw new InvalidOperationException("Unresolved or ambiguous inspected performance target: " + channel.Id);
            if (channel.Target.Kind == "shapeKeyWeight")
            {
                var shape = matches[0];
                if (shape["shared"]?.GetValue<bool>() != false || shape["relative"]?.GetValue<bool>() != true
                    || shape["exported"]?.GetValue<bool>() == false
                    || channel.Minimum < (shape["min"]?.GetValue<double>() ?? double.PositiveInfinity)
                    || channel.Maximum > (shape["max"]?.GetValue<double>() ?? double.NegativeInfinity)
                    || Math.Abs(channel.Neutral - (shape["neutral"]?.GetValue<double>() ?? double.PositiveInfinity)) > 0.00001)
                    throw new InvalidOperationException("Incompatible inspected shape-key range, owner or neutral: " + channel.Id);
            }
        }
        return packet;
    }

    JsonObject ReadBindings(FileIdentity reference, Curves curves, string? bodyClip)
    {
        var value = PerformanceJson.Load<JsonObject>(workspace, reference, 1_048_576).Value;
        if (Text(value, "schemaVersion") != BindingsSchema || Text(value, "rigFingerprint") != curves.RigFingerprint
            || Text(value, "clip") != Clip || !JsonNode.DeepEquals(value["clock"], JsonNode.Parse(PerformanceJson.Encode(curves.Clock)))
            || value["channels"] is not JsonArray channels || channels.Count == 0 || channels.Count > PortableBindingLimit
            || value["bodyClip"]?.GetValue<string>() != bodyClip
            || bodyClip is not null && !Mixer.IsDigest(Text(value, "bodyClipSha256")))
            throw new InvalidOperationException("Native verified face clip or preserved body binding differs.");
        var expected = curves.Channels.ToDictionary(channel => channel.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in channels)
        {
            if (item is not JsonObject channel || !expected.TryGetValue(Text(channel, "id"), out var curve)
                || Text(channel, "kind") != curve.Target.Kind || Text(channel, "name") != curve.Target.Name)
                throw new InvalidOperationException("Native GLB binding contains an unrecognized facial control.");
            _ = seen.Add(curve.Id);
        }
        if (seen.Count != expected.Count)
            throw new InvalidOperationException("An authored performance channel was lost in the GLB binding.");
        return value;
    }

    FileIdentity? ReadMorphGeometry(JsonObject report, string attempt, Curves curves) =>
        curves.Channels.Any(channel => channel.Target.Kind == "shapeKeyWeight")
            ? ReadArtifact(report, "morphGeometry", attempt + "/bake/morph-geometry.json")
            : null;

    Packet<JsonObject> ReadVerification(string path, FileIdentity glb, FileIdentity bindings, FileIdentity curves,
        FileIdentity? geometry, FileIdentity authoringSource)
    {
        var packet = PerformanceJson.Load<JsonObject>(workspace, path, 1_048_576);
        var value = packet.Value;
        CheckBlenderReport(value, "bubo-performance-blender-verification/v1");
        if (value["freshImport"]?.GetValue<bool>() != true || ReadReference(value, "glb") != glb
            || ReadReference(value, "bindings") != bindings || ReadReference(value, "curves") != curves
            || value["metrics"] is not JsonObject metrics
            || geometry is not null && (ReadReference(value, "morphGeometry") != geometry
                || ReadReference(value, "geometrySource") != authoringSource || metrics["morphGeometry"] is not JsonObject)
            || geometry is null && (value["morphGeometry"] is not null || value["geometrySource"] is not null))
            throw new InvalidOperationException("Fresh GLB verification failed to bind the exact exported candidate, bindings and composition.");
        return packet;
    }

    static void CheckBlenderReport(JsonObject report, string schema)
    {
        if (Text(report, "schemaVersion") != schema || !Text(report, "blenderVersion").StartsWith("4.5.", StringComparison.Ordinal))
            throw new InvalidOperationException("Performance requires verified Blender 4.5 LTS stage evidence.");
    }

    static string Text(JsonObject document, string field) =>
        document[field]?.GetValue<string>() is { Length: > 0 } value && value == value.Trim() ? value
            : throw new InvalidOperationException("Missing performance evidence field: " + field);

    static FileIdentity ReadReference(JsonObject report, string field)
    {
        if (report[field] is not JsonObject identity || identity.Count != 2)
            throw new InvalidOperationException("Missing exact Blender artifact reference: " + field);
        var reference = new FileIdentity(Text(identity, "path"), Text(identity, "sha256"));
        PerformanceJson.ValidateIdentity(reference);
        return reference;
    }

    FileIdentity ReadArtifact(JsonObject report, string field, string expected)
    {
        var reference = ReadReference(report, field);
        if (reference.Path != expected)
            throw new InvalidOperationException("Unexpected Blender artifact path: " + field);
        _ = ReadFile(expected, reference);
        return reference;
    }

    long ReadFile(string path, FileIdentity reference)
    {
        PerformanceJson.ValidateIdentity(reference);
        using var stream = context.OpenWorkspaceFile(path);
        var length = stream.Length;
        if (length is < 1 or > ArtifactLimit || Convert.ToHexStringLower(SHA256.HashData(stream)) != reference.Sha256
            || stream.Position != length || stream.Length != length)
            throw new InvalidOperationException("Performance artifact changed, was empty, or exceeded its byte budget: " + path);
        return length;
    }

    PackageFile CopyArtifact(FileIdentity source, string destination)
    {
        var length = ReadFile(source.Path, source);
        using (var input = context.OpenWorkspaceFile(source.Path))
        using (var output = new FileStream(workspace.ResolveWrite(destination), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[64 * 1024];
            for (long copied = 0; copied < length;)
            {
                var count = (int)Math.Min(buffer.Length, length - copied);
                input.ReadExactly(buffer.AsSpan(0, count));
                output.Write(buffer.AsSpan(0, count));
                copied += count;
            }
            if (input.ReadByte() != -1) throw new InvalidOperationException("Performance artifact changed during package copying.");
            output.Flush(flushToDisk: true);
        }
        var staged = source with { Path = destination };
        if (ReadFile(destination, staged) != length)
            throw new InvalidOperationException("Portable copy differs from its verified authored artifact.");
        return new PackageFile(Path.GetFileName(destination), source.Sha256, length);
    }

    static FileIdentity CompositionCurves(Manifest manifest, Curves curves) => new(
        manifest.Directory + "/" + CompositionDirectory + "/" + CurvesName, PerformanceJson.Hash(PerformanceJson.Encode(curves)));

    string NewAttempt(string kind)
    {
        var attempt = context.StagingRoot + "/" + kind + "-" + Guid.NewGuid().ToString("N");
        CheckAttempt(attempt, kind);
        Directory.CreateDirectory(workspace.ResolveWrite(attempt));
        return attempt;
    }

    void CheckAttempt(string attempt, string kind)
    {
        PerformanceJson.ValidatePath(attempt);
        var prefix = context.StagingRoot + "/" + kind + "-";
        if (!attempt.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(attempt[prefix.Length..], "N", out _))
            throw new InvalidOperationException("Performance attempt escapes the declared staging scope.");
    }

    async Task RunBlender(string executable, string attempt, string operation, FileIdentity input, CancellationToken cancellation,
        FileIdentity? curves = null, FileIdentity? bindings = null, string? bodyClip = null, FileIdentity? probes = null,
        FileIdentity? rigPreparation = null, FileIdentity? candidate = null, FileIdentity? morphGeometry = null,
        FileIdentity? geometrySource = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var path = attempt + "/" + operation + "-job.json";
        var job = new BlenderPerformanceJob("bubo-performance-blender-job/v1", operation, workspace.Root, input,
            attempt + "/" + operation, curves, bindings, bodyClip, probes)
            { RigPreparation = rigPreparation, Candidate = candidate, MorphGeometry = morphGeometry, GeometrySource = geometrySource };
        _ = PerformanceJson.Write(workspace, path, job);
        await authoring.Run(executable, path, attempt + "/" + operation + ".log", cancellation);
    }

    FileIdentity PublishReceipt<T>(Manifest manifest, string path, T receipt, CancellationToken cancellation)
    {
        var pending = manifest.Directory + "/.receipt-" + Guid.NewGuid().ToString("N") + ".json";
        var identity = PerformanceJson.Write(workspace, pending, receipt);
        var pendingPath = workspace.ResolveWrite(pending);
        var finalPath = workspace.ResolveWrite(path);
        cancellation.ThrowIfCancellationRequested();
        File.Move(pendingPath, finalPath);
        return identity with { Path = path };
    }

    static object RigResult(FileIdentity manifest, Packet<RigReceipt> rig) => new
    {
        manifest, stage = "rig-inspected", valid = true, inspection = rig.Value.Inspection, rigReceipt = rig.Identity,
        rigFingerprint = rig.Value.RigFingerprint,
        review = new { kind = "rig", subject = "rig/" + rig.Value.Inspection.Sha256 }
    };

    static object BakedResult(Manifest manifest, BakeReceipt receipt, FileIdentity identity) => new
    {
        manifest = receipt.Manifest, mode = manifest.Mode, stage = "baked", blend = receipt.Blend,
        package = receipt.Package, verification = receipt.Verification, bakeReceipt = identity, valid = true
    };
}
