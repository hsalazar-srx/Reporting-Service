using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// The Workbench list: stored MSP lines (<see cref="WorkbenchStore"/>) joined with the PO status and ETA MOVEX
/// holds now (<see cref="ILivePoLineSource"/>), with OK/NG worked out by <see cref="IOkNgPolicy"/>.
///
/// Which lines a person sees comes from their role (<see cref="SupplyChainPermissions"/>); any owner codes in the
/// query are replaced, so a caller cannot widen their own view.
///
/// Two paths, because MOVEX data cannot be filtered in SQLite:
///  - no OK/NG filter: one page is read, and MOVEX is asked only about that page's PO lines;
///  - an OK/NG filter: every matching line is read and looked up (one cached read; see
///    <see cref="CachedLivePoLineSource"/>), then filtered and paged in memory.
///
/// A refresh (the Refresh button) skips the short memory for the lines being looked at and reads MOVEX again.
///
/// If MOVEX cannot be read the stored rows still come back with <see cref="LiveData.Unavailable"/>; the
/// OK/NG filter, which needs the ETA, then returns nothing and says so.
/// </summary>
public sealed class WorkbenchRowsService(
    WorkbenchStore store,
    ILivePoLineSource live,
    IOkNgPolicy policy,
    string? company,
    ILogger<WorkbenchRowsService> logger)
{
    public async Task<RowsResult> GetRowsAsync(
        SupplyChainCaller caller, LineQuery query, OkNg? okNgFilter, bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        var scoped = query with { OwnerCodes = OwnerCodesFor(caller) };

        if (okNgFilter is null)
        {
            var page = store.QueryLines(scoped);
            var (found, available) = await LookUpAsync(page.Lines, refresh, cancellationToken).ConfigureAwait(false);
            return new RowsResult(page.Lines.Select(l => Join(l, found, available)).ToList(), page.Total, available);
        }

        var all = store.QueryAllLines(scoped);
        var (foundAll, availableAll) = await LookUpAsync(all.Lines, refresh, cancellationToken).ConfigureAwait(false);
        if (!availableAll) return new RowsResult([], 0, LiveAvailable: false);

        var matching = all.Lines.Select(l => Join(l, foundAll, availableAll)).Where(r => r.OkNg == okNgFilter).ToList();
        var rows = matching.Skip((scoped.EffectivePage - 1) * scoped.EffectivePageSize).Take(scoped.EffectivePageSize).ToList();
        return new RowsResult(rows, matching.Count, LiveAvailable: true);
    }

    /// <summary>Null = every line. A buyer is limited to their codes, so one with none sees nothing.</summary>
    private static IReadOnlyCollection<string>? OwnerCodesFor(SupplyChainCaller caller) =>
        SupplyChainPermissions.For(caller.Role).Sees == LineScope.All ? null : caller.BuyerCodes;

    private async Task<(IReadOnlyDictionary<PoLineRef, LivePoLine> Found, bool Available)> LookUpAsync(
        IEnumerable<WorkbenchLine> lines, bool refresh, CancellationToken cancellationToken)
    {
        var references = lines
            .Select(l => PoLineRef.TryParse(l.PoLine, out var reference) ? (PoLineRef?)reference : null)
            .Where(r => r is not null).Select(r => r!.Value).Distinct().ToList();

        if (references.Count == 0) return (new Dictionary<PoLineRef, LivePoLine>(), true);

        try
        {
            return (await live.GetAsync(company, references, refresh, cancellationToken).ConfigureAwait(false), true);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // MOVEX being slow or down must not take the Workbench down: the stored rows are still worth showing.
            logger.LogWarning(e, "[WorkbenchRows] MOVEX could not be read for {Count} PO lines; showing stored rows only",
                references.Count);
            return (new Dictionary<PoLineRef, LivePoLine>(), false);
        }
    }

    private WorkbenchRow Join(WorkbenchLine line, IReadOnlyDictionary<PoLineRef, LivePoLine> found, bool available)
    {
        if (!PoLineRef.TryParse(line.PoLine, out var reference))
            return Row(line, LiveData.None, null);

        if (!available)
            return Row(line, LiveData.Unavailable, null);

        return found.TryGetValue(reference, out var po)
            ? Row(line, LiveData.Found, po)
            : Row(line, LiveData.NotInMovex, null);
    }

    private WorkbenchRow Row(WorkbenchLine line, LiveData state, LivePoLine? po)
    {
        var eta = po?.Eta(policy);
        var okNg = state == LiveData.Unavailable
            ? KnownWithoutEta(line)
            : policy.Evaluate(line.Entry.Category, eta, line.MoStartDate);

        return new WorkbenchRow(line, state, po?.StatusLow, eta, po is null ? null : Day(po.RequestedDate), okNg);
    }

    /// <summary>Without MOVEX only a line in the OK category is known (it needs no ETA); any other is unknown.</summary>
    private OkNg? KnownWithoutEta(WorkbenchLine line) =>
        policy.Evaluate(line.Entry.Category, eta: null, moStart: null) == OkNg.Ok ? OkNg.Ok : null;

    private static DateOnly? Day(int yyyymmdd) =>
        yyyymmdd > 0 && DateOnly.TryParseExact(yyyymmdd.ToString("D8", CultureInfo.InvariantCulture), "yyyyMMdd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
}
