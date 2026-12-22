internal sealed class ProviderReceiptFixture(Func<string?> attemptDirectory, string scenario)
{
    internal const string Incomplete = "incomplete-receipt";
    internal const string UnavailableClaim = "unavailable-claim";
    internal const string ClaimFailure = "The fixture storage could not reopen the reservation after receipt publication.";

    internal int PendingReads { get; private set; }
    internal int PublishedReads { get; private set; }
    internal int PublishedClaimReads { get; private set; }

    internal Stream Open(string path)
    {
        if (attemptDirectory() is { } attempt)
        {
            var published = Path.Combine(attempt, "receipt.json");
            if (path == Path.Combine(attempt, "receipt.pending.json"))
            {
                PendingReads++;
                if (scenario == Incomplete)
                {
                    using var incomplete = File.OpenWrite(path);
                    incomplete.SetLength(0);
                }
            }
            else if (path == published) PublishedReads++;
            else if (Path.GetFileName(path).StartsWith("claim-", StringComparison.Ordinal) && File.Exists(published))
            {
                PublishedClaimReads++;
                if (scenario == UnavailableClaim) throw new IOException(ClaimFailure);
            }
        }
        return File.OpenRead(path);
    }
}
