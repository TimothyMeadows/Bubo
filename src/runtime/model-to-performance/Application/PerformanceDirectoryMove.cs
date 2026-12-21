using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Bubo.Performance.Application;

public sealed record PerformanceDirectoryIdentity(string Device, string Inode, string BirthtimeUnixNanoseconds);
public sealed record PerformanceDirectoryMove(string Action, string Source, string Destination, PerformanceDirectoryIdentity Identity)
{
    public static bool NativePlatformSupported => SupportsPlatform(OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), RuntimeInformation.ProcessArchitecture);

    internal static bool SupportsPlatform(bool windows, bool linux, Architecture architecture) =>
        windows || linux && architecture is Architecture.X64 or Architecture.Arm64;
}
public sealed record PerformanceDirectoryMoveResult(string Status, string Action, string Source, string Destination,
    PerformanceDirectoryIdentity Identity);

public interface IPerformanceDirectoryMover
{
    bool MoveNoReplace(string source, string destination, PerformanceDirectoryIdentity identity);
}

public sealed partial class PerformanceService
{
    [GeneratedRegex("^assets/models/[a-z0-9][a-z0-9_-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex PublishedDirectory();

    [GeneratedRegex("^assets/models/\\.performance-[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex StagedDirectory();

    [GeneratedRegex("^assets/models/\\.performance-recovery-[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}/output\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RecoveredDirectory();

    PerformanceDirectoryMoveResult MoveDirectory(PerformanceDirectoryMove move, CancellationToken cancellation)
    {
        if (!context.AllowPromotion)
            throw new InvalidOperationException("A protected performance directory move requires explicit promotion authority.");
        PerformanceJson.ValidatePath(move.Source);
        PerformanceJson.ValidatePath(move.Destination);
        var allowed = move.Action switch
        {
            "publish" => StagedDirectory().IsMatch(move.Source) && PublishedDirectory().IsMatch(move.Destination),
            "withdraw" => PublishedDirectory().IsMatch(move.Source) && RecoveredDirectory().IsMatch(move.Destination),
            "restore" => RecoveredDirectory().IsMatch(move.Source) && PublishedDirectory().IsMatch(move.Destination),
            _ => false
        };
        if (!allowed || !ulong.TryParse(move.Identity.Device, NumberStyles.None, CultureInfo.InvariantCulture, out var device)
            || device.ToString(CultureInfo.InvariantCulture) != move.Identity.Device
            || !ulong.TryParse(move.Identity.Inode, NumberStyles.None, CultureInfo.InvariantCulture, out var inode)
            || inode == 0 || inode.ToString(CultureInfo.InvariantCulture) != move.Identity.Inode
            || !long.TryParse(move.Identity.BirthtimeUnixNanoseconds, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var birth)
            || birth.ToString(CultureInfo.InvariantCulture) != move.Identity.BirthtimeUnixNanoseconds)
            throw new InvalidOperationException("Performance directory move has an invalid action, path scope or physical identity.");
        var mover = directoryMover ?? throw new PlatformNotSupportedException("No protected no-replace directory mover is configured.");
        var source = context.ResolveOutputDirectoryMovePath(move.Source);
        var destination = context.ResolveOutputDirectoryMovePath(move.Destination);
        context.ValidateFresh();
        cancellation.ThrowIfCancellationRequested();
        var moved = mover.MoveNoReplace(source, destination, move.Identity);
        return new PerformanceDirectoryMoveResult(moved ? "moved" : "destination-exists", move.Action, move.Source, move.Destination, move.Identity);
    }
}
