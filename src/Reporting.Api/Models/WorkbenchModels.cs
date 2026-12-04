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

/// <summary>
/// A line's entry. Fields are null until someone sets them. UpdatedBy and UpdatedUtc are the line's last change;
/// CategoryUpdated, DetailsUpdated and PlannersNotesUpdated say who last changed that field and when (null when nobody
/// has, or not since the field history began).
/// </summary>
public sealed record LineEntryDto(
    string? Category, string? Details, string? PlannersNotes, string? UpdatedBy, string? UpdatedUtc,
    FieldStampDto? CategoryUpdated = null, FieldStampDto? DetailsUpdated = null, FieldStampDto? PlannersNotesUpdated = null)
{
    public static LineEntryDto From(Reporting.Infrastructure.Domains.SupplyChain.Workbench.LineEntryRecord? entry) =>
        entry is null
            ? new LineEntryDto(null, null, null, null, null)
            : new LineEntryDto(entry.Category, entry.Details, entry.PlannersNotes, entry.UpdatedBy, entry.UpdatedUtc,
                FieldStampDto.From(entry.CategoryUpdated), FieldStampDto.From(entry.DetailsUpdated),
                FieldStampDto.From(entry.PlannersNotesUpdated));
}

/// <summary>Who last changed a field, and when (UTC, yyyy-MM-ddTHH:mm:ss).</summary>
public sealed record FieldStampDto(string By, string Utc)
{
    public static FieldStampDto? From(Reporting.Infrastructure.Domains.SupplyChain.Workbench.FieldStamp? stamp) =>
        stamp is null ? null : new FieldStampDto(stamp.By, stamp.Utc);
}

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

/// <summary>One entry of the Category menu. Views: where it is offered (msp, ppw, po), so each list shows its own reasons.</summary>
public sealed record CategoryDto(string Name, string? Example, IReadOnlyList<string> Views);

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

    /// <summary>Every matching line as one page (page and pageSize are ignored), for filtering in the browser.</summary>
    public bool All { get; set; }

    /// <summary>
    /// Also the PO-only rows (<c>kind</c> "PoOnly"): open PO lines on no open MSP line, after the MSP lines. Reads every
    /// line, like <c>okNg</c>. Ignored with a <c>card</c> or <c>okNg</c>, which are about MSP lines.
    /// </summary>
    public bool IncludePoOnly { get; set; }
}

/// <summary>What MOVEX says about the line's PO now. Fields are null unless <paramref name="State"/> is "Found".</summary>
/// <param name="State">"Found", "NotInMovex", "None" (no usable PO line) or "Unavailable" (MOVEX could not be read).</param>
/// <param name="PoStatus">The PO line's lowest status.</param>
/// <param name="Eta">The confirmed delivery date under the agreed rules; null when empty or unknown.</param>
/// <param name="RequestedDate">The PO line's requested date. Shown only; never the ETA.</param>
public sealed record LiveDto(string State, string? PoStatus, DateOnly? Eta, DateOnly? RequestedDate);

/// <summary>
/// The weekly supplier action report's action for an MSP row's PO line: the fixed code, its name, MRP's new required
/// date, the report's AM column, and how many more MRP entries MOVEX holds for the line. The fields after those are the
/// rest of the report's columns (<see cref="PoActionRowDto"/>), so the MSP lines tab can download the supplier action
/// report's layout since the Open PO actions tab was folded into it (2026-12-04).
/// </summary>
public sealed record MspRowPoActionDto(
    string Action, string ActionName, DateOnly? NewRequiredDate, string? ReportAm, int OtherMrpEntries,
    string? Warehouse = null, decimal? OrderQty = null, decimal? ReceivedQty = null, string? Status = null,
    DateOnly? OrderSent = null, DateOnly? RequestedDate = null, DateOnly? ConfirmedDate = null,
    DateOnly? DevConfirmDate = null, string? Buyer = null, string? Supplier = null, string? SupplierName = null,
    int? WorkingDays = null, string? MrpActionMessage = null);

/// <summary>
/// One Workbench line: the MSP columns, the person's entry, the live PO fields and OK/NG. OkNg is "OK" or "NG",
/// or null when it cannot be known (MOVEX unreachable and the line is not Received). PoAction is the supplier
/// report's action when the line's PO line is open, else null.
///
/// Kind is "Msp" for a line of the MSP file, or "PoOnly" for an open PO line on no MSP line (asked for with
/// <c>includePoOnly</c>). A PO-only row's key is <c>PO|po.line.sub</c>; its MO, customer, type, status, buy status,
/// quantities and planned date are null or empty, and so is its OkNg (there is no MO to be on time for).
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
    string? OkNg,
    MspRowPoActionDto? PoAction = null,
    RaisedPoDto? PoRaisedSinceFile = null,
    bool PoCancelled = false,
    string Kind = "Msp");

