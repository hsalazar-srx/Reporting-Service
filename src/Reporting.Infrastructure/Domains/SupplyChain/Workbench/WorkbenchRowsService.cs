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
///  - no OK/NG filter, no card and not "all": one page is read, and MOVEX is asked only about that page's PO lines;
///  - an OK/NG filter, a card or "all": every matching line is read and looked up (one cached read; see
///    <see cref="CachedLivePoLineSource"/>), then filtered and paged in memory (not paged for "all").
///
/// A refresh (the Refresh button) skips the short memory for the lines being looked at and reads MOVEX again.
///
/// If MOVEX cannot be read the stored rows still come back with <see cref="LiveData.Unavailable"/>; the
/// OK/NG filter and the cards that need MOVEX (NG, Awaiting confirmation) then return nothing and say so.
/// </summary>
public sealed class WorkbenchRowsService(
    WorkbenchStore store,
    ILivePoLineSource live,
    IOkNgPolicy policy,
    string? company,
    ILogger<WorkbenchRowsService> logger,
    TimeProvider? time = null,
    PoActionsService? poActions = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <param name="card">Only the lines of this card (see <see cref="Cards"/>); like an OK/NG filter, it reads every line first.</param>
    public async Task<RowsResult> GetRowsAsync(
        SupplyChainCaller caller, LineQuery query, OkNg? okNgFilter, bool refresh = false, Card? card = null,
        CancellationToken cancellationToken = default)
    {
        if (okNgFilter is null && card is null && !query.All)
        {
            var scoped = query with { OwnerCodes = OwnerCodesFor(caller) };
            var page = store.QueryLines(scoped);
            var (found, available) = await LookUpAsync(page.Lines, refresh, cancellationToken).ConfigureAwait(false);
            var joined = page.Lines.Select(l => Join(l, found, available)).ToList();
            return new RowsResult(await WithActionsAsync(query.Division, joined, refresh, cancellationToken).ConfigureAwait(false),
                page.Total, available);
        }

        // The division's open PO actions do not depend on the lines, so they are read while the lines and their PO
        // status are (two MOVEX reads side by side; one after the other made a cold whole list take about 3 s).
        var actions = ReadActionsAsync(query.Division, refresh, cancellationToken);

        // The Gone card is the one place gone lines are wanted whatever the caller asked for.
        var all = await LoadAllAsync(caller, card == Card.Gone ? query with { IncludeGone = true } : query, refresh,
            cancellationToken).ConfigureAwait(false);

        // A filter that needs MOVEX's answer cannot be applied without it, and is not guessed.
        var needsLive = okNgFilter is not null || (card is { } chosen && Cards.NeedsLive(chosen));
        if (needsLive && !all.LiveAvailable) return new RowsResult([], 0, LiveAvailable: false);

        var context = NewCardContext();
        var matching = all.Rows
            .Where(r => card is null || Cards.Matches(card.Value, r, context))
            .Where(r => okNgFilter is null || r.OkNg == okNgFilter)
            .ToList();
        var rows = ListPaging.Take(matching, query.All, query.EffectivePage, query.EffectivePageSize);
        return new RowsResult(Attach(rows, await actions.ConfigureAwait(false)), matching.Count, all.LiveAvailable);
    }

    /// <summary>
    /// Every open PO line's action in the division, or null if there is no action source or it cannot be read: the
    /// actions are extra, not needed to work a line. Never throws, so it can run alongside other reads.
    /// </summary>
    private async Task<IReadOnlyDictionary<PoLineRef, PoActionRow>?> ReadActionsAsync(
        string division, bool refresh, CancellationToken cancellationToken)
    {
        if (poActions is null) return null;
        try
        {
            return await poActions.ForDivisionAsync(division, refresh, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "[WorkbenchRows] Open PO actions could not be read for division {Division}; rows shown without them",
                division);
            return null;
        }
    }

    private static IReadOnlyList<WorkbenchRow> Attach(
        IReadOnlyList<WorkbenchRow> rows, IReadOnlyDictionary<PoLineRef, PoActionRow>? actions) =>
        actions is null
            ? rows
            : rows.Select(r => PoLineRef.TryParse(r.Line.PoLine, out var reference) && actions.TryGetValue(reference, out var action)
                    ? r with { PoAction = action }
                    : r)
                .ToList();

    /// <summary>
    /// Adds the supplier report's action to the shown rows whose PO line is open (one read of the division's open PO
    /// lines, shared through the live cache). Only the page is enriched, so the summary and cards never pay for it.
    /// If the actions cannot be read the rows come back without them: they are extra, not needed to work the line.
    /// </summary>
    private async Task<IReadOnlyList<WorkbenchRow>> WithActionsAsync(
        string division, IReadOnlyList<WorkbenchRow> rows, bool refresh, CancellationToken cancellationToken)
    {
        if (poActions is null) return rows;

        // A page with no PO lines does not need the actions at all.
        if (!rows.Any(r => PoLineRef.TryParse(r.Line.PoLine, out _))) return rows;
        return Attach(rows, await ReadActionsAsync(division, refresh, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Every line the caller may see for the query, joined with MOVEX (one cached read). The query's owner codes
    /// are replaced by the caller's role, so a caller cannot widen their own view.
    /// </summary>
    public async Task<LoadedRows> LoadAllAsync(
        SupplyChainCaller caller, LineQuery query, bool refresh, CancellationToken cancellationToken = default)
    {
        var scoped = query with { OwnerCodes = OwnerCodesFor(caller) };
        var all = store.QueryAllLines(scoped);
        var (found, available) = await LookUpAsync(all.Lines, refresh, cancellationToken).ConfigureAwait(false);
        return new LoadedRows(all.Lines.Select(l => Join(l, found, available)).ToList(), available);
    }

    /// <summary>Today (the server's local date, as the sync uses) and now, for the cards that depend on the date.</summary>
    public CardContext NewCardContext() =>
        new(DateOnly.FromDateTime(_time.GetLocalNow().DateTime), _time.GetUtcNow().UtcDateTime, policy);

    /// <summary>Null = every line. A buyer is limited to their codes, so one with none sees nothing.</summary>
    private static IReadOnlyCollection<string>? OwnerCodesFor(SupplyChainCaller caller) =>
        caller.VisibleBuyerCodes;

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
