namespace Reporting.Api.Models;

/// <summary>
/// Body of PATCH api/v1/supplychain/workbench/entry. The line is named in the body, not the URL: a line key
/// looks like <c>9118010|ITEM|1</c> and an item code containing a slash would not survive IIS in a path.
///
/// A field left out (or null) is not changed; an empty string clears it.
/// </summary>
/// <param name="Division">MSP division, e.g. D for Melbourne.</param>
/// <param name="LineKey">The line's key, e.g. 9118010|ITEM1|1 (MO, item, occurrence).</param>
/// <param name="Category">A Category menu entry; empty clears it.</param>
/// <param name="Details">Details / Issue text; empty clears it.</param>
/// <param name="PlannersNotes">Planners Notes text (planners only); empty clears it.</param>
/// <param name="Expected">
/// Optional stale-screen check: for each field being changed, the value the screen was showing, keyed by
/// <c>category</c>, <c>details</c> or <c>plannersNotes</c>. A mismatch answers 409. Bulk edits leave it out.
/// </param>
public sealed record EntryUpdateRequest(
    string Division,
    string LineKey,
    string? Category,
    string? Details,
    string? PlannersNotes,
    Dictionary<string, string?>? Expected);

/// <summary>A line's entry. Fields are null until someone sets them.</summary>
public sealed record LineEntryDto(
    string? Category, string? Details, string? PlannersNotes, string? UpdatedBy, string? UpdatedUtc);

/// <param name="Status">"Saved", or "NoChange" when every value already matched.</param>
/// <param name="Entry">The line's entry after the request.</param>
/// <param name="CorrelationId">Request trace ID for support lookups.</param>
public sealed record EntrySavedResponse(string Status, LineEntryDto Entry, string CorrelationId);

/// <summary>
/// 409: the screen was stale for <paramref name="Field"/>. Says who last changed that field and when,
/// and carries the current entry so the screen can offer "keep theirs / use mine".
/// </summary>
public sealed record EntryConflictResponse(
    string Code,
    string Message,
    string Field,
    string? ChangedBy,
    string? ChangedUtc,
    LineEntryDto Entry,
    string CorrelationId,
    DateTime Timestamp);

/// <summary>One entry of the Category menu.</summary>
public sealed record CategoryDto(string Name, string? Example);

/// <summary>
/// Query string of GET api/v1/supplychain/workbench/rows. Only <c>division</c> is required. Which lines a person
/// may see comes from their role, not from this request.
/// </summary>
public sealed class RowsRequest
{
    /// <summary>MSP division, e.g. D for Melbourne.</summary>
    public string? Division { get; set; }
    public string? Buyer { get; set; }
    public string? Type { get; set; }
    public string? Category { get; set; }

    /// <summary>Text found anywhere in the line (item, MO, supplier, customer and so on).</summary>
    public string? Search { get; set; }

    /// <summary>
    /// A stat card to show only that card's lines: noPo, overdueToOrder, ng, awaitingConfirmation, notUpdated or gone.
    /// Needs every line to be read, like <c>okNg</c>. <c>gone</c> lists lines that have left the MSP output.
    /// </summary>
    public string? Card { get; set; }

    /// <summary><c>ok</c> or <c>ng</c>. Needs the live ETA of every matching line, so it is the slower path.</summary>
    public string? OkNg { get; set; }

    /// <summary>A <see cref="Reporting.Infrastructure.Domains.SupplyChain.Workbench.LineSort"/> name; default moStartDate.</summary>
    public string? Sort { get; set; }
    public bool Descending { get; set; }

    /// <summary>Include lines that have dropped out of the MSP output.</summary>
    public bool IncludeGone { get; set; }