/// <summary>
/// A PO raised for the line's item since the MSP file was written (the line had no PO, or its PO is now cancelled).
/// MSP matches POs to MOs by item, so this says a PO exists for the item, not that it covers this MO. Entered is the
/// server's local time, with no offset, as <see cref="MspFileDto.WrittenAt"/>.
/// </summary>
public sealed record RaisedPoDto(string PoLine, string? Status, DateTime Entered);

/// <summary>
/// The MSP file the lines come from (the division's last applied sync). WrittenAt is the file's write time in the
/// server's local time (Melbourne), with no offset: the columns MSP calculates (Buy Status, PO line, quantities,
/// planned date) are as of that moment, while PO status, ETA, OK/NG and PO action are read live.
/// </summary>
public sealed record MspFileDto(string FileName, DateTime WrittenAt);

/// <summary>
/// A page of rows. Total counts the rows matching across all pages (after the OK/NG filter, if one was given).
/// LiveAvailable is false when MOVEX could not be read; with an OK/NG filter there are then no rows.
/// MspFile is null when the division has never synced. NewPosChecked is false when POs raised since the file could not
/// be looked for; No PO and Overdue to order are then the file's view. PoOnlyIncluded is true when PO-only rows were
/// asked for and are in the list; false when they were asked for but the open PO lines could not be read.
/// </summary>
public sealed record RowsResponse(
    IReadOnlyList<WorkbenchRowDto> Rows, int Total, int Page, int PageSize, bool LiveAvailable, string CorrelationId,
    MspFileDto? MspFile = null, bool NewPosChecked = false, bool PoOnlyIncluded = false);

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
    string CorrelationId,
    MspFileDto? MspFile = null,
    bool NewPosChecked = false);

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

// ---- PPW planned buys -------------------------------------------------------------------------------

/// <summary>Query string of GET api/v1/supplychain/workbench/planned-buys. Only <c>division</c> is required.</summary>
public sealed class PlannedBuysRequest
{
    /// <summary>Division, e.g. D for Melbourne. Needs a window in <c>PlannedBuys:WindowDays</c>.</summary>
    public string? Division { get; set; }
    public string? Buyer { get; set; }

    /// <summary>Text found in the item, its name, the warehouse, the supplier, the MPN, the plan order or a customer.</summary>
    public string? Search { get; set; }
    public string? Category { get; set; }

    /// <summary>Only buys due within the division's window: Stargile's plain PPW view ("Due within 14 days").</summary>
    public bool WithinWindowOnly { get; set; }

    /// <summary>A PlannedBuySort name; default releaseDate.</summary>
    public string? Sort { get; set; }
    public bool Descending { get; set; }

    /// <summary>The Refresh button: read MOVEX again instead of using what was read in the last minute.</summary>
    public bool Refresh { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = Reporting.Infrastructure.Domains.SupplyChain.Workbench.LineQuery.DefaultPageSize;

    /// <summary>Every matching buy as one page (page and pageSize are ignored), for filtering in the browser.</summary>
    public bool All { get; set; }
}

/// <summary>
/// One PPW planned buy: the columns of Stargile's PPW export, the customers whose open MOs use the item (as MSP names
/// them), whether it is shown because of a long-window customer, and the note kept against its warehouse + item.
/// WithinWindow is true when it is due within the division's window (what Stargile's PPW shows), false when it is
/// shown only for a long-window customer.
/// </summary>
public sealed record PlannedBuyRowDto(
    string LineKey,
    string Division,
    string Facility,
    string Warehouse,
    string Item,
    string? ItemName,
    long PlanOrder,
    int PlanSub,
    int PlanSub2,
    string? ActionMessage,
    decimal? ShortageQty,
    DateOnly? PlanDate,
    DateOnly? ReleaseDate,
    decimal? PlanQty,
    string? Status,
    string? WarningMessage,
    string? Supplier,
    string? SupplierName,
    string? OurReference,
    string? Currency,
    decimal? PurchasePrice,
    string? GoodsReceivingMethod,
    DateOnly? AlternatePlanDate,
    decimal? CostPrice,
    string? ExternalInstruction,
    string? Mpn,
    string? Text,
    string? Buyer,
    IReadOnlyList<string> Customers,
    string? LongWindowCustomer,
    bool WithinWindow,
    LineEntryDto Entry);

/// <summary>
/// A page of planned buys. WindowDays is the division's window, for the screen's wording ("Due within 14 days").
/// LiveAvailable is false when MOVEX could not be read; there are then no rows, since none are stored.
/// </summary>
public sealed record PlannedBuysResponse(
    IReadOnlyList<PlannedBuyRowDto> Rows, int Total, int Page, int PageSize, int WindowDays, bool LiveAvailable,
    string CorrelationId);

// ---- Open PO actions --------------------------------------------------------------------------------

/// <summary>Query string of GET api/v1/supplychain/workbench/po-actions. Only <c>division</c> is required.</summary>
public sealed class PoActionsRequest
{
    public string? Division { get; set; }
    public string? Buyer { get; set; }

