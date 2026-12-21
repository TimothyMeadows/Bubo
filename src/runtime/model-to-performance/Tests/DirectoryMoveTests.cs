using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Bubo.Performance.Application;
using Bubo.Performance.Infrastructure;
using Hephaera.AssetProduction;
using Microsoft.Win32.SafeHandles;

internal static class DirectoryMoveTests
{
    internal static async Task Run(Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Environment.CurrentDirectory, ".bubo", "directory-move-fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "inputs"));
        var workspace = new Workspace(root);
        const string live = "assets/models/line";
        var staged = "assets/models/.performance-" + Guid.NewGuid();
        var recovered = "assets/models/.performance-recovery-" + Guid.NewGuid() + "/output";
        Directory.CreateDirectory(workspace.ResolveWrite(staged));
        Directory.CreateDirectory(workspace.ResolveWrite(live));
        Directory.CreateDirectory(Path.GetDirectoryName(workspace.ResolveWrite(recovered))!);
        File.WriteAllText(workspace.ResolveWrite(staged + "/bundle"), "portable fixture");
        var owner = NativePerformanceDirectoryMover.Inspect(workspace.Resolve(staged));
        var occupant = NativePerformanceDirectoryMover.Inspect(workspace.Resolve(live));
        var publish = new PerformanceDirectoryMove("publish", staged, live, owner);
        var mover = new NativePerformanceDirectoryMover();
        var policy = PerformanceJson.Write(workspace, "inputs/policy.json", new { fixture = true });
        try
        {
            await Reject(() => Run(publish, allowed: false), "requires explicit promotion authority");
            await Reject(() => Run(publish, scope: "unrelated"), "writable roots");
            await Reject(() => Run(publish with { Destination = "assets/private/outside" }), "invalid action, path scope or physical identity");
            var stale = false;
            try { await Run(publish with { Identity = owner with { Inode = occupant.Inode } }); }
            catch (IOException error) when (error.Message.Contains("exact protected physical identity", StringComparison.Ordinal))
            { stale = true; }
            check(stale, "publication rejects a stale physical source identifier");

            check(await Run(publish) == "destination-exists"
                && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(live)) == occupant
                && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(staged)) == owner,
                "actual native publication preserves an occupied empty directory and the staged source");
            Directory.Delete(workspace.Resolve(live));
            check(await Run(publish) == "moved" && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(live)) == owner
                && !Directory.Exists(workspace.Resolve(staged)), "actual native publication preserves the pre-admitted directory inode");

            check(await Run(new PerformanceDirectoryMove("withdraw", live, recovered, owner)) == "moved"
                && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(recovered)) == owner, "native withdrawal moves the exact protected directory");
            Directory.CreateDirectory(workspace.ResolveWrite(live));
            var second = NativePerformanceDirectoryMover.Inspect(workspace.Resolve(live));
            var restore = new PerformanceDirectoryMove("restore", recovered, live, owner);
            check(await Run(restore) == "destination-exists" && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(live)) == second
                && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(recovered)) == owner,
                "actual native restoration cannot replace a newly occupied empty directory");
            Directory.Delete(workspace.Resolve(live));
            check(await Run(restore) == "moved" && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(live)) == owner,
                "actual native restoration preserves the original physical identity at a vacant destination");
            if (OperatingSystem.IsWindows())
            {
                var rejectedParents = 0;
                var guarded = new NativePerformanceDirectoryMover(() =>
                {
                    foreach (var ancestor in new[] { "assets/models", Path.GetDirectoryName(recovered)!.Replace('\\', '/') })
                    {
                        try { Directory.Move(workspace.Resolve(ancestor), workspace.Resolve(ancestor + "-unowned")); }
                        catch (IOException) { rejectedParents++; }
                    }
                });
                check(guarded.MoveNoReplace(workspace.Resolve(live), workspace.Resolve(recovered), owner)
                    && rejectedParents == 2 && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(recovered)) == owner,
                    "Windows leases both directory ancestries against replacement through the actual no-replace rename");
                check(mover.MoveNoReplace(workspace.Resolve(recovered), workspace.Resolve(live), owner),
                    "Windows parent-handle-relative restoration leaves the withdrawal parent empty for the reparse fixture");
                CheckWindowsReparseRace(workspace, live, recovered, owner, check);
            }
            else if (OperatingSystem.IsLinux())
            {
                var realRoot = workspace.Resolve("assets/models");
                var alias = Path.Combine(root, "linked-move-parent");
                Directory.CreateSymbolicLink(alias, realRoot);
                var refused = 0;
                foreach (var paths in new[]
                {
                    (Path.Combine(alias, "line"), workspace.Resolve(recovered)),
                    (workspace.Resolve(live), Path.Combine(alias, "junction-target"))
                })
                {
                    try { _ = mover.MoveNoReplace(paths.Item1, paths.Item2, owner); }
                    catch (IOException error) when (error.Message.Contains("link or non-directory entry", StringComparison.Ordinal)) { refused++; }
                }
                check(refused == 2 && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(live)) == owner
                    && !Directory.Exists(Path.Combine(realRoot, "junction-target")),
                    "Linux native source and destination ancestor opens reject actual symbolic links without moving a directory");
            }
        }
        finally { Directory.Delete(root, recursive: true); }

        async Task<string> Run(PerformanceDirectoryMove move, bool allowed = true, string scope = "assets/models")
        {
            var id = Guid.NewGuid().ToString("N");
            var request = PerformanceJson.Write(workspace, "inputs/" + id + ".json", new PerformanceRequest(
                "bubo-performance-request/v1", id, "move-directory", DirectoryMove: move));
            var contextPath = PerformanceJson.Write(workspace, "inputs/" + id + "-host.json", new
            {
                schemaVersion = "bubo-host-context/v1", projectRoot = root, task = "perform-move",
                roots = new { state = "state", staging = "staging", tools = Array.Empty<string>(), inputs = new[] { "inputs" }, outputs = new[] { scope } },
                policy = new { pipeline = "BLENDER", styleSha256 = policy.Sha256, libraries = Array.Empty<string>(),
                    engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = new string('a', 64),
                        registrySha256 = new string('b', 64) } },
                references = new[] { new { policy.Path, policy.Sha256, kind = "policy" }, new { request.Path, request.Sha256, kind = "input" } },
                tools = Array.Empty<object>(), budgets = new { timeoutSeconds = 30, maxLogBytes = 8192 },
                permissions = new { provisioning = false, promotion = allowed }
            });
            var context = Bubo.Host.HostExecutionContext.Load(root, contextPath.Path);
            var execution = await new PerformanceService(new Workspace(root, context), context, new string('c', 64),
                null!, null!, null!, mover).Execute("move-directory", request.Path, default);
            return ((PerformanceDirectoryMoveResult)execution.Data).Status;
        }
    }

    static void CheckWindowsReparseRace(Workspace workspace, string live, string recovered,
        PerformanceDirectoryIdentity owner, Action<bool, string> check)
    {
        var source = workspace.Resolve(live);
        var destination = workspace.Resolve(recovered);
        var parent = Path.GetDirectoryName(destination)!;
        var elsewhere = workspace.ResolveWrite("unrelated-destination");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "outside-marker"), "fixture with no publication authority");
        var attached = false;
        var ordinaryLookupWasRedirected = false;
        var mover = new NativePerformanceDirectoryMover(() =>
        {
            SetJunction(parent, elsewhere);
            attached = true;
            ordinaryLookupWasRedirected = File.Exists(Path.Combine(parent, "outside-marker"));
        });
        try { _ = mover.MoveNoReplace(source, destination, owner); }
        catch (IOException) when (attached) { }
        finally { if (attached) SetJunction(parent, null); }

        var recoverable = Directory.Exists(source) ? source : destination;
        check(attached && ordinaryLookupWasRedirected && !Directory.Exists(Path.Combine(elsewhere, "output"))
            && NativePerformanceDirectoryMover.Inspect(recoverable) == owner,
            "Windows handle-relative rename cannot follow a junction attached to the destination parent after its verification");
    }

    static void SetJunction(string directory, string? target)
    {
        const uint genericWrite = 0x40000000, shareReadWriteDelete = 7, openExisting = 3;
        const uint openReparsePointAndDirectory = 0x02200000, setReparsePoint = 0x000900a4, deleteReparsePoint = 0x000900ac;
        using var handle = OpenJunctionFixture(directory, genericWrite, shareReadWriteDelete, IntPtr.Zero, openExisting,
            openReparsePointAndDirectory, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("Cannot open the synthetic Windows junction fixture (" + Marshal.GetLastPInvokeError() + ").");
        var data = new byte[8];
        if (target is not null)
        {
            var substitution = Encoding.Unicode.GetBytes("\\??\\" + target);
            var printName = Encoding.Unicode.GetBytes(target);
            data = new byte[16 + substitution.Length + printName.Length + 4];
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), checked((ushort)(data.Length - 8)));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), checked((ushort)substitution.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), checked((ushort)(substitution.Length + 2)));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), checked((ushort)printName.Length));
            substitution.CopyTo(data, 16);
            printName.CopyTo(data, 16 + substitution.Length + 2);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xa0000003); // IO_REPARSE_TAG_MOUNT_POINT
        if (!DeviceIoControl(handle, target is null ? deleteReparsePoint : setReparsePoint, data, data.Length,
            IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new IOException("Cannot change the synthetic Windows junction fixture (" + Marshal.GetLastPInvokeError() + ").");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle OpenJunctionFixture(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, int inputBytes,
        IntPtr output, int outputBytes, out uint returned, IntPtr overlapped);

    static async Task Reject(Func<Task<string>> execution, string expected)
    {
        try { _ = await execution(); }
        catch (InvalidOperationException error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected protected directory move rejection: " + expected);
    }
}
