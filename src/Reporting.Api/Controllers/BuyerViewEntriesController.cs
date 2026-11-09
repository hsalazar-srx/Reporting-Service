using Microsoft.AspNetCore.Mvc;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

namespace Reporting.Api.Controllers;

/// <summary>
/// Supply Chain buyer view: a person's entry against a line, and the Category menu.
///
/// Authentication: X-API-Key (ApiKeyMiddleware, applied globally). SM-Portal is the only holder of the key,
/// so it is trusted to say who is calling: X-SC-User (SRXGLOBAL\name) and X-SC-Role (buyer, planner or
/// manager), resolved from the person's AD groups. Which lines a buyer owns comes from the buyer view store.
///
/// Both dependencies are optional: without a DatabasePath the buyer view is not configured and every
/// action answers 503 BUYER_VIEW_NOT_CONFIGURED.
/// </summary>
[ApiController]
[Route("api/v1/supplychain/buyer-view")]
[Produces("application/json")]
public sealed class BuyerViewEntriesController(BuyerViewStore? store = null, LineEntryService? entries = null)
    : ControllerBase
{
    /// <summary>Seconds a client is told to wait before saving again when the store is busy.</summary>
    private const int RetryAfterSeconds = 2;

    /// <summary>
    /// Changes a line's Category, Details or Planners Notes. What each role may change is in
    /// <see cref="SupplyChainPermissions"/>; the request is all-or-nothing.
    /// </summary>
    /// <response code="200">Saved, or nothing to change (`status` says which). Returns the entry.</response>
    /// <response code="400">Identity headers missing, a bad field, a category not on the menu, or text too long.</response>
    /// <response code="403">The caller may not change one of the fields. Nothing was saved.</response>
    /// <response code="404">No such line, or not one the caller may see.</response>
    /// <response code="409">The screen was stale for a field being changed. Returns who changed it and the current entry.</response>
    /// <response code="503">The buyer view is not configured, or another save held the lock; retry after the `Retry-After` seconds.</response>
    [HttpPatch("entry")]
    [ProducesResponseType(typeof(EntrySavedResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(EntryConflictResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public IActionResult Patch([FromBody] EntryUpdateRequest request)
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
        var result = entries.Update(who, request.Division.Trim(), request.LineKey.Trim(),
            new EntryUpdate(request.Category, request.Details, request.PlannersNotes, expected));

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

    /// <summary>The Category menu buyers choose from, in order. Retired entries are left out.</summary>
    /// <response code="200">The active menu.</response>
    /// <response code="503">The buyer view is not configured.</response>
    [HttpGet("categories")]
    [ProducesResponseType(typeof(IReadOnlyList<CategoryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public IActionResult Categories()
    {
        if (store is null) return NotConfigured();

        IReadOnlyList<CategoryDto> menu = store.GetCategories().Select(c => new CategoryDto(c.Name, c.Example)).ToList();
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

    private static LineEntryDto ToDto(LineEntryRecord? entry) =>
        entry is null
            ? new LineEntryDto(null, null, null, null, null)
            : new LineEntryDto(entry.Category, entry.Details, entry.PlannersNotes, entry.UpdatedBy, entry.UpdatedUtc);

    private IActionResult NotConfigured() =>
        Error(503, "BUYER_VIEW_NOT_CONFIGURED", "The buyer view database is not configured on this server.");

    private IActionResult Busy(string? message)
    {
        Response.Headers["Retry-After"] = RetryAfterSeconds.ToString();
        return Error(503, "STORE_BUSY", message ?? "The buyer view is busy; please try again in a moment.");
    }

    private IActionResult Error(int status, string code, string message) =>
        StatusCode(status, new ErrorResponse(code, message, HttpContext.TraceIdentifier, DateTime.UtcNow));
}
