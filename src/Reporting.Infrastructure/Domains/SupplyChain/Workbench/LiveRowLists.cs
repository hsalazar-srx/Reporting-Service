using Microsoft.Extensions.Logging;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>The columns the planned-buy list can be sorted by. A closed set.</summary>
public enum PlannedBuySort
{
    ReleaseDate,
    Item,
    Warehouse,
    Supplier,
    Buyer,
    Category,
    Updated,
}

/// <summary>Which planned buys to list. Which buyers' buys a person may see comes from their role, not from here.</summary>
/// <param name="WithinWindowOnly">Only buys due within the division's window: Stargile's plain PPW view.</param>
/// <param name="All">Every matching buy in one answer, ignoring the page (as <see cref="LineQuery.All"/>).</param>
public sealed record PlannedBuyQuery(
    string Division,
    string? Buyer = null,
    string? Search = null,
    string? Category = null,
    bool WithinWindowOnly = false,
    PlannedBuySort Sort = PlannedBuySort.ReleaseDate,
    bool Descending = false,
    int Page = 1,
    int PageSize = LineQuery.DefaultPageSize,
    bool All = false)
{
    public int EffectivePage => Math.Max(Page, 1);
    public int EffectivePageSize => PageSize < 1 ? LineQuery.DefaultPageSize : Math.Min(PageSize, LineQuery.MaxPageSize);
}

/// <summary>A planned buy with the note written against its warehouse + item.</summary>
public sealed record PlannedBuyListRow(PlannedBuyRow Row, LineEntryRecord Entry);

/// <param name="LiveAvailable">False when MOVEX could not be read: there are then no rows, since none are stored.</param>
/// <param name="DivisionConfigured">False when the division has no PPW window in <c>PlannedBuys:WindowDays</c>.</param>
public sealed record PlannedBuyList(IReadOnlyList<PlannedBuyListRow> Rows, int Total, bool LiveAvailable, bool DivisionConfigured = true);

/// <summary>The columns the open-PO-action list can be sorted by. A closed set.</summary>
public enum PoActionSort
{
    PoLine,
    Action,
    NewRequired,
    Confirmed,
    Requested,
    Item,
    Supplier,
    Buyer,
    Category,
    Updated,
}

/// <summary>Which open PO lines to list.</summary>
/// <param name="Actions">Only these action codes (<see cref="PoActionCode"/>); null or empty = every action.</param>
/// <param name="All">Every matching line in one answer, ignoring the page (as <see cref="LineQuery.All"/>).</param>
public sealed record PoActionQuery(
    string Division,
    string? Buyer = null,
    string? Search = null,
    string? Category = null,
    IReadOnlyCollection<string>? Actions = null,
    PoActionSort Sort = PoActionSort.PoLine,
    bool Descending = false,
    int Page = 1,
    int PageSize = LineQuery.DefaultPageSize,
    bool All = false)
{
    public int EffectivePage => Math.Max(Page, 1);
    public int EffectivePageSize => PageSize < 1 ? LineQuery.DefaultPageSize : Math.Min(PageSize, LineQuery.MaxPageSize);
}

/// <summary>An open PO line with the note written against it.</summary>
public sealed record PoActionListRow(PoActionRow Row, LineEntryRecord Entry);

/// <param name="LiveAvailable">False when MOVEX could not be read: there are then no rows, since none are stored.</param>
public sealed record PoActionList(IReadOnlyList<PoActionListRow> Rows, int Total, bool LiveAvailable);

/// <summary>Shared by the two live lists: role scope, text search and the empty entry.</summary>
internal static class LiveRowScope
{
    public static readonly LineEntryRecord NoEntry = new(null, null, null, null, null);

    /// <summary>A buyer sees their own codes; planners and managers see every row. A row with no buyer is theirs only.</summary>
    public static bool CanSee(SupplyChainCaller caller, string? buyer) =>
        caller.VisibleBuyerCodes is not { } codes ||
        (!string.IsNullOrWhiteSpace(buyer) && codes.Any(c => Same(c, buyer)));

