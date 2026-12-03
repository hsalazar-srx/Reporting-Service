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
///
/// Two corrections to the morning file (2026-12-03): a PO line cancelled in MOVEX is NG and back in No PO, and a No PO
/// line shows the PO raised for its item since the file (<see cref="SinceFile"/>), from the division's open PO lines.
/// If those cannot be read the file's view stands and <see cref="RowsResult.NewPosChecked"/> says so.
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
            var (rows, available, newPosChecked) = await JoinAsync(query.Division, page.Lines, refresh, cancellationToken)
                .ConfigureAwait(false);
            return new RowsResult(rows, page.Total, available, newPosChecked);
        }

        // The Gone card is the one place gone lines are wanted whatever the caller asked for.
        var all = await LoadAllAsync(caller, card == Card.Gone ? query with { IncludeGone = true } : query, refresh,
            cancellationToken).ConfigureAwait(false);

        // A filter that needs MOVEX's answer cannot be applied without it, and is not guessed.
        var needsLive = okNgFilter is not null || (card is { } chosen && Cards.NeedsLive(chosen));
        if (needsLive && !all.LiveAvailable) return new RowsResult([], 0, LiveAvailable: false, all.NewPosChecked);

        var context = NewCardContext();
        var matching = all.Rows
            .Where(r => card is null || Cards.Matches(card.Value, r, context))
            .Where(r => okNgFilter is null || r.OkNg == okNgFilter)
            .ToList();
        return new RowsResult(ListPaging.Take(matching, query.All, query.EffectivePage, query.EffectivePageSize),
            matching.Count, all.LiveAvailable, all.NewPosChecked);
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
        var (rows, available, newPosChecked) = await JoinAsync(query.Division, all.Lines, refresh, cancellationToken)
            .ConfigureAwait(false);
        return new LoadedRows(rows, available, newPosChecked);
    }

    /// <summary>
    /// The lines joined with their PO line as MOVEX holds it, then with the division's open PO lines: the supplier
    /// report's action, and the PO raised since the file. The two MOVEX reads run side by side (one after the other
    /// made a cold whole list take about 3 s, 2026-11-25), and the open PO lines are read only when a line needs them.
    /// </summary>
    private async Task<(IReadOnlyList<WorkbenchRow> Rows, bool LiveAvailable, bool NewPosChecked)> JoinAsync(
        string division, IReadOnlyList<WorkbenchLine> lines, bool refresh, CancellationToken cancellationToken)
    {
        var openPos = NeedsOpenPos(lines)
            ? ReadOpenPosAsync(division, refresh, cancellationToken)
            : Task.FromResult(poActions is null ? OpenPoView.NotRead : OpenPoView.NothingToCheck);
        var (found, available) = await LookUpAsync(lines, refresh, cancellationToken).ConfigureAwait(false);
        var view = await openPos.ConfigureAwait(false);

        var rows = lines.Select(l => WithOpenPos(Join(l, found, available), view)).ToList();
        return (rows, available, view.Checked);
    }

    /// <summary>
    /// What the division's open PO lines say beyond each line's own PO line. <see cref="Checked"/> is false when they
    /// were not read, so a missing PO raised since the file means "not looked for", not "none".
    /// </summary>
    private sealed record OpenPoView(
        IReadOnlyDictionary<PoLineRef, PoActionRow>? Actions, IReadOnlyDictionary<string, RaisedPo> RaisedByItem, bool Checked)
    {
        private static readonly IReadOnlyDictionary<string, RaisedPo> NoneRaised = new Dictionary<string, RaisedPo>();

        public static readonly OpenPoView NotRead = new(null, NoneRaised, false);
        public static readonly OpenPoView NothingToCheck = new(null, NoneRaised, true);
    }

    /// <summary>A line with a PO line can carry its action; a line with no PO may have one raised since the file.</summary>
    private static bool NeedsOpenPos(IEnumerable<WorkbenchLine> lines) =>
        lines.Any(l => PoLineRef.TryParse(l.PoLine, out _) || Cards.IsNoPoBuyStatus(l.BuyStatus));

    /// <summary>
    /// The division's open PO lines with their action, and the POs raised since the file. Never throws: when there is
    /// no source or MOVEX cannot be read the rows come back without either and say so, so it can run beside other reads.
    /// </summary>
    private async Task<OpenPoView> ReadOpenPosAsync(string division, bool refresh, CancellationToken cancellationToken)
    {
        if (poActions is null) return OpenPoView.NotRead;

        IReadOnlyDictionary<PoLineRef, PoActionRow> actions;
        try
        {
            actions = await poActions.ForDivisionAsync(division, refresh, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e,
                "[WorkbenchRows] Open PO lines could not be read for division {Division}; rows shown without actions or POs raised since the file",
                division);
            return OpenPoView.NotRead;
        }

        var file = store.LastAppliedFile(division);
        var raised = file is null
            ? OpenPoView.NothingToCheck.RaisedByItem
            : SinceFile.RaisedByItem(actions.Values.Select(r => r.Action), file.WrittenAt, store.PoLinesOnOpenLines(division));
        return new OpenPoView(actions, raised, Checked: true);
    }

    private static WorkbenchRow WithOpenPos(WorkbenchRow row, OpenPoView view)
    {
        var line = row.Line;
        if (view.Actions is { } actions && PoLineRef.TryParse(line.PoLine, out var reference) &&
            actions.TryGetValue(reference, out var action))
            row = row with { PoAction = action };

        if (line.ClosedDate is null && (row.PoCancelled || Cards.IsNoPoBuyStatus(line.BuyStatus)) &&
            view.RaisedByItem.TryGetValue(line.Item.Trim(), out var raised))
            row = row with { RaisedSinceFile = raised };

        return row;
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

        // A cancelled PO line is NG whatever the category: there is no PO behind the line any more (2026-12-03).
        var cancelled = po is not null && policy.IsCancelled(po.StatusLow);
        var okNg = state == LiveData.Unavailable ? KnownWithoutEta(line)
            : cancelled ? OkNg.Ng
            : policy.Evaluate(line.Entry.Category, eta, line.MoStartDate);

        return new WorkbenchRow(line, state, po?.StatusLow, eta, po is null ? null : Day(po.RequestedDate), okNg,
            PoCancelled: cancelled);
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