    /// <summary>The Refresh button: read MOVEX again instead of using what was read in the last minute.</summary>
    public bool Refresh { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = Reporting.Infrastructure.Domains.SupplyChain.Workbench.LineQuery.DefaultPageSize;
}

/// <summary>What MOVEX says about the line's PO now. Fields are null unless <paramref name="State"/> is "Found".</summary>
/// <param name="State">"Found", "NotInMovex", "None" (no usable PO line) or "Unavailable" (MOVEX could not be read).</param>
/// <param name="PoStatus">The PO line's lowest status.</param>
/// <param name="Eta">The confirmed delivery date under the agreed rules; null when empty or unknown.</param>
/// <param name="RequestedDate">The PO line's requested date. Shown only; never the ETA.</param>
public sealed record LiveDto(string State, string? PoStatus, DateOnly? Eta, DateOnly? RequestedDate);

/// <summary>
/// One Workbench line: the MSP columns, the person's entry, the live PO fields and OK/NG. OkNg is "OK" or "NG",
/// or null when it cannot be known (MOVEX unreachable and the line is not Received).
/// </summary>
public sealed record WorkbenchRowDto(
    string LineKey,
    string MoOrder,
    DateOnly? MoStartDate,
    string Item,
    string? Description,
    string? Supplier,
    string? Customer,
    string? Buyer,
    string? Type,
    string? Status,
    string? BuyStatus,
    decimal? ReqQty,
    decimal? QtyShort,
    DateOnly? PlannedDate,
    string? PoLine,
    DateOnly? ClosedDate,
    LineEntryDto Entry,
    LiveDto Live,
    string? OkNg);

/// <summary>
/// A page of rows. Total counts the rows matching across all pages (after the OK/NG filter, if one was given).
/// LiveAvailable is false when MOVEX could not be read; with an OK/NG filter there are then no rows.
/// </summary>
public sealed record RowsResponse(
    IReadOnlyList<WorkbenchRowDto> Rows, int Total, int Page, int PageSize, bool LiveAvailable, string CorrelationId);

/// <summary>Query string of GET api/v1/supplychain/workbench/summary.</summary>
public sealed class SummaryRequest
{
    /// <summary>MSP division, e.g. D for Melbourne.</summary>
    public string? Division { get; set; }

    /// <summary>The Refresh button: read MOVEX again instead of using what was read in the last minute.</summary>
    public bool Refresh { get; set; }
}

/// <summary>
/// One buyer's row of the backlog table. Ng and AwaitingConfirmation are null when MOVEX could not be read:
/// unknown, not zero.
/// </summary>
public sealed record BuyerBacklogDto(
    string Buyer, int OpenLines, int NoPo, int OverdueToOrder, int? Ng, int? AwaitingConfirmation, int NotUpdated);

/// <summary>
/// The Dashboard's figures for what the caller may see. Cards is keyed by the names the rows endpoint accepts for
/// <c>card</c> (noPo, overdueToOrder, ng, awaitingConfirmation, notUpdated, gone); a value is null when it needs
/// MOVEX and MOVEX could not be read, in which case LiveAvailable is false. OpenLines counts lines still in the
/// MSP output. Backlog is one row per buyer the caller sees, the worst first.
/// </summary>
public sealed record SummaryResponse(
    int OpenLines,
    IReadOnlyDictionary<string, int?> Cards,
    IReadOnlyList<BuyerBacklogDto> Backlog,
    bool LiveAvailable,
    string CorrelationId);

/// <summary>Query string of GET api/v1/supplychain/workbench/trend.</summary>
public sealed class TrendRequest
{
    /// <summary>MSP division, e.g. D for Melbourne.</summary>
    public string? Division { get; set; }

    /// <summary>How many weeks back to go, 1 to 52. Default 8.</summary>
    public int Weeks { get; set; } = 8;
}

/// <summary>
/// One day of the trend. Cards is keyed like the summary (noPo, overdueToOrder, ng, awaitingConfirmation,
/// notUpdated); a value is null when that day's figures were written while MOVEX could not be read, so the chart
/// shows a gap rather than a zero. RangeMonths is how many months of MO starts the day's MSP file held (6 until early
/// Nov 2026, 12 since; null when unknown): where it changes, the figures either side are not comparable, so the
/// Dashboard marks the change rather than letting the step read as the backlog growing.
/// </summary>
public sealed record TrendDayDto(DateOnly Date, int OpenLines, IReadOnlyDictionary<string, int?> Cards, int? RangeMonths);

/// <summary>The days that have figures in the window, oldest first, for what the caller may see. Days without a sync are absent.</summary>
public sealed record TrendResponse(IReadOnlyList<TrendDayDto> Days, string CorrelationId);