    public static bool Same(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    public static bool Matches(string? search, IEnumerable<string?> fields) =>
        string.IsNullOrWhiteSpace(search) ||
        fields.Any(f => f is not null && f.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The PPW planned-buy list (Workbench row type "PPW planned buys"): read live from MOVEX (nothing is stored but the
/// notes), shown by <see cref="PlannedBuyRules"/>, scoped by role, filtered, sorted and paged in memory. A division
/// holds a few thousand planned buys, so this is bounded.
/// </summary>
public sealed class PlannedBuysService(
    WorkbenchStore store,
    IPlannedBuySource source,
    PlannedBuysOptions options,
    string? company,
    ILogger<PlannedBuysService> logger,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Today as the server sees it (local date), as the Workbench's other date rules use.</summary>
    private DateOnly Today => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    public async Task<PlannedBuyList> GetAsync(SupplyChainCaller caller, PlannedBuyQuery query, bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        var today = Today;
        if (PlannedBuyRules.ReleaseCutoff(options, query.Division, today) is not { } cutoff)
            return new PlannedBuyList([], 0, LiveAvailable: true, DivisionConfigured: false);

        IReadOnlyList<PlannedBuyRow> shown;
        try
        {
            var snapshot = await source.GetAsync(company, query.Division, cutoff, refresh, cancellationToken).ConfigureAwait(false);
            shown = PlannedBuyRules.Rows(snapshot, options, query.Division, today);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "[PlannedBuys] MOVEX could not be read for division {Division}", query.Division);
            return new PlannedBuyList([], 0, LiveAvailable: false);
        }

        var visible = shown
            .Where(r => LiveRowScope.CanSee(caller, r.Buy.Buyer))
            .Where(r => query.Buyer is null || LiveRowScope.Same(r.Buy.Buyer, query.Buyer))
            .Where(r => !query.WithinWindowOnly || r.WithinWindow)
            .Where(r => LiveRowScope.Matches(query.Search,
                [r.Buy.Item, r.Buy.ItemName, r.Buy.Warehouse, r.Buy.Supplier, r.Buy.SupplierName, r.Buy.Mpn,
                    r.Buy.PlanOrder.ToString(System.Globalization.CultureInfo.InvariantCulture), .. r.Customers]))
            .ToList();

        var entries = store.ReadEntries(query.Division, visible.Select(r => r.Buy.Key).ToList());
        var listed = visible
            .Select(r => new PlannedBuyListRow(r, entries.GetValueOrDefault(r.Buy.Key) ?? LiveRowScope.NoEntry))
            .Where(r => query.Category is null || LiveRowScope.Same(r.Entry.Category, query.Category))
            .ToList();

        var sorted = Sort(listed, query.Sort, query.Descending);
        return new PlannedBuyList(ListPaging.Take(sorted, query.All, query.EffectivePage, query.EffectivePageSize), sorted.Count,
            LiveAvailable: true);
    }

    /// <summary>
    /// The row a note is being saved against, as MOVEX holds it now (its buyer), or null if no planned buy shown for
    /// that warehouse + item exists. Throws if MOVEX cannot be read.
    /// </summary>
    public async Task<LineState?> FindLineAsync(string division, string lineKey, CancellationToken cancellationToken = default)
    {
        if (!PlannedBuyKey.TryParse(lineKey, out var warehouse, out var item)) return null;
        if (PlannedBuyRules.ReleaseCutoff(options, division, Today) is not { } cutoff) return null;

        var snapshot = await source.GetAsync(company, division, cutoff, refresh: false, cancellationToken).ConfigureAwait(false);
        var row = PlannedBuyRules.Rows(snapshot, options, division, Today)
            .FirstOrDefault(r => LiveRowScope.Same(r.Buy.Warehouse, warehouse) && LiveRowScope.Same(r.Buy.Item, item));
        return row is null ? null : new LineState(row.Buy.Buyer, IsMoHeader: false, ClosedDate: null);
    }

    private static IReadOnlyList<PlannedBuyListRow> Sort(List<PlannedBuyListRow> rows, PlannedBuySort sort, bool descending)
    {
        // The rules' order (release date, warehouse, item, plan order) is the tie-break for every sort.
        IEnumerable<PlannedBuyListRow> sorted = sort switch
        {
            PlannedBuySort.ReleaseDate => rows,
            PlannedBuySort.Item => rows.OrderBy(r => r.Row.Buy.Item, StringComparer.OrdinalIgnoreCase),
            PlannedBuySort.Warehouse => rows.OrderBy(r => r.Row.Buy.Warehouse, StringComparer.OrdinalIgnoreCase),
            PlannedBuySort.Supplier => rows.OrderBy(r => r.Row.Buy.Supplier, StringComparer.OrdinalIgnoreCase),
            PlannedBuySort.Buyer => rows.OrderBy(r => r.Row.Buy.Buyer, StringComparer.OrdinalIgnoreCase),
            PlannedBuySort.Category => rows.OrderBy(r => r.Entry.Category, StringComparer.OrdinalIgnoreCase),
            PlannedBuySort.Updated => rows.OrderBy(r => r.Entry.UpdatedUtc, StringComparer.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Unknown sort column."),
        };
        var list = sorted.ToList();
        if (descending) list.Reverse();
        return list;
    }
}

/// <summary>
/// The open-PO-action list (Workbench row type "Open PO actions"): every open PO line of a division with the
/// supplier report's action, one row per PO line, read live from MOVEX, scoped by role, filtered, sorted and paged
/// in memory (a division holds about 3,000 open PO lines).
/// </summary>
public sealed class PoActionsService(
    WorkbenchStore store,
    IPoActionSource source,
    string? company,
    ILogger<PoActionsService> logger)
{
    public async Task<PoActionList> GetAsync(SupplyChainCaller caller, PoActionQuery query, bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<PoActionRow> all;
        try
        {
            all = PoActionRules.OneRowPerPoLine(
                await source.GetAsync(company, query.Division, refresh, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "[PoActions] MOVEX could not be read for division {Division}", query.Division);
            return new PoActionList([], 0, LiveAvailable: false);
        }

        var actions = query.Actions?.Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim().ToUpperInvariant()).ToHashSet();

        var visible = all
            .Where(r => LiveRowScope.CanSee(caller, r.Action.Buyer))
            .Where(r => query.Buyer is null || LiveRowScope.Same(r.Action.Buyer, query.Buyer))
            .Where(r => actions is not { Count: > 0 } || actions.Contains(r.Action.ActionCode))
            .Where(r => LiveRowScope.Matches(query.Search,
                [r.Action.Ref.ToString(), r.Action.Item, r.Action.ItemDescription, r.Action.Supplier, r.Action.SupplierName,
                    r.Action.Warehouse]))
            .ToList();

        var entries = store.ReadEntries(query.Division, visible.Select(r => r.Action.Key).ToList());
        var listed = visible
            .Select(r => new PoActionListRow(r, entries.GetValueOrDefault(r.Action.Key) ?? LiveRowScope.NoEntry))
            .Where(r => query.Category is null || LiveRowScope.Same(r.Entry.Category, query.Category))
            .ToList();

        var sorted = Sort(listed, query.Sort, query.Descending);
        return new PoActionList(ListPaging.Take(sorted, query.All, query.EffectivePage, query.EffectivePageSize), sorted.Count,
            LiveAvailable: true);
    }

    /// <summary>
    /// The action of each requested PO line MOVEX lists as open, for showing on MSP rows. Lines that are not open
    /// (or not in the division) are absent. Throws if MOVEX cannot be read.
    /// </summary>
    public async Task<IReadOnlyDictionary<PoLineRef, PoActionRow>> ByPoLineAsync(
        string division, IReadOnlyCollection<PoLineRef> lines, bool refresh = false, CancellationToken cancellationToken = default)
    {
        if (lines.Count == 0) return new Dictionary<PoLineRef, PoActionRow>();
        var wanted = lines.ToHashSet();
        var all = await ForDivisionAsync(division, refresh, cancellationToken).ConfigureAwait(false);
        return all.Where(pair => wanted.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    /// <summary>Every open PO line of the division with its action, by PO line. Throws if MOVEX cannot be read.</summary>
    public async Task<IReadOnlyDictionary<PoLineRef, PoActionRow>> ForDivisionAsync(
        string division, bool refresh = false, CancellationToken cancellationToken = default) =>
        PoActionRules.OneRowPerPoLine(await source.GetAsync(company, division, refresh, cancellationToken).ConfigureAwait(false))
            .ToDictionary(r => r.Action.Ref);

    /// <summary>The open PO line a note is being saved against (its buyer), or null. Throws if MOVEX cannot be read.</summary>
    public async Task<LineState?> FindLineAsync(string division, string lineKey, CancellationToken cancellationToken = default)
    {
        if (!PoActionKey.TryParse(lineKey, out var reference)) return null;
        var found = await ByPoLineAsync(division, [reference], refresh: false, cancellationToken).ConfigureAwait(false);
        return found.TryGetValue(reference, out var row)
            ? new LineState(row.Action.Buyer, IsMoHeader: false, ClosedDate: null)
            : null;
    }

    private static IReadOnlyList<PoActionListRow> Sort(List<PoActionListRow> rows, PoActionSort sort, bool descending)
    {
        // Rows arrive in PO line order, which breaks every tie. Empty dates stay last whichever the direction.
        IOrderedEnumerable<PoActionListRow> ByDate(Func<PoAction, DateOnly?> date) => descending
            ? rows.OrderBy(r => date(r.Row.Action) is null).ThenByDescending(r => date(r.Row.Action))
            : rows.OrderBy(r => date(r.Row.Action) is null).ThenBy(r => date(r.Row.Action));

        IEnumerable<PoActionListRow> Text(Func<PoActionListRow, string?> key) => descending
            ? rows.OrderByDescending(key, StringComparer.OrdinalIgnoreCase)
            : rows.OrderBy(key, StringComparer.OrdinalIgnoreCase);

        return (sort switch
        {
            PoActionSort.PoLine => descending ? Enumerable.Reverse(rows) : rows,
            PoActionSort.Action => descending
                ? rows.OrderByDescending(r => IndexOf(r.Row.Action.ActionCode))
                : rows.OrderBy(r => IndexOf(r.Row.Action.ActionCode)),
            PoActionSort.NewRequired => ByDate(a => a.NewRequiredDate),
            PoActionSort.Confirmed => ByDate(a => a.ConfirmedDate),
            PoActionSort.Requested => ByDate(a => a.RequestedDate),
            PoActionSort.Item => Text(r => r.Row.Action.Item),
            PoActionSort.Supplier => Text(r => r.Row.Action.Supplier),
            PoActionSort.Buyer => Text(r => r.Row.Action.Buyer),
            PoActionSort.Category => Text(r => r.Entry.Category),
            PoActionSort.Updated => Text(r => r.Entry.UpdatedUtc),
            _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Unknown sort column."),
        }).ToList();
    }

    private static int IndexOf(string code)
    {
        for (var i = 0; i < PoActionCode.All.Count; i++)
            if (PoActionCode.All[i] == code) return i;
        return PoActionCode.All.Count;
    }
}
