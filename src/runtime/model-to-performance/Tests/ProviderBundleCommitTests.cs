using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;

internal static class ProviderBundleCommitTests
{
    enum Scenario { Unchanged, ChangePayload, RevokeGrant }

    internal static async Task Run(Action<bool, string> check)
    {
        if (!PerformanceDirectoryMove.NativePlatformSupported)
        {
            Console.WriteLine("SKIP: provider bundle commit requires native no-replace directory moves.");
            return;
        }
        foreach (var scenario in Enum.GetValues<Scenario>())
        {
            var root = Directory.CreateDirectory(Path.Combine(".bubo", "bundle-move", Guid.NewGuid().ToString("N"))).FullName;
            try { await Exercise(root, scenario, check); }
            finally { Directory.Delete(root, recursive: true); }
        }
    }

    static async Task Exercise(string root, Scenario scenario, Action<bool, string> check)
    {
        const string task = "bundle-commit";
        const string source = "delivery";
        var setup = new Workspace(root);
        Directory.CreateDirectory(setup.ResolveWrite(source));
        Directory.CreateDirectory(setup.ResolveWrite("inputs"));
        var references = new List<object>();
        FileIdentity Register<T>(string name, string kind, T value)
        {
            var entry = PerformanceJson.Write(setup, $"inputs/{name}.json", value);
            references.Add(new { entry.Path, entry.Sha256, kind });
            return entry;
        }

        ProviderBundleFile Member(string path, byte[] bytes)
        {
            File.WriteAllBytes(setup.ResolveWrite($"{source}/{path}"), bytes);
            return new(path, PerformanceJson.Hash(bytes), bytes.Length);
        }

        var notice = Member("notice.txt", "Synthetic fixture only."u8.ToArray());
        var data = Member("data.bin", [1, 2, 3]);
        var bundle = new ProviderBundle(ProviderBundle.Schema, "gnm-head", "win-x64", "v1", ProviderBundle.GnmSourceRevision,
            "fixture", "inert", source, new("test", "test", [], [], "test"), [notice.Path], [notice, data]);
        var destination = bundle.Validate().Destination;
        var selection = Register("bundle", "input", bundle);
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        var terms = Register("terms", "rights", new
        {
            schemaVersion = "bubo-performance-provider-bundle-terms/v1", task, bundle = selection,
            notices = new[] { new FileIdentity(notice.Path, notice.Sha256) }, accepted = true, expiresAt
        });
        var evidence = Register("evidence", "rights", new { syntheticFixtureOnly = true });
        var grant = new
        {
            schemaVersion = "bubo-performance-provider-bundle-authorization/v1", task, purpose = "materialize-local-bundle",
            bundle = selection, terms, destination, authorized = true, expiresAt, evidence
        };
        var authorization = Register("grant", "rights", grant);
        var request = Register("request", "input", new PerformanceRequest("bubo-performance-request/v1", task, "provision")
            { BundleProvision = new(selection, authorization) });
        var media = Register("policy", "policy", new { fixture = true });
        var build = new string('b', 64);
        var context = PerformanceJson.Write(setup, "context.json", new
        {
            schemaVersion = "bubo-host-context/v1", projectRoot = root, task,
            roots = new { state = "state", staging = "staging", mediaState = "media", tools = new[] { ProviderBundle.StoreRoot },
                inputs = new[] { source, "inputs" }, outputs = Array.Empty<string>() },
            policy = new { pipeline = "LOCAL", styleSha256 = media.Sha256, media, libraries = Array.Empty<string>(),
                engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = build, registrySha256 = build } },
            references, tools = Array.Empty<object>(), budgets = new { timeoutSeconds = 30, maxLogBytes = 32768 },
            permissions = new { promotion = false, provisioning = true }
        });
        var host = Bubo.Host.HostExecutionContext.Load(root, context.Path);
        var workspace = new Workspace(root, host);
        var installed = workspace.Resolve(destination);
        var member = Path.Combine("payload", data.Path);
        byte[] changed = [1, 2, 4];
        var moves = 0;
        void AtRename()
        {
            // Windows exposes the staged child just before the rename. Linux exposes the committed child just after.
            var directory = OperatingSystem.IsWindows()
                ? Directory.EnumerateDirectories(Path.GetDirectoryName(installed)!, ".bundle-*").Single() : installed;
            var path = Path.Combine(directory, member);
            check(++moves == 1 && Workspace.Hash(path) == data.Sha256 && File.Exists(Path.Combine(directory, "receipt.json")),
                "the native move reached the verified provider payload and its staged receipt exactly once");
            if (scenario == Scenario.ChangePayload) File.WriteAllBytes(path, changed);
        }

