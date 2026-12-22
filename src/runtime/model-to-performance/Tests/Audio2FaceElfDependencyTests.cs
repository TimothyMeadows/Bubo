using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Bubo.Performance.Application;
using Bubo.Performance.Domain;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using HostExecutionContext = Bubo.Host.HostExecutionContext;

static class Audio2FaceElfDependencyTests
{
    const int Dynamic = 240, Strings = 368, Notes = 432;

    internal static void Run(Action<bool, string> check)
    {
        var legacy = Elf(crypto: false);
        var rebuilt = Elf(crypto: true);
        bool Inspect(byte[] bytes, bool requireElf = true)
        {
            using var image = new MemoryStream(bytes, writable: false);
            return Audio2FaceElfDependencies.RequiresOpenSsl3(image, Digest(bytes), requireElf, default);
        }

        check(!Inspect(legacy) && Inspect(rebuilt), "ELF DT_NEEDED and PT_NOTE distinguish the guarded OpenSSL worker from legacy speech");
        var sentinel = "#!/bin/sh\nexit 0\n"u8.ToArray();
        check(!Inspect(sentinel, requireElf: false), "offline Audio2Face registration accepts an inert non-ELF sentinel without launching it");
        Reject(() => Inspect(sentinel), "ELF dependency metadata", check);
        Reject(() => Inspect(Elf(crypto: true, unsafeRPath: true)), "RPATH", check);
        Reject(() => Inspect(Elf(crypto: true, guard: false)), "OpenSSL mapping guard", check);
        var priorGuard = rebuilt.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(priorGuard.AsSpan(Notes + 24), 1);
        Reject(() => Inspect(priorGuard), "OpenSSL mapping guard", check);
        var futureGuard = rebuilt.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(futureGuard.AsSpan(Notes + 24), 3);
        Reject(() => Inspect(futureGuard), "OpenSSL mapping guard", check);
        var broken = rebuilt.ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(broken.AsSpan(Dynamic + 40), 0x7fff_ffff_ffff_ffff);
        Reject(() => Inspect(broken), "ELF dependency metadata", check);

        using (var rewritten = new RestoreOnDigest(rebuilt, legacy))
            Reject(() => Audio2FaceElfDependencies.RequiresOpenSsl3(rewritten, Digest(rebuilt), requireElf: true, default),
                "ELF dependency metadata", check);
        using (var forgedGuard = new RestoreOnDigest(futureGuard, rebuilt))
            Reject(() => Audio2FaceElfDependencies.RequiresOpenSsl3(forgedGuard, Digest(futureGuard), requireElf: true, default),
                "ELF dependency metadata", check);

        if (PerformanceDirectoryMove.NativePlatformSupported) CheckInstallation(legacy, rebuilt, check);
        if (OperatingSystem.IsLinux()) CheckHeldCrypto(check);
    }

    static void CheckHeldCrypto(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("bubo-held-crypto-fixture-");
        try
        {
            var path = Path.Combine(root.FullName, "libcrypto.so.3");
            byte[] approved = [1, 2, 3];
            File.WriteAllBytes(path, approved);
            using var held = NativePerformanceDirectoryMover.HoldAudio2FaceCrypto(path, Digest(approved), default);
            File.Delete(path);
            File.WriteAllBytes(path, approved);
            using var replaced = NativePerformanceDirectoryMover.HoldAudio2FaceCrypto(path, Digest(approved), default);
            check(held.Identity.Split(':')[2] != replaced.Identity.Split(':')[2],
                "An open admitted OpenSSL descriptor prevents a replacement from reusing the authenticated inode");
            Reject(() => NativePerformanceDirectoryMover.HoldAudio2FaceCrypto(path, Digest([9, 8, 7]), default).Dispose(),
                "inventoried identity", check);
        }
        finally { root.Delete(recursive: true); }
    }

