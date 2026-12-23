using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

public interface IPerformanceProviderBundleStore
{
    void Materialize(Workspace workspace, ProviderBundle bundle, string payload, Action verifyAuthority,
        CancellationToken cancellation);
    void VerifyInstalled(Workspace workspace, ProviderBundle bundle, string payload, CancellationToken cancellation);
    PerformanceDirectoryIdentity InspectBundleDirectory(string directory);
    byte[] ReadBundleReceipt(string directory, int maximum, CancellationToken cancellation);
    void WriteBundleReceipt(string path, byte[] contents);
}

public sealed partial class PerformanceService
{
    const string BundleProvisionMode = "materialize-local-bundle";
    const string BundleAuthorizationSchema = "bubo-performance-provider-bundle-authorization/v1";
    const string BundleTermsSchema = "bubo-performance-provider-bundle-terms/v1";
    const string BundleReceiptSchema = "bubo-performance-provider-bundle-receipt/v1";
    const int MaximumBundleManifestBytes = 16 * 1024 * 1024;
    const int MaximumBundleAuthorityBytes = 1_048_576;
    const int MaximumBundlePlanBytes = 4 * 1024 * 1024;

    sealed record BundleAuthorization(string SchemaVersion, string Task, string Purpose, FileIdentity Bundle,
        FileIdentity Terms, string Destination, bool Authorized, DateTimeOffset ExpiresAt, FileIdentity Evidence);

    sealed record BundleTerms(string SchemaVersion, string Task, FileIdentity Bundle, FileIdentity[] Notices,
        bool Accepted, DateTimeOffset ExpiresAt);

    sealed record BundlePlan(FileIdentity Bundle, string Backend, string Target, string Version, string SourceRevision,
        string ModelRevision, string ModelId, ProviderBundleEnvironment Environment, string[] Notices, string Destination,
        string ToolRoot, int FileCount, long InstallBytes, long DownloadBytes);

    sealed record BundleReceipt(string SchemaVersion, string Mode, string Task, FileIdentity Request, string HostContextSha256,
        string RuntimeBuildSha256, FileIdentity Authorization, FileIdentity Terms, BundlePlan Plan, bool Materialized, bool Registered,
        bool SmokeTested, bool Qualified, DateTimeOffset AuthorityExpiresAt);

    object ProvisionBundle(PerformanceRequest request, FileIdentity requestRef, bool execute, CancellationToken cancellation)
    {
        if (context.Pipeline != "LOCAL" || !context.HasExplicitMediaStateRoot)
            throw new InvalidOperationException("Performance bundle setup requires explicit full-art LOCAL media policy.");
        var selected = request.BundleProvision!;
        if (execute && (!context.AllowProvisioning || selected.Authorization is null))
            throw new InvalidOperationException("Performance bundle installation requires protected setup authority and a current bundle grant.");

        var packet = PerformanceJson.LoadRegistered<ProviderBundle>(workspace, selected.Bundle, "input",
            MaximumBundleManifestBytes, ProviderBundle.ValidateShape, cancellation);
        var bundle = packet.Value;
        var summary = bundle.Validate();
        var plan = new BundlePlan(packet.Identity, bundle.Backend, bundle.Target, bundle.Version, bundle.SourceRevision,
            bundle.ModelRevision, bundle.ModelId, bundle.Environment, bundle.Notices, summary.Destination,
            summary.Destination + "/payload", summary.FileCount, summary.TotalBytes, 0);
        if (PerformanceJson.Encode(plan).Length > MaximumBundlePlanBytes)
            throw new InvalidOperationException("Performance bundle plan exceeds the bounded result envelope.");

        var privateRoots = new[] { context.StateRoot, context.StagingRoot, context.MediaStateRoot };
        if (OverlapsBundlePath(bundle.SourceRoot, plan.Destination)
            || privateRoots.Concat(context.ToolRoots).Append(ProviderBundle.StoreRoot)
                .Any(path => OverlapsBundlePath(bundle.SourceRoot, path))
            || privateRoots.Any(path => OverlapsBundlePath(ProviderBundle.StoreRoot, path))
            || OverlapsBundlePath(bundle.SourceRoot, packet.Identity.Path))
            throw new InvalidOperationException("A performance bundle's input closure cannot overlap mutable state, its manifest or the provider store.");

        var authority = selected.Authorization is { } authorization
            ? ReadBundleAuthority(authorization, packet.Identity, bundle, plan, cancellation) : null;
        if (!execute)
            return new { request.Operation, stage = "bundle-plan", mode = BundleProvisionMode, plan };

        var admitted = authority ?? throw new InvalidOperationException("The installation has no current bundle grant.");
        if (!context.ToolRoots.Contains(ProviderBundle.StoreRoot, StringComparer.Ordinal)
            || directoryMover is not IPerformanceProviderBundleStore store || !PerformanceDirectoryMove.NativePlatformSupported)
            throw new InvalidOperationException("Performance bundle installation requires the declared local tool store and native no-replace directory support.");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var remaining = admitted.Expires - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw new InvalidOperationException("Performance bundle setup authority expired before installation began.");
        lifetime.CancelAfter(TimeSpan.FromSeconds(Math.Min(remaining.TotalSeconds, context.TimeoutSeconds)));
        var token = lifetime.Token;

