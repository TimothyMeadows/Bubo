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
        var root = Path.Combine(Environment.CurrentDirectory, ".bubo", "directory-move-fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        check(PerformanceDirectoryMove.SupportsPlatform(false, true, Architecture.X64)
            && PerformanceDirectoryMove.SupportsPlatform(false, true, Architecture.Arm64)
            && !PerformanceDirectoryMove.SupportsPlatform(false, true, Architecture.X86)
            && !PerformanceDirectoryMove.SupportsPlatform(false, false, Architecture.Arm64),
            "native directory move capabilities distinguish supported Linux architectures and unavailable hosts");
        if (!PerformanceDirectoryMove.NativePlatformSupported)
        {
            CheckUnavailable(root, check);
            return;
        }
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
            await Reject(() => Run(publish, scope: "unrelated", staging: "assets/models"), "host-declared output roots");
            await Reject(() => Run(publish, scope: live, staging: "assets/models"), "host-declared output roots");
            await Reject(() => Run(publish, scope: staged, staging: "assets/models"), "host-declared output roots");
            check(Directory.Exists(workspace.Resolve(staged)) && Directory.Exists(workspace.Resolve(live)),
                "neither endpoint may rely on generic staging write scope to authorize a publication move");
            foreach (var kind in new[] { "context", "evidence", "tool", "tool-root", "input-root" })
            {
                foreach (var protectSource in new[] { true, false })
                {
                    var scopedSource = "assets/models/.performance-" + Guid.NewGuid();
                    var scopedDestination = "assets/models/checked-" + Guid.NewGuid();
                    Directory.CreateDirectory(workspace.ResolveWrite(scopedSource));
                    var scopedOwner = NativePerformanceDirectoryMover.Inspect(workspace.Resolve(scopedSource));
                    var scopedMove = publish with { Source = scopedSource, Destination = scopedDestination, Identity = scopedOwner };
                    var parent = protectSource ? scopedSource : scopedDestination;
                    await Reject(() => Run(scopedMove, protectedEntry: (kind, parent)), "overlaps protected host context");
                    check(NativePerformanceDirectoryMover.Inspect(workspace.Resolve(scopedSource)) == scopedOwner,
                        $"publication refuses a nested protected {kind} at the {(protectSource ? "source" : "destination")}");
                }
            }
            await Reject(() => Run(publish with { Destination = "assets/private/outside" }), "invalid action, path scope or physical identity");
            var stale = false;
            try { await Run(publish with { Identity = owner with { Inode = occupant.Inode } }); }
            catch (IOException error) when (error.Message.Contains("exact protected physical identity", StringComparison.Ordinal))
            { stale = true; }
            check(stale, "publication rejects a stale physical source identifier");
            var birthtime = long.Parse(owner.BirthtimeUnixNanoseconds, System.Globalization.CultureInfo.InvariantCulture);
            var wrongBirthtime = (birthtime + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            stale = false;
            try { await Run(publish with { Identity = owner with { BirthtimeUnixNanoseconds = wrongBirthtime } }); }
            catch (IOException error) when (error.Message.Contains("exact protected physical identity", StringComparison.Ordinal))
            { stale = true; }
            check(stale && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(staged)) == owner
                && NativePerformanceDirectoryMover.Inspect(workspace.Resolve(live)) == occupant,
                "publication rejects a different birthtime even when device and inode still match");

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
                CheckWindowsLookupRace(root, includeChild: true, check);
                CheckWindowsLookupRace(root, includeChild: false, check);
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
                foreach (var kind in new[] { "directory", "regular", "link" }) CheckLinuxDestinationSwap(root, kind, sourceOccupied: false, check);
                CheckLinuxDestinationSwap(root, "regular", sourceOccupied: true, check);
                foreach (var kind in new[] { "regular", "link", "directory" }) CheckLinuxSourceSwap(root, kind, check);
                foreach (var relocateSource in new[] { false, true })
                {
                    CheckLinuxParentRelocation(root, relocateSource, afterRename: false, occupyOldSource: false, symlink: false, check);
                    CheckLinuxParentRelocation(root, relocateSource, afterRename: true, occupyOldSource: false, symlink: false, check);
                }
                CheckLinuxParentRelocation(root, relocateSource: false, afterRename: false, occupyOldSource: false, symlink: true, check);
                CheckLinuxParentRelocation(root, relocateSource: false, afterRename: true, occupyOldSource: true, symlink: false, check);
            }
        }
        finally { Directory.Delete(root, recursive: true); }

        async Task<string> Run(PerformanceDirectoryMove move, bool allowed = true, string scope = "assets/models", string staging = "staging",
            (string Kind, string Parent)? protectedEntry = null)
        {
            var id = Guid.NewGuid().ToString("N");
            var request = PerformanceJson.Write(workspace, "inputs/" + id + ".json", new PerformanceRequest(
                "bubo-performance-request/v1", id, "move-directory", DirectoryMove: move));
            var contextLocation = "inputs/" + id + "-host.json";
            var references = new List<object> { new { policy.Path, policy.Sha256, kind = "policy" }, new { request.Path, request.Sha256, kind = "input" } };
            var tools = new List<object>();
            var inputRoots = new List<string> { "inputs" };
            var toolRoots = new List<string>();
            if (protectedEntry is { } entry)
            {
                var child = entry.Parent + "/protected";
                if (entry.Kind is "context" or "evidence" or "tool")
                    Directory.CreateDirectory(workspace.ResolveWrite(entry.Parent));
                switch (entry.Kind)
                {
                    case "context": contextLocation = child + ".json"; break;
                    case "evidence":
                        var evidence = PerformanceJson.Write(workspace, child + ".json", new { exact = true });
                        references.Add(new { evidence.Path, evidence.Sha256, kind = "review" });
                        break;
                    case "tool":
                        var tool = PerformanceJson.Write(workspace, child + ".json", new { exact = true });
                        tools.Add(new { path = workspace.Resolve(tool.Path), tool.Sha256, kind = "tool" });
                        break;
                    case "input-root": inputRoots.Add(child); break;
                    case "tool-root": toolRoots.Add(child); break;
                }
            }
            var contextPath = PerformanceJson.Write(workspace, contextLocation, new
            {
                schemaVersion = "bubo-host-context/v1", projectRoot = root, task = "perform-move",
                roots = new { state = "state", staging, tools = toolRoots, inputs = inputRoots, outputs = new[] { scope } },
                policy = new { pipeline = "BLENDER", styleSha256 = policy.Sha256, libraries = Array.Empty<string>(),
                    engine = new { effectiveEngine = "THREEJS", selectionSource = "default", definitionSha256 = new string('a', 64),
                        registrySha256 = new string('b', 64) } },
                references, tools, budgets = new { timeoutSeconds = 30, maxLogBytes = 8192 },
                permissions = new { provisioning = false, promotion = allowed }
            });
            var context = Bubo.Host.HostExecutionContext.Load(root, contextPath.Path);
            if (protectedEntry is { } nested)
                _ = context.ResolveWritePath(nested.Parent);
            var execution = await new PerformanceService(new Workspace(root, context), context, new string('c', 64),
                null!, null!, null!, mover).Execute("move-directory", request.Path, default);
            return ((PerformanceDirectoryMoveResult)execution.Data).Status;
        }
    }

    static void CheckUnavailable(string root, Action<bool, string> check)
    {
        var source = Path.Combine(root, "source");
        var destination = Path.Combine(root, "destination");
        Directory.CreateDirectory(source);
        var origin = Path.Combine(source, "owned.txt");
        File.WriteAllText(origin, "unchanged");
        try
        {
            var unsupported = false;
            try { _ = new NativePerformanceDirectoryMover().MoveNoReplace(source, destination, new("1", "1", "1")); }
            catch (PlatformNotSupportedException) { unsupported = true; }
            check(unsupported && File.ReadAllText(origin) == "unchanged" && !Directory.Exists(destination),
                "an unsupported native platform refuses the move without mutating either path");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    static void CheckWindowsLookupRace(string root, bool includeChild, Action<bool, string> check)
    {
        var scope = Path.Combine(root, includeChild ? "ancestor-reparse" : "source-reparse");
        var verified = Path.Combine(scope, "verified");
        var child = Path.Combine(verified, "child");
        var source = includeChild ? Path.Combine(child, "source") : child;
        var outside = Path.Combine(scope, "outside");
        var movedChild = Path.Combine(outside, "child");
        var movedSource = includeChild ? Path.Combine(movedChild, "source") : movedChild;
        var destination = Path.Combine(scope, "destination");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(outside);
        var identity = NativePerformanceDirectoryMover.Inspect(source);
        var attached = false;
        var redirected = false;
        var refused = false;
        var mover = new NativePerformanceDirectoryMover(beforeWindowsChildOpen: path =>
        {
            if (attached || !StringComparer.OrdinalIgnoreCase.Equals(path, child)) return;
            Directory.Move(child, movedChild);
            SetJunction(verified, outside);
            attached = true;
            redirected = Directory.Exists(source);
        });
        try { _ = mover.MoveNoReplace(source, destination, identity); }
        catch (IOException) when (attached) { refused = true; }
        finally { if (attached) SetJunction(verified, null); }
        check(refused && redirected && !Directory.Exists(destination) && NativePerformanceDirectoryMover.Inspect(movedSource) == identity,
            includeChild ? "Windows child lookup rejects a junction inserted after opening its verified parent"
                : "Windows source lookup rejects a junction inserted after opening its verified parent");
    }

    static void CheckLinuxSourceSwap(string root, string kind, Action<bool, string> check)
    {
        var scope = Path.Combine(root, "before-rename-" + kind);
        var source = Path.Combine(scope, "source");
        var destination = Path.Combine(scope, "destination");
        var displaced = Path.Combine(scope, "original");
        Directory.CreateDirectory(source);
        var identity = NativePerformanceDirectoryMover.Inspect(source);
        var mover = new NativePerformanceDirectoryMover(beforeLinuxRename: () =>
        {
            Directory.Move(source, displaced);
            PlaceLinuxReplacement(kind, source, displaced);
        });
        var rejected = false;
        try { _ = mover.MoveNoReplace(source, destination, identity); }
        catch (IOException error)
        {
            rejected = error.Message.Contains("source identity changed before the rename", StringComparison.Ordinal);
        }
        check(rejected && !File.Exists(destination) && !Directory.Exists(destination) && LinuxReplacementPreserved(kind, source)
            && NativePerformanceDirectoryMover.Inspect(displaced) == identity,
            "Linux detects and preserves a concurrent " + kind + " replacing the pre-verified move source");
    }

    static void CheckLinuxDestinationSwap(string root, string kind, bool sourceOccupied, Action<bool, string> check)
    {
        var scope = Path.Combine(root, "after-rename-" + kind + (sourceOccupied ? "-occupied" : ""));
        var source = Path.Combine(scope, "source");
        var destination = Path.Combine(scope, "destination");
        var displaced = Path.Combine(scope, "original");
        Directory.CreateDirectory(source);
        var identity = NativePerformanceDirectoryMover.Inspect(source);
        var mover = new NativePerformanceDirectoryMover(afterLinuxRename: () =>
        {
            Directory.Move(destination, displaced);
            PlaceLinuxReplacement(kind, destination, displaced);
            if (sourceOccupied) File.WriteAllText(source, "new occupant bytes");
        });
        var rejected = false;
        try { _ = mover.MoveNoReplace(source, destination, identity); }
        catch (IOException) { rejected = true; }
        var sourcePreserved = sourceOccupied
            ? File.Exists(source) && File.ReadAllText(source) == "new occupant bytes"
            : !File.Exists(source) && !Directory.Exists(source);
        check(rejected && sourcePreserved && LinuxReplacementPreserved(kind, destination)
            && NativePerformanceDirectoryMover.Inspect(displaced) == identity,
            $"Linux leaves a post-rename {kind} replacement at its destination with the source {(sourceOccupied ? "occupied" : "vacant")}");
    }

    static void CheckLinuxParentRelocation(string root, bool relocateSource, bool afterRename, bool occupyOldSource, bool symlink,
        Action<bool, string> check)
    {
        var scope = Path.Combine(root, "relocation-" + Guid.NewGuid());
        var sourceParent = Path.Combine(scope, "source");
        var destinationParent = Path.Combine(scope, "destination");
        var source = Path.Combine(sourceParent, "candidate");
        var destination = Path.Combine(destinationParent, "candidate");
        var relocatedParent = relocateSource ? sourceParent : destinationParent;
        var relocatedChild = relocateSource ? source : destination;
        var displaced = Path.Combine(scope, "displaced");
        var displacedChild = Path.Combine(displaced, "candidate");
        var originalSource = relocateSource ? displacedChild : source;
        var originalDestination = relocateSource ? destination : displacedChild;
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destinationParent);
        var identity = NativePerformanceDirectoryMover.Inspect(source);
        var mover = new NativePerformanceDirectoryMover(beforeLinuxRename: afterRename ? null : Relocate,
            afterLinuxRename: afterRename ? Relocate : null);
        var rejected = false;
        try { _ = mover.MoveNoReplace(source, destination, identity); }
        catch (IOException error) when (error.Message.Contains(afterRename ? "parent changed after" : "parent changed before", StringComparison.Ordinal))
        {
            rejected = !afterRename || error.Message.Contains(occupyOldSource ? "No publication was confirmed" : "exact moved entry", StringComparison.Ordinal);
        }
        var expectedLocation = occupyOldSource ? originalDestination : originalSource;
        var preserved = symlink ? (File.GetAttributes(relocatedParent) & FileAttributes.ReparsePoint) != 0
            : File.ReadAllText(relocatedChild) == "competing parent occupant";
        check(rejected && preserved && NativePerformanceDirectoryMover.Inspect(expectedLocation) == identity
            && (occupyOldSource ? File.ReadAllText(originalSource) == "competing source occupant" : !Directory.Exists(originalDestination)),
            $"Linux refuses a {(relocateSource ? "source" : "destination")} parent relocated {(afterRename ? "after" : "before")} the syscall and preserves all occupants");

        void Relocate()
        {
            Directory.Move(relocatedParent, displaced);
            if (symlink) Directory.CreateSymbolicLink(relocatedParent, displaced);
            else
            {
                Directory.CreateDirectory(relocatedParent);
                File.WriteAllText(relocatedChild, "competing parent occupant");
            }
            if (occupyOldSource) File.WriteAllText(originalSource, "competing source occupant");
        }
    }

    static void PlaceLinuxReplacement(string kind, string location, string displaced)
    {
        if (kind == "link") Directory.CreateSymbolicLink(location, displaced);
        else if (kind == "directory")
        {
            Directory.CreateDirectory(location);
            File.WriteAllText(Path.Combine(location, "marker"), "foreign directory bytes");
        }
        else File.WriteAllText(location, "foreign fixture bytes");
    }

    static bool LinuxReplacementPreserved(string kind, string location) => kind switch
    {
        "link" => (File.GetAttributes(location) & FileAttributes.ReparsePoint) != 0,
        "directory" => File.Exists(Path.Combine(location, "marker"))
            && File.ReadAllText(Path.Combine(location, "marker")) == "foreign directory bytes",
        _ => File.ReadAllText(location) == "foreign fixture bytes"
    };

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

    internal static void SetJunction(string directory, string? target)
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