    static void CheckInstallation(byte[] legacy, byte[] rebuilt, Action<bool, string> check)
    {
        const string tools = "tools/audio2face";
        var root = Directory.CreateDirectory(Path.GetFullPath(Path.Combine(".bubo", "a2f-elf", Guid.NewGuid().ToString("N"))));
        try
        {
            FileIdentity Write(string path, byte[] bytes)
            {
                var file = Path.Combine(root.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, bytes);
                return new(path, Digest(bytes));
            }
            FileIdentity Json<T>(string path, T value) => Write(path, JsonSerializer.SerializeToUtf8Bytes(value, Workspace.Json));

            var sdk = Write(tools + "/libaudio2x.so", [0]);
            var solver = Write(tools + "/solver.bin", [1]);
            var model = Json(tools + "/model.json", new
            {
                networkInfoPath = "solver.bin", networkPath = "solver.bin", emotionDatabasePath = "solver.bin",
                modelConfigPath = "solver.bin", modelDataPath = "solver.bin",
                blendshapePaths = new { skin = new { config = "solver.bin", data = "solver.bin" }, tongue = new { config = "solver.bin", data = "solver.bin" } }
            });
            var policy = Json("inputs/media.json", new { fixture = true });
            var sha = new string('a', 64);

            void Verify(byte[] workerBytes, FileIdentity? crypto = null)
            {
                var worker = Write(tools + "/bubo-audio2face", workerBytes);
                FileIdentity[] files = [worker, sdk, solver, model];
                if (crypto is not null) files = [.. files, crypto];
                var context = Json("context.json", new
                {
                    schemaVersion = "bubo-host-context/v1", projectRoot = root.FullName, task = "pcm-elf-fixture",
                    roots = new { state = "state", staging = "staging", mediaState = "media", tools = new[] { tools },
                        inputs = new[] { "inputs" }, outputs = Array.Empty<string>() },
                    policy = new { pipeline = "LOCAL", styleSha256 = policy.Sha256, media = policy,
                        engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = sha, registrySha256 = sha },
                        libraries = Array.Empty<string>() },
                    references = new[] { new { path = policy.Path, policy.Sha256, kind = "policy" } },
                    tools = new[] { new { path = Path.Combine(root.FullName, worker.Path), worker.Sha256, kind = "audio2face" } },
                    budgets = new { timeoutSeconds = 30, maxLogBytes = 32768 }, permissions = new { promotion = false, provisioning = true }
                });
                var host = HostExecutionContext.Load(root.FullName, context.Path);
                var installation = new SpeechInstallation("bubo-audio2face-installation/v1", "1ca0f02535ed774f5dbcd724a31cd486368dc783",
                    "linux-x64", "regression", "fixture", tools, worker, model, files, 16_000);
                new Audio2FaceSpeech(new Workspace(root.FullName, host), host).VerifyExistingInstallation(installation, default);
            }

            Verify(legacy);
            check(true, "legacy Linux Audio2Face installation still verifies without a libcrypto dependency");
            Reject(() => Verify(rebuilt), "OpenSSL 3 runtime library must be inventoried", check);
            var crypto = Write(tools + "/libcrypto.so.3", [42]);
            Verify(rebuilt, crypto);
            check(true, "rebuilt Linux Audio2Face registration verifies its exact inventoried libcrypto bytes without executing a worker");
            _ = Write(crypto.Path, [43]);
            Reject(() => Verify(rebuilt, crypto), "dependency digest or size differs", check);
        }
        finally { root.Delete(recursive: true); }
    }

    static byte[] Elf(bool crypto, bool unsafeRPath = false, bool guard = true)
    {
        var image = new byte[480];
        "\u007fELF\x02\x01\x01"u8.CopyTo(image);
        void W16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset), value);
        void W32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);
        void W64(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(offset), value);
        void Tag(int offset, ulong tag, ulong value) { W64(offset, tag); W64(offset + 8, value); }
        const ulong address = 0x40_0000;
        W16(16, 3); W16(18, 62); W32(20, 1); W64(32, 64); W16(52, 64); W16(54, 56);
        W16(56, crypto && guard ? (ushort)3 : (ushort)2);
        W32(64, 1); W64(80, address); W64(96, (ulong)image.Length);
        W32(120, 2); W64(128, Dynamic); W64(136, address + Dynamic); W64(152, 96);
        Tag(Dynamic, 1, 1); Tag(Dynamic + 16, crypto ? 1UL : 21UL, 15);
        Tag(Dynamic + 32, 5, address + Strings); Tag(Dynamic + 48, 10, 64);
        if (unsafeRPath) Tag(Dynamic + 64, 15, 30);
        "\0libaudio2x.so\0libcrypto.so.3\0/other/lib\0"u8.CopyTo(image.AsSpan(Strings));
        if (crypto && guard)
        {
            W32(176, 4); W64(184, Notes); W64(192, address + Notes); W64(208, 28); W64(224, 4);
            W32(Notes, 9); W32(Notes + 4, 4); W32(Notes + 8, 0xb0a20001); W32(Notes + 24, 2);
            "BUBO-A2F\0"u8.CopyTo(image.AsSpan(Notes + 12));
        }
        return image;
    }

    sealed class RestoreOnDigest(byte[] admitted, byte[] observed) : MemoryStream(observed.ToArray(), writable: true)
    {
        int starts;

        public override long Position
        {
            get => base.Position;
            set
            {
                if (value == 0 && ++starts == 2)
                {
                    base.Position = 0;
                    base.Write(admitted);
                }
                base.Position = value;
            }
        }
    }

    static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    static void Reject(Action action, string message, Action<bool, string> check)
    {
        try { action(); }
        catch (InvalidOperationException error) when (error.Message.Contains(message, StringComparison.Ordinal))
        {
            check(true, "Audio2Face rejects unverified Linux worker metadata or closure: " + message);
            return;
        }
        throw new InvalidOperationException("Expected Linux Audio2Face dependency rejection: " + message);
    }
}