        var mover = new NativePerformanceDirectoryMover(beforeWindowsRename: AtRename, afterLinuxRename: AtRename);
        var grantPath = setup.Resolve(authorization.Path);
        var revoking = new RevokeAfterVerification(mover, () =>
            File.WriteAllBytes(grantPath, PerformanceJson.Encode(grant with { authorized = false })));
        var service = new PerformanceService(workspace, host, build, null!, null!, null!,
            scenario == Scenario.RevokeGrant ? revoking : mover);
        Task<PerformanceExecution<object>> Execute() => service.Execute("provision", request.Path, default, execute: true);
        if (scenario == Scenario.RevokeGrant)
        {
            try { _ = await Execute(); }
            catch (InvalidOperationException error) when (error.Message.Contains("Host reference hash changed", StringComparison.Ordinal))
            {
                check(Workspace.Hash(grantPath) != authorization.Sha256 && !revoking.MoveAttempted && moves == 0
                    && !Path.Exists(installed), "a grant revoked after staged verification prevents any move or published version");
                return;
            }
            throw new InvalidOperationException("Provider publication accepted a grant revoked after staged verification.");
        }
        if (scenario == Scenario.Unchanged)
        {
            var first = PerformanceJson.Encode((await Execute()).Data);
            var result = PerformanceJson.Decode<JsonElement>(first);
            check(moves == 1 && result.GetProperty("stage").GetString() == "installation-materialized"
                && result.GetProperty("receipt").GetProperty("sha256").GetString() == Workspace.Hash(Path.Combine(installed, "receipt.json"))
                && Workspace.Hash(Path.Combine(installed, member)) == data.Sha256, "normal provisioning returns the installed bytes and receipt");
            var replay = PerformanceJson.Encode((await Execute()).Data);
            check(moves == 1 && first.AsSpan().SequenceEqual(replay), "unchanged provider replay returns the same result without another move");
            return;
        }

        foreach (var attempt in new[] { "publication", "replay" })
        {
            try { _ = await Execute(); }
            catch (InvalidOperationException error) when (error.Message.Contains("exact inventory", StringComparison.Ordinal))
            {
                check(moves == 1 && File.ReadAllBytes(Path.Combine(installed, member)).AsSpan().SequenceEqual(changed)
                    && Workspace.Hash(workspace.Resolve($"{source}/{data.Path}")) == data.Sha256,
                    $"provider {attempt} rejects a same-length payload mutation at the native move and preserves the source");
                continue;
            }
            throw new InvalidOperationException($"Provider {attempt} reported success for bytes changed at the native move.");
        }
    }

    sealed class RevokeAfterVerification(NativePerformanceDirectoryMover mover, Action revoke)
        : IPerformanceProviderBundleStore, IPerformanceDirectoryMover
    {
        readonly IPerformanceProviderBundleStore store = mover;
        public bool MoveAttempted { get; private set; }

        public void VerifyInstalled(Workspace workspace, ProviderBundle bundle, string payload, CancellationToken cancellation)
        {
            store.VerifyInstalled(workspace, bundle, payload, cancellation);
            if (!MoveAttempted) revoke();
        }

        public bool MoveNoReplace(string source, string destination, PerformanceDirectoryIdentity identity)
        {
            MoveAttempted = true;
            return mover.MoveNoReplace(source, destination, identity);
        }

        public void Materialize(Workspace workspace, ProviderBundle bundle, string payload, Action verifyAuthority,
            CancellationToken cancellation) => store.Materialize(workspace, bundle, payload, verifyAuthority, cancellation);
        public PerformanceDirectoryIdentity InspectBundleDirectory(string directory) => store.InspectBundleDirectory(directory);
        public byte[] ReadBundleReceipt(string directory, int maximum, CancellationToken cancellation) =>
            store.ReadBundleReceipt(directory, maximum, cancellation);
        public void WriteBundleReceipt(string path, byte[] contents) => store.WriteBundleReceipt(path, contents);
    }
}