        void EnsureCurrent()
        {
            token.ThrowIfCancellationRequested();
            if (admitted.Expires <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("Performance bundle setup authority expired before installation committed.");
        }

        void Fresh()
        {
            EnsureCurrent();
            context.ValidateFresh(token);
            EnsureCurrent();
        }

        // Re-read current authority before potentially opening bundle payload files, and again at publication.
        Fresh();
        _ = context.ResolveInputDirectory(bundle.SourceRoot);
        var destination = workspace.ResolveWrite(plan.Destination);
        var lockPath = ProviderBundle.StoreRoot + "/.locks/" + bundle.Backend + "/" + bundle.Target + "/" + bundle.Version + ".lock";
        using var admission = workspace.Lock(lockPath);
        var receiptName = plan.Destination + "/receipt.json";
        var receipt = new BundleReceipt(BundleReceiptSchema, BundleProvisionMode, context.TaskId, requestRef,
            context.ContextSha256, buildSha256, selected.Authorization!, admitted.Terms, plan, true, false, false, false, admitted.Expires);
        var receiptBytes = PerformanceJson.Encode(receipt);
        var receiptReference = new FileIdentity(receiptName, PerformanceJson.Hash(receiptBytes));
        void VerifyReceipt(PerformanceDirectoryIdentity expected)
        {
            var bytes = store.ReadBundleReceipt(workspace.Resolve(plan.Destination), MaximumBundleManifestBytes, token);
            if (!bytes.AsSpan().SequenceEqual(receiptBytes) || store.InspectBundleDirectory(workspace.Resolve(plan.Destination)) != expected)
                throw new InvalidOperationException("The selected performance provider version has a different installation receipt or physical identity.");
        }

        void VerifyCommitted(PerformanceDirectoryIdentity expected)
        {
            Fresh();
            VerifyReceipt(expected);
            store.VerifyInstalled(workspace, bundle, plan.ToolRoot, token);
            Fresh();
            VerifyReceipt(expected);
        }

        if (File.Exists(destination) || Directory.Exists(destination))
        {
            if (!Directory.Exists(destination) || !File.Exists(workspace.Resolve(receiptName)))
                throw new InvalidOperationException("The selected performance provider version already exists without a matching installation receipt.");
            VerifyCommitted(store.InspectBundleDirectory(destination));
            return new { request.Operation, stage = "installation-materialized", mode = BundleProvisionMode, plan, receipt = receiptReference };
        }

        var parent = plan.Destination[..plan.Destination.LastIndexOf('/')];
        Directory.CreateDirectory(workspace.ResolveWrite(parent));
        var stage = parent + "/.bundle-" + Guid.NewGuid().ToString("N");
        var stageDirectory = workspace.ResolveWrite(stage);
        PrivateAttemptDirectory.Create(stageDirectory);
        var identity = store.InspectBundleDirectory(stageDirectory);
        var payload = stage + "/payload";
        store.Materialize(workspace, bundle, payload, EnsureCurrent, token);
        Fresh();
        store.WriteBundleReceipt(workspace.ResolveWrite(stage + "/receipt.json"), receiptBytes);
        Fresh();
        store.VerifyInstalled(workspace, bundle, payload, token);
        EnsureCurrent();
        if (!directoryMover.MoveNoReplace(workspace.ResolveWrite(stage), workspace.ResolveWrite(plan.Destination), identity))
            throw new InvalidOperationException("The selected performance provider version was created concurrently.");
        VerifyCommitted(identity);
        return new { request.Operation, stage = "installation-materialized", mode = BundleProvisionMode, plan,
            receipt = receiptReference };
    }

    sealed record CurrentBundleAuthority(DateTimeOffset Expires, FileIdentity Terms);

    CurrentBundleAuthority ReadBundleAuthority(FileIdentity authorization, FileIdentity reference, ProviderBundle bundle,
        BundlePlan plan, CancellationToken cancellation)
    {
        var grant = PerformanceJson.LoadRegistered<BundleAuthorization>(workspace, authorization, "rights",
            MaximumBundleAuthorityBytes, cancellation: cancellation).Value;
        if (grant.SchemaVersion != BundleAuthorizationSchema || grant.Task != context.TaskId || grant.Purpose != BundleProvisionMode
            || grant.Bundle != reference || grant.Destination != plan.Destination || !grant.Authorized
            || grant.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("Performance bundle setup authority must be current and bind this task, bundle and destination.");
        var identities = new[] { reference, authorization, grant.Terms, grant.Evidence };
        foreach (var identity in identities) PerformanceJson.ValidateIdentity(identity);
        if (identities.Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != identities.Length
            || identities.Select(item => item.Sha256).Distinct(StringComparer.Ordinal).Count() != identities.Length
            || identities.Any(item => OverlapsBundlePath(item.Path, bundle.SourceRoot) || OverlapsBundlePath(item.Path, plan.Destination)))
            throw new InvalidOperationException("Performance bundle setup requires distinct plan, grant, terms and supporting evidence outside both tool closures.");

        var terms = PerformanceJson.LoadRegistered<BundleTerms>(workspace, grant.Terms, "rights",
            MaximumBundleManifestBytes, cancellation: cancellation).Value;
        var inventory = bundle.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var notices = bundle.Notices.Select(path => new FileIdentity(path, inventory[path].Sha256));
        if (terms.SchemaVersion != BundleTermsSchema || terms.Task != context.TaskId || terms.Bundle != reference
            || !terms.Accepted || terms.ExpiresAt <= DateTimeOffset.UtcNow || !terms.Notices.SequenceEqual(notices))
            throw new InvalidOperationException("Performance bundle terms must bind the exact selected bundle and its inventoried notices.");
        context.VerifyBoundedReference(grant.Evidence.Path, "rights", grant.Evidence.Sha256, MaximumBundleAuthorityBytes, cancellation);
        return new CurrentBundleAuthority(grant.ExpiresAt < terms.ExpiresAt ? grant.ExpiresAt : terms.ExpiresAt, grant.Terms);
    }

    static bool OverlapsBundlePath(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase)
        || first.StartsWith(second + "/", StringComparison.OrdinalIgnoreCase)
        || second.StartsWith(first + "/", StringComparison.OrdinalIgnoreCase);
}
