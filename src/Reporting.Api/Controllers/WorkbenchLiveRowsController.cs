using Microsoft.AspNetCore.Mvc;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Api.Controllers;

/// <summary>
/// The Workbench's live row types, read from MOVEX as the page loads (nothing is stored but the notes):
/// PPW planned buys and open PO actions. Notes on them are saved through PATCH entry like MSP lines.
///
/// Authentication and identity as <see cref="WorkbenchEntriesController"/>: X-API-Key, plus X-SC-User and X-SC-Role
/// from SM-Portal. A buyer sees the rows of their own buyer codes; planners and managers see all.
/// Without a Workbench database every action answers 503 WORKBENCH_NOT_CONFIGURED.
/// </summary>
[ApiController]
[Route("api/v1/supplychain/workbench")]
[Produces("application/json")]
public sealed class WorkbenchLiveRowsController(
    WorkbenchStore? store = null, PlannedBuysService? plannedBuys = null, PoActionsService? poActions = null,
    PlannedBuysOptions? plannedBuysOptions = null)
    : ControllerBase
{
    /// <summary>
    /// PPW planned buys: release date within the division's window (D 14 days, as Stargile's PPW), or within the long
    /// window for the configured long-window customers. Each row lists the customers whose open MOs use the item.
    /// </summary>
    /// <response code="200">The page. `liveAvailable` is false when MOVEX could not be read; there are then no rows.</response>
    /// <response code="400">Identity headers missing, no division, a division without a PPW window, or an unknown `sort`.</response>
    /// <response code="503">The Workbench is not configured.</response>
    [HttpGet("planned-buys")]
    [ProducesResponseType(typeof(PlannedBuysResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> PlannedBuys([FromQuery] PlannedBuysRequest request, CancellationToken cancellationToken = default)
    {
        if (store is null || plannedBuys is null || plannedBuysOptions is null) return NotConfigured();
        if (!TryReadCaller(out var caller, out var refused)) return refused!;
        if (string.IsNullOrWhiteSpace(request.Division))
            return Error(400, "PARAMETER_VALIDATION_FAILED", "division is required.");

        var division = request.Division.Trim();
        if (plannedBuysOptions.WindowDaysFor(division) is not { } windowDays)
            return Error(400, "PARAMETER_VALIDATION_FAILED", $"Division {division} has no PPW window configured (PlannedBuys:WindowDays).");

        var sort = PlannedBuySort.ReleaseDate;
        if (!string.IsNullOrWhiteSpace(request.Sort) && !TryReadName(request.Sort, out sort))
            return Error(400, "PARAMETER_VALIDATION_FAILED", $"sort must be one of: {NamesOf<PlannedBuySort>()}.");

        var query = new PlannedBuyQuery(division, Blank(request.Buyer), Blank(request.Search), Blank(request.Category),
            request.WithinWindowOnly, sort, request.Descending, request.Page, request.PageSize, request.All);
        var result = await plannedBuys.GetAsync(Scoped(caller!), query, request.Refresh, cancellationToken).ConfigureAwait(false);

        var (page, pageSize) = ListPaging.Reported(query.All, query.EffectivePage, query.EffectivePageSize, result.Total);
        return Ok(new PlannedBuysResponse(result.Rows.Select(ToDto).ToList(), result.Total, page, pageSize, windowDays,
            result.LiveAvailable, HttpContext.TraceIdentifier));
    }

    /// <summary>
    /// Open PO lines with the weekly supplier action report's action (same rules, same names), one row per PO line.
    /// </summary>
    /// <response code="200">The page, with every action type for the Action filter. `liveAvailable` is false when MOVEX could not be read.</response>
    /// <response code="400">Identity headers missing, no division, an unknown action code or an unknown `sort`.</response>
    /// <response code="503">The Workbench is not configured.</response>
    [HttpGet("po-actions")]
    [ProducesResponseType(typeof(PoActionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> PoActions([FromQuery] PoActionsRequest request, CancellationToken cancellationToken = default)
    {
        if (store is null || poActions is null) return NotConfigured();
        if (!TryReadCaller(out var caller, out var refused)) return refused!;
        if (string.IsNullOrWhiteSpace(request.Division))
            return Error(400, "PARAMETER_VALIDATION_FAILED", "division is required.");

        var actions = (request.Actions ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (actions.FirstOrDefault(a => !PoActionCode.IsKnown(a)) is { } unknown)
            return Error(400, "PARAMETER_VALIDATION_FAILED",
                $"'{unknown}' is not an action. Use: {string.Join(", ", PoActionCode.All)}.");

        var sort = PoActionSort.PoLine;
        if (!string.IsNullOrWhiteSpace(request.Sort) && !TryReadName(request.Sort, out sort))
            return Error(400, "PARAMETER_VALIDATION_FAILED", $"sort must be one of: {NamesOf<PoActionSort>()}.");

        var query = new PoActionQuery(request.Division.Trim(), Blank(request.Buyer), Blank(request.Search),
            Blank(request.Category), actions, sort, request.Descending, request.Page, request.PageSize, request.All);
        var result = await poActions.GetAsync(Scoped(caller!), query, request.Refresh, cancellationToken).ConfigureAwait(false);

        var (page, pageSize) = ListPaging.Reported(query.All, query.EffectivePage, query.EffectivePageSize, result.Total);
        return Ok(new PoActionsResponse(result.Rows.Select(ToDto).ToList(), result.Total, page, pageSize, ActionTypes,
            result.LiveAvailable, HttpContext.TraceIdentifier));
    }

    private static readonly IReadOnlyList<PoActionTypeDto> ActionTypes =
        PoActionMenu.Default.Select(d => new PoActionTypeDto(d.Code, d.Name, d.Hint)).ToList();

    private SupplyChainCaller Scoped(SupplyChainCaller caller) => caller.WithBuyerCodes(store!.BuyerCodesFor(caller.User));

    private bool TryReadCaller(out SupplyChainCaller? caller, out IActionResult? refused)
    {
        var user = Request.Headers[SupplyChainCaller.UserHeader].ToString();
        var role = Request.Headers[SupplyChainCaller.RoleHeader].ToString();
        refused = SupplyChainCaller.TryParse(user, role, out caller)
            ? null
            : Error(400, "IDENTITY_REQUIRED",
                $"{SupplyChainCaller.UserHeader} and {SupplyChainCaller.RoleHeader} (buyer, planner or manager) are required.");
        return refused is null;
    }

    private static PlannedBuyRowDto ToDto(PlannedBuyListRow listed)
    {
        var (row, entry) = (listed.Row, listed.Entry);
        var b = row.Buy;
        return new PlannedBuyRowDto(b.Key, b.Division, b.Facility, b.Warehouse, b.Item, b.ItemName, b.PlanOrder, b.PlanSub,
            b.PlanSub2, b.ActionMessage, b.ShortageQty, b.PlanDate, b.ReleaseDate, b.PlanQty, b.Status, b.WarningMessage,
            b.Supplier, b.SupplierName, b.OurReference, b.Currency, b.PurchasePrice, b.GoodsReceivingMethod,
            b.AlternatePlanDate, b.CostPrice, b.ExternalInstruction, b.Mpn, b.Text, b.Buyer, row.Customers,
            row.LongWindowCustomer, row.WithinWindow, ToDto(entry));
    }

    private static PoActionRowDto ToDto(PoActionListRow listed)
    {
        var a = listed.Row.Action;
        return new PoActionRowDto(a.Key, a.Ref.ToString(), a.Warehouse, a.Facility, a.Item, a.ItemDescription, a.OrderQty,
            a.ReceivedQty, a.Status, a.OrderSent, a.RequestedDate, a.ConfirmedDate, a.NewRequiredDate, a.DevConfirmDate,
            a.Buyer, a.Supplier, a.SupplierName, a.WorkingDays, a.ActionCode, PoActionMenu.NameOf(a.ActionCode), a.ReportAm,
            a.MrpActionMessage, listed.Row.OtherMrpEntries, ToDto(listed.Entry));
    }

    private static LineEntryDto ToDto(LineEntryRecord entry) =>
        new(entry.Category, entry.Details, entry.PlannersNotes, entry.UpdatedBy, entry.UpdatedUtc);

    /// <summary>An enum name, any case. A number ("1") is not a name, and neither is a value outside the enum.</summary>
    private static bool TryReadName<TEnum>(string text, out TEnum value) where TEnum : struct, Enum =>
        Enum.TryParse(text.Trim(), ignoreCase: true, out value) && !int.TryParse(text.Trim(), out _) && Enum.IsDefined(value);

    private static string NamesOf<TEnum>() where TEnum : struct, Enum =>
        string.Join(", ", Enum.GetNames<TEnum>().Select(n => char.ToLowerInvariant(n[0]) + n[1..]));

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private IActionResult NotConfigured() =>
        Error(503, "WORKBENCH_NOT_CONFIGURED", "The Workbench database is not configured on this server.");

    private IActionResult Error(int status, string code, string message) =>
        StatusCode(status, new ErrorResponse(code, message, HttpContext.TraceIdentifier, DateTime.UtcNow));
}
