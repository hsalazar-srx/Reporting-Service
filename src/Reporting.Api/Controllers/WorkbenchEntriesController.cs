using Microsoft.AspNetCore.Mvc;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Api.Controllers;

/// <summary>
/// Supply Chain Workbench: a person's entry against a line, and the Category menu.
///
/// Authentication: X-API-Key (ApiKeyMiddleware, applied globally). SM-Portal is the only holder of the key,
/// so it is trusted to say who is calling: X-SC-User (SRXGLOBAL\name) and X-SC-Role (buyer, planner or
/// manager), resolved from the person's AD groups. Which lines a buyer owns comes from the Workbench store.
///
/// Both dependencies are optional: without a DatabasePath the Workbench is not configured and every
/// action answers 503 WORKBENCH_NOT_CONFIGURED.
/// </summary>
[ApiController]
[Route("api/v1/supplychain/workbench")]
[Produces("application/json")]
public sealed class WorkbenchEntriesController(
    WorkbenchStore? store = null, LineEntryService? entries = null, WorkbenchRowsService? rows = null,
    WorkbenchSummaryService? summary = null, DailyCountService? counts = null,
    PlannedBuysService? plannedBuys = null, PoActionsService? poActions = null)
    : ControllerBase
{
    /// <summary>Seconds a client is told to wait before saving again when the store is busy.</summary>
    private const int RetryAfterSeconds = 2;

    /// <summary>Seconds a client is told to wait when MOVEX could not be read to check a live row (Polly's break is 30 s).</summary>
    private const int MovexRetryAfterSeconds = 30;

    /// <summary>The longest trend asked for: a year.</summary>
    private const int MaxTrendWeeks = 52;

    /// <summary>
    /// The Workbench list: stored MSP lines with the PO status and ETA MOVEX holds now, and OK/NG. A buyer sees
    /// their own lines; planners and managers see all (<see cref="SupplyChainPermissions"/>).
    /// </summary>
    /// <response code="200">The page. `liveAvailable` is false when MOVEX could not be read: the stored rows still come back.</response>
    /// <response code="400">Identity headers missing, no division, or an `okNg`, `card` or `sort` that is not one of the allowed values.</response>
    /// <response code="503">The Workbench is not configured.</response>
    [HttpGet("rows")]
    [ProducesResponseType(typeof(RowsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Rows([FromQuery] RowsRequest request, CancellationToken cancellationToken = default)
    {
        if (store is null || rows is null) return NotConfigured();

        var user = Request.Headers[SupplyChainCaller.UserHeader].ToString();
        var role = Request.Headers[SupplyChainCaller.RoleHeader].ToString();
        if (!SupplyChainCaller.TryParse(user, role, out var caller))
            return Error(400, "IDENTITY_REQUIRED",
                $"{SupplyChainCaller.UserHeader} and {SupplyChainCaller.RoleHeader} (buyer, planner or manager) are required.");

        if (string.IsNullOrWhiteSpace(request.Division))
            return Error(400, "PARAMETER_VALIDATION_FAILED", "division is required.");

        OkNg? okNg = null;
        if (!string.IsNullOrWhiteSpace(request.OkNg))
        {
            if (!TryReadName<OkNg>(request.OkNg, out var parsedOkNg))
                return Error(400, "PARAMETER_VALIDATION_FAILED", "okNg must be ok or ng.");
            okNg = parsedOkNg;
        }

        Card? card = null;
        if (!string.IsNullOrWhiteSpace(request.Card))
        {
            if (!TryReadName<Card>(request.Card, out var parsedCard))
                return Error(400, "PARAMETER_VALIDATION_FAILED", $"card must be one of: {NamesOf<Card>()}.");
            card = parsedCard;
        }

        var sort = LineSort.MoStartDate;
        if (!string.IsNullOrWhiteSpace(request.Sort) && !TryReadName(request.Sort, out sort))
            return Error(400, "PARAMETER_VALIDATION_FAILED",
                $"sort must be one of: {NamesOf<LineSort>()}.");

        var who = caller!.WithBuyerCodes(store.BuyerCodesFor(caller.User));
        var query = new LineQuery(request.Division.Trim(), OwnerCodes: null,
            Buyer: Blank(request.Buyer), Type: Blank(request.Type), Category: Blank(request.Category),
            Search: Blank(request.Search), IncludeGone: request.IncludeGone, Sort: sort,
            Descending: request.Descending, Page: request.Page, PageSize: request.PageSize, All: request.All);

        var result = await rows.GetRowsAsync(who, query, okNg, request.Refresh, card, request.IncludePoOnly, cancellationToken)
            .ConfigureAwait(false);

        var (page, pageSize) = ListPaging.Reported(query.All, query.EffectivePage, query.EffectivePageSize, result.Total);
        return Ok(new RowsResponse(result.Rows.Select(ToDto).ToList(), result.Total, page, pageSize,
            result.LiveAvailable, HttpContext.TraceIdentifier, MspFileOf(request.Division.Trim()), result.NewPosChecked,
            result.PoOnlyIncluded));
    }

    /// <summary>
    /// Changes a row's Category, Details or Planners Notes: an MSP line, a PPW planned buy (<c>PPW|warehouse|item</c>)
    /// or an open PO line (<c>PO|po.line.sub</c>). What each role may change is in <see cref="SupplyChainPermissions"/>;
    /// the request is all-or-nothing. For a planned buy or PO line, who holds it is read from MOVEX first.
    /// </summary>
    /// <response code="200">Saved, or nothing to change (`status` says which). Returns the entry.</response>
    /// <response code="400">Identity headers missing, a bad field, a category not on the menu, or text too long.</response>
    /// <response code="403">The caller may not change one of the fields. Nothing was saved.</response>
    /// <response code="404">No such row, or not one the caller may see.</response>
    /// <response code="409">The screen was stale for a field being changed. Returns who changed it and the current entry.</response>
    /// <response code="503">The Workbench is not configured, MOVEX could not be read for a live row, or another save held the lock; retry after the `Retry-After` seconds.</response>
    [HttpPatch("entry")]
    [ProducesResponseType(typeof(EntrySavedResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(EntryConflictResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Patch([FromBody] EntryUpdateRequest request, CancellationToken cancellationToken = default)
    {
        if (store is null || entries is null) return NotConfigured();

        var user = Request.Headers[SupplyChainCaller.UserHeader].ToString();
        var role = Request.Headers[SupplyChainCaller.RoleHeader].ToString();
        if (!SupplyChainCaller.TryParse(user, role, out var caller))
            return Error(400, "IDENTITY_REQUIRED",
                $"{SupplyChainCaller.UserHeader} and {SupplyChainCaller.RoleHeader} (buyer, planner or manager) are required.");

        if (string.IsNullOrWhiteSpace(request.Division) || string.IsNullOrWhiteSpace(request.LineKey))
            return Error(400, "PARAMETER_VALIDATION_FAILED", "division and lineKey are required.");

        if (!TryReadExpected(request.Expected, out var expected, out var badKey))
            return Error(400, "PARAMETER_VALIDATION_FAILED",
                $"expected: '{badKey}' is not a field. Use category, details or plannersNotes.");

        var who = caller!.WithBuyerCodes(store.BuyerCodesFor(caller.User));
        var division = request.Division.Trim();
        var lineKey = request.LineKey.Trim();
        var update = new EntryUpdate(request.Category, request.Details, request.PlannersNotes, expected);

        EntryUpdateResult result;
        if (LineEntryService.IsLiveKey(lineKey))
        {
            // A planned buy or open PO line is not stored: who holds it is what MOVEX says now.
            Task<LineState?>? find = PlannedBuyKey.TryParse(lineKey, out _, out _)
                ? plannedBuys?.FindLineAsync(division, lineKey, cancellationToken)
                : poActions?.FindLineAsync(division, lineKey, cancellationToken);
            if (find is null) return NotConfigured();

            LineState? liveLine;
            try
            {
                liveLine = await find.ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Response.Headers["Retry-After"] = MovexRetryAfterSeconds.ToString();
                return Error(503, "MOVEX_UNAVAILABLE",
                    "MOVEX could not be read to check this row, so nothing was saved. Please try again in a moment.");
            }
            result = entries.Update(who, division, lineKey, update, liveLine);
        }
        else
        {
            result = entries.Update(who, division, lineKey, update);
        }

        return result.Status switch
        {
            EntryUpdateStatus.Saved or EntryUpdateStatus.NoChange =>
                Ok(new EntrySavedResponse(result.Status.ToString(), ToDto(result.Entry), HttpContext.TraceIdentifier)),
            EntryUpdateStatus.NotFound =>
                Error(404, "LINE_NOT_FOUND", "No such line, or it is not one of yours."),
            EntryUpdateStatus.Forbidden =>
                Error(403, "FIELD_NOT_ALLOWED", result.Message ?? $"You may not change {result.Field}."),
            EntryUpdateStatus.InvalidCategory =>
                Error(400, "INVALID_CATEGORY", result.Message ?? "That category is not on the menu."),
            EntryUpdateStatus.TooLong =>
                Error(400, "TEXT_TOO_LONG", result.Message ?? "The text is too long."),
            EntryUpdateStatus.Conflict => StatusCode(StatusCodes.Status409Conflict, new EntryConflictResponse(
                "EDIT_CONFLICT", result.Message ?? "This was changed by someone else.", result.Field ?? string.Empty,
                result.ChangedBy, result.ChangedUtc, ToDto(result.Entry), HttpContext.TraceIdentifier, DateTime.UtcNow)),
            EntryUpdateStatus.Busy => Busy(result.Message),
            _ => throw new InvalidOperationException($"Unhandled entry update status {result.Status}."),
        };
    }

    /// <summary>
    /// The Dashboard's figures: a count per card and a backlog per buyer, for what the caller may see. A card's
    /// count is the number of lines the rows endpoint returns for that `card`.
    /// </summary>
    /// <response code="200">The figures. `liveAvailable` is false when MOVEX could not be read; the cards that need it are then null.</response>
    /// <response code="400">Identity headers missing, or no division.</response>
    /// <response code="503">The Workbench is not configured.</response>
    [HttpGet("summary")]
    [ProducesResponseType(typeof(SummaryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Summary([FromQuery] SummaryRequest request, CancellationToken cancellationToken = default)
    {
        if (store is null || summary is null) return NotConfigured();

        var user = Request.Headers[SupplyChainCaller.UserHeader].ToString();
        var role = Request.Headers[SupplyChainCaller.RoleHeader].ToString();
        if (!SupplyChainCaller.TryParse(user, role, out var caller))
            return Error(400, "IDENTITY_REQUIRED",
                $"{SupplyChainCaller.UserHeader} and {SupplyChainCaller.RoleHeader} (buyer, planner or manager) are required.");

        if (string.IsNullOrWhiteSpace(request.Division))
            return Error(400, "PARAMETER_VALIDATION_FAILED", "division is required.");

        var who = caller!.WithBuyerCodes(store.BuyerCodesFor(caller.User));
        var result = await summary.GetAsync(who, request.Division.Trim(), request.Refresh, cancellationToken).ConfigureAwait(false);

        return Ok(new SummaryResponse(
            result.OpenLines,
            result.Cards.ToDictionary(c => ToCamel(c.Key.ToString()), c => c.Value),
            result.Backlog.Select(b => new BuyerBacklogDto(
                b.Buyer, b.OpenLines, b.NoPo, b.OverdueToOrder, b.Ng, b.AwaitingConfirmation, b.NotUpdated)).ToList(),
            result.LiveAvailable, HttpContext.TraceIdentifier, MspFileOf(request.Division.Trim()), result.NewPosChecked));
    }

    /// <summary>The MSP file the division's lines come from, so the page can say how old the daily columns are.</summary>
    private MspFileDto? MspFileOf(string division) =>
        store!.LastAppliedFile(division) is { } file ? new MspFileDto(file.FileName, file.WrittenAt) : null;

    /// <summary>
    /// The Dashboard trend: the daily figures recorded at each sync over the last N weeks, for what the caller may see.
    /// </summary>
    /// <response code="200">The days with figures, oldest first. A card is null on a day MOVEX could not be read.</response>
    /// <response code="400">Identity headers missing, no division, or `weeks` outside 1 to 52.</response>
    /// <response code="503">The Workbench is not configured.</response>
    [HttpGet("trend")]
    [ProducesResponseType(typeof(TrendResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> Trend([FromQuery] TrendRequest request)
    {
        if (store is null || counts is null) return Task.FromResult(NotConfigured());

        var user = Request.Headers[SupplyChainCaller.UserHeader].ToString();
        var role = Request.Headers[SupplyChainCaller.RoleHeader].ToString();
        if (!SupplyChainCaller.TryParse(user, role, out var caller))
            return Task.FromResult(Error(400, "IDENTITY_REQUIRED",
                $"{SupplyChainCaller.UserHeader} and {SupplyChainCaller.RoleHeader} (buyer, planner or manager) are required."));

        if (string.IsNullOrWhiteSpace(request.Division))
            return Task.FromResult(Error(400, "PARAMETER_VALIDATION_FAILED", "division is required."));
        if (request.Weeks is < 1 or > MaxTrendWeeks)
            return Task.FromResult(Error(400, "PARAMETER_VALIDATION_FAILED", $"weeks must be 1 to {MaxTrendWeeks}."));

        var who = caller!.WithBuyerCodes(store.BuyerCodesFor(caller.User));
        var days = counts.GetTrend(who, request.Division.Trim(), request.Weeks)
            .Select(d => new TrendDayDto(d.Day, d.OpenLines, d.Cards.ToDictionary(c => ToCamel(c.Key.ToString()), c => c.Value), d.RangeMonths))
            .ToList();

        return Task.FromResult<IActionResult>(Ok(new TrendResponse(days, HttpContext.TraceIdentifier)));
    }

    /// <summary>
    /// The Category menu buyers choose from, in order, with the views each entry is offered on (msp, ppw, po).
    /// Retired entries are left out.
    /// </summary>
    /// <response code="200">The active menu.</response>
    /// <response code="503">The Workbench is not configured.</response>
    [HttpGet("categories")]
    [ProducesResponseType(typeof(IReadOnlyList<CategoryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public IActionResult Categories()
    {
        if (store is null) return NotConfigured();

        IReadOnlyList<CategoryDto> menu = store.GetCategories().Select(c => new CategoryDto(c.Name, c.Example, c.Views)).ToList();
        return Ok(menu);
    }

    private static bool TryReadExpected(
        Dictionary<string, string?>? sent, out IReadOnlyDictionary<EntryField, string?>? expected, out string? badKey)
    {
        expected = null;
        badKey = null;
        if (sent is null || sent.Count == 0) return true;

        var map = new Dictionary<EntryField, string?>();
        foreach (var (key, value) in sent)
        {
            if (int.TryParse(key, out _) || !Enum.TryParse<EntryField>(key.Trim(), ignoreCase: true, out var field) ||
                !Enum.IsDefined(field))
            {
                badKey = key;
                return false;
            }
            map[field] = value;
        }
        expected = map;
        return true;
    }

    /// <summary>An enum name, any case. A number ("1") is not a name, and neither is a value outside the enum.</summary>
    private static bool TryReadName<TEnum>(string text, out TEnum value) where TEnum : struct, Enum =>
        Enum.TryParse(text.Trim(), ignoreCase: true, out value) && !int.TryParse(text.Trim(), out _) && Enum.IsDefined(value);

    private static string NamesOf<TEnum>() where TEnum : struct, Enum =>
        string.Join(", ", Enum.GetNames<TEnum>().Select(ToCamel));

    private static string ToCamel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static WorkbenchRowDto ToDto(WorkbenchRow row)
    {
        var l = row.Line;
        return new WorkbenchRowDto(l.LineKey, l.MoOrder, l.MoStartDate, l.Item, l.Description, l.Supplier, l.Customer,
            l.Buyer, l.Type, l.Status, l.BuyStatus, l.ReqQty, l.QtyShort, l.PlannedDate, l.PoLine, l.ClosedDate,
            ToDto(l.Entry), new LiveDto(row.Live.ToString(), row.PoStatus, row.Eta, row.RequestedDate),
            row.OkNg?.ToString().ToUpperInvariant(),
            row.PoAction is { } action ? ToDto(action) : null,
            row.RaisedSinceFile is { } raised ? new RaisedPoDto(raised.Ref.ToString(), raised.Status, raised.Entered) : null,
            row.PoCancelled,
            row.Kind.ToString());
    }

    private static MspRowPoActionDto ToDto(PoActionRow row)
    {
        var a = row.Action;
        return new MspRowPoActionDto(a.ActionCode, PoActionMenu.NameOf(a.ActionCode), a.NewRequiredDate, a.ReportAm,
            row.OtherMrpEntries, a.Warehouse, a.OrderQty, a.ReceivedQty, a.Status, a.OrderSent, a.RequestedDate,
            a.ConfirmedDate, a.DevConfirmDate, a.Buyer, a.Supplier, a.SupplierName, a.WorkingDays, a.MrpActionMessage);
    }

    private static LineEntryDto ToDto(LineEntryRecord? entry) =>
        entry is null
            ? new LineEntryDto(null, null, null, null, null)
            : new LineEntryDto(entry.Category, entry.Details, entry.PlannersNotes, entry.UpdatedBy, entry.UpdatedUtc);

    private IActionResult NotConfigured() =>
        Error(503, "WORKBENCH_NOT_CONFIGURED", "The Workbench database is not configured on this server.");

    private IActionResult Busy(string? message)
    {
        Response.Headers["Retry-After"] = RetryAfterSeconds.ToString();
        return Error(503, "STORE_BUSY", message ?? "The Workbench is busy; please try again in a moment.");
    }

    private IActionResult Error(int status, string code, string message) =>
        StatusCode(status, new ErrorResponse(code, message, HttpContext.TraceIdentifier, DateTime.UtcNow));
}
