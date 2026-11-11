namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// Settings for the Workbench's live MOVEX read (<c>WorkbenchLiveRead</c> section). The connection and schemas
/// come from <c>DataSources:Db2</c>, shared with the reports.
/// </summary>
public sealed class WorkbenchLiveReadOptions
{
    public const string SectionName = "WorkbenchLiveRead";

    /// <summary>
    /// Seconds an answer from MOVEX is kept. A few clicks in a row then cost one read; the Refresh button skips
    /// it. 0 turns the memory off. Measured 2026-11-10: a full read of ~6,000 open lines takes about 2 s.
    /// </summary>
    public int CacheSeconds { get; set; } = 60;

    /// <summary>
    /// Seconds one MOVEX query may run. Kept well under the reports' limit because the read retries, and a person
    /// is waiting on the screen.
    /// </summary>
    public int CommandTimeoutSeconds { get; set; } = 30;

    /// <summary>Refuses values that would misbehave: a negative window, or a zero timeout (which means "wait forever").</summary>
    public WorkbenchLiveReadOptions Validated()
    {
        if (CacheSeconds < 0)
            throw new InvalidOperationException($"{SectionName}:CacheSeconds must be 0 or more, not {CacheSeconds}.");
        if (CommandTimeoutSeconds < 1)
            throw new InvalidOperationException(
                $"{SectionName}:CommandTimeoutSeconds must be at least 1, not {CommandTimeoutSeconds}.");
        return this;
    }
}

/// <summary>
/// Stands in for the MOVEX read when it is not configured, so the Workbench still lists its stored rows (marked
/// "MOVEX unavailable") instead of failing to start.
/// </summary>
public sealed class UnconfiguredLivePoLineSource : ILivePoLineSource
{
    public Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(
        string? company, IReadOnlyCollection<PoLineRef> requested, bool refresh = false,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException(
            "The MOVEX read is not configured: set DataSources:Db2:ConnectionString and DataSources:Db2:CompanySchemas.");
}
