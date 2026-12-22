using Bubo.Performance.Domain;
using Hephaera.AssetProduction;

namespace Bubo.Performance.Application;

public interface IPreparedCaptureCompletionStore
{
    IPreparedCaptureCompletionMarker Stage(string destination, ReadOnlySpan<byte> bytes);
    IPreparedCaptureFileSet HoldFiles(IReadOnlyList<string> paths);
}

public interface IPreparedCaptureFileSet : IDisposable
{
    void VerifyCurrent();
}

public interface IPreparedCaptureCompletionMarker : IDisposable
{
    string? StagedPath { get; }
    void VerifyStaged(CancellationToken cancellation);
    void Publish();
    void VerifyPublished(CancellationToken cancellation);
    void Retire();
}

internal static class PreparedCaptureCompletion
{
    internal enum Checkpoint { Staged, Verified, Published }

    internal static void WritePrivate(string path, byte[] bytes)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    internal static FileIdentity Publish(Workspace workspace, string attempt, IPreparedCaptureCompletionStore store,
        byte[] receipt, Action verifyOutputs, Action checkAuthority, Action checkConsent, CancellationToken cancellation,
        Action<Checkpoint, string>? checkpoint = null, Func<IPreparedCaptureFileSet>? holdFiles = null)
    {
        VerifyCandidate();
        var result = new FileIdentity(attempt + "/completed.json", PerformanceJson.Hash(receipt));
        var complete = workspace.ResolveWrite(result.Path);
        using var marker = store.Stage(complete, receipt);
        try
        {
            checkpoint?.Invoke(Checkpoint.Staged, marker.StagedPath ?? complete);
            VerifyCandidate(() => marker.VerifyStaged(cancellation));
            checkpoint?.Invoke(Checkpoint.Verified, marker.StagedPath ?? complete);
            cancellation.ThrowIfCancellationRequested();
            marker.Publish();
            checkpoint?.Invoke(Checkpoint.Published, complete);
            VerifyCandidate(() => marker.VerifyPublished(cancellation));
            return result;
        }
        catch (Exception failure)
        {
            try { marker.Retire(); }
            catch (Exception retirement)
            {
                throw new IOException("The rejected capture completion could not be safely retired.",
                    new AggregateException(failure, retirement));
            }
            throw;
        }

        void VerifyCandidate(Action? verifyMarker = null)
        {
            cancellation.ThrowIfCancellationRequested();
            using var held = holdFiles?.Invoke();
            checkAuthority();
            verifyOutputs();
            checkConsent();
            held?.VerifyCurrent();
            verifyMarker?.Invoke();
            cancellation.ThrowIfCancellationRequested();
        }
    }
}
