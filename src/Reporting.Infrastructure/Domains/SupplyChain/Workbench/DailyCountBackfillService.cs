namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// Lets one backfill run at a time. A second call while one is running is turned away rather than queued: each call
/// reads files over the network, and two reading the same days would only repeat the work.
/// <paramref name="run"/> does the work, including connecting to the share (see Program.cs).
/// </summary>
public sealed class DailyCountBackfillService(Func<string, int, bool, int, BackfillReport> run)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The report, or null when another backfill is already running.</summary>
    public BackfillReport? TryRun(string division, int weeks, bool dryRun, int maxFiles)
    {
        if (!_gate.Wait(0)) return null;
        try
        {
            return run(division, weeks, dryRun, maxFiles);
        }
        finally
        {
            _gate.Release();
        }
    }
}