    /// <summary>Text found in the PO line, item, its description, supplier code or name, or warehouse.</summary>
    public string? Search { get; set; }
    public string? Category { get; set; }

    /// <summary>Action codes to show, comma-separated (e.g. DEFER,CONFIRM). Empty = every action.</summary>
    public string? Actions { get; set; }

    /// <summary>A PoActionSort name; default poLine.</summary>
    public string? Sort { get; set; }
    public bool Descending { get; set; }
    public bool Refresh { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = Reporting.Infrastructure.Domains.SupplyChain.Workbench.LineQuery.DefaultPageSize;

    /// <summary>Every matching line as one page (page and pageSize are ignored), for filtering in the browser.</summary>
    public bool All { get; set; }
}

/// <summary>
/// One open PO line with the weekly supplier action report's action (same rules, same names), MRP's own action
/// message, and the note kept against the PO line. Action is the fixed code (CANCEL, CONFIRM, DEFER, BRING_FORWARD,
/// NO_ACTION, NOTE_NO_ACTION) and ActionName its name in the report's words. ReportAm is the report's "Action message
/// (AM)" column (B7, B3, B1 or null). OtherMrpEntries counts further MRP entries MOVEX holds for the line; the entry
/// with the earliest new required date is the one shown.
/// </summary>
public sealed record PoActionRowDto(
    string LineKey,
    string PoLine,
    string Warehouse,
    string Facility,
    string Item,
    string? ItemDescription,
    decimal? OrderQty,
    decimal? ReceivedQty,
    string? Status,
    DateOnly? OrderSent,
    DateOnly? RequestedDate,
    DateOnly? ConfirmedDate,
    DateOnly? NewRequiredDate,
    DateOnly? DevConfirmDate,
    string? Buyer,
    string? Supplier,
    string? SupplierName,
    int? WorkingDays,
    string Action,
    string ActionName,
    string? ReportAm,
    string? MrpActionMessage,
    int OtherMrpEntries,
    LineEntryDto Entry);

/// <summary>An action the list can be filtered by, in the supplier report's order.</summary>
public sealed record PoActionTypeDto(string Code, string Name, string? Hint);

/// <summary>
/// A page of open PO lines. ActionTypes lists every action, for the Action filter. LiveAvailable is false when MOVEX
/// could not be read; there are then no rows, since none are stored.
/// </summary>
public sealed record PoActionsResponse(
    IReadOnlyList<PoActionRowDto> Rows, int Total, int Page, int PageSize, IReadOnlyList<PoActionTypeDto> ActionTypes,
    bool LiveAvailable, string CorrelationId);

// ---- Feedback ------------------------------------------------------------------------------------

/// <summary>Body of POST api/v1/supplychain/workbench/feedback.</summary>
public sealed class FeedbackCreateRequest
{
    /// <summary>bug, idea or question.</summary>
    public string? Kind { get; set; }

    /// <summary>What happened or what is wanted; up to 4,000 characters.</summary>
    public string? Text { get; set; }

    /// <summary>
    /// What the page was showing, as a JSON object the person saw before sending (tab, filters, the row raised from,
    /// app version, browser); up to 2,000 characters. Optional.
    /// </summary>
    public System.Text.Json.JsonElement? Context { get; set; }
}

/// <summary>Query string of GET api/v1/supplychain/workbench/feedback.</summary>
public sealed class FeedbackListRequest
{
    /// <summary>Only items at this status (new, in-progress, fixed, wont-fix, answered).</summary>
    public string? Status { get; set; }

    /// <summary>Only the caller's own items.</summary>
    public bool Mine { get; set; }
}

/// <summary>Body of PATCH api/v1/supplychain/workbench/feedback/{id}. Managers only.</summary>
public sealed class FeedbackUpdateRequest
{
    public string? Status { get; set; }

    /// <summary>The answer to the person, up to 2,000 characters; null keeps the one given before.</summary>
    public string? Response { get; set; }
}

/// <summary>An item of feedback. Times are UTC; Context is the JSON text the page sent, or null.</summary>
public sealed record FeedbackDto(
    long Id, DateTime CreatedUtc, string CreatedBy, string Role, string Kind, string Text, string? Context, string Status,
    string? StatusBy, DateTime? StatusUtc, string? Response);

public sealed record FeedbackSavedResponse(FeedbackDto Item, string CorrelationId);

/// <summary>Items newest first, with the kinds and statuses the screen offers.</summary>
public sealed record FeedbackListResponse(
    IReadOnlyList<FeedbackDto> Items, IReadOnlyList<string> Kinds, IReadOnlyList<string> Statuses, string CorrelationId);
