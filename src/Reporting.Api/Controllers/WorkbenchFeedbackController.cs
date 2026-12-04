using Microsoft.AspNetCore.Mvc;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Api.Controllers;

/// <summary>
/// Supply Chain Workbench feedback and bugs (<see cref="FeedbackService"/>): raise an item, list them, and, for managers,
/// set an item's status and answer it.
///
/// Authentication and identity as for every Workbench endpoint: X-API-Key (SM-Portal holds it), and the trusted
/// X-SC-User and X-SC-Role headers. Without a Workbench store every call answers 503 WORKBENCH_NOT_CONFIGURED.
/// </summary>
[ApiController]
[Route("api/v1/supplychain/workbench/feedback")]
[Produces("application/json")]
public sealed class WorkbenchFeedbackController(FeedbackService? feedback = null) : ControllerBase
{
    private const int RetryAfterSeconds = 2;

    /// <summary>Raise an item. Any Workbench role, test accounts included.</summary>
    /// <response code="201">Saved; the item as stored.</response>
    /// <response code="400">Identity headers missing, an unknown kind, no text, a context that is not a JSON object, or too long.</response>
    /// <response code="503">The Workbench is not configured, or its store is busy (Retry-After).</response>
    [HttpPost]
    [ProducesResponseType(typeof(FeedbackSavedResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public IActionResult Create([FromBody] FeedbackCreateRequest request)
    {
        if (feedback is null) return NotConfigured();
        if (Caller() is not { } caller) return IdentityRequired();

        var context = request.Context is { } json && json.ValueKind != System.Text.Json.JsonValueKind.Null ? json.GetRawText() : null;
        return Answer(feedback.Submit(caller, request.Kind, request.Text, context), StatusCodes.Status201Created);
    }

    /// <summary>Every item, newest first. Everyone sees every item.</summary>
    /// <response code="200">The items, and the kinds and statuses the screen offers.</response>
    /// <response code="400">Identity headers missing, or a status that is not one of the five.</response>
    /// <response code="503">The Workbench is not configured.</response>
    [HttpGet]
    [ProducesResponseType(typeof(FeedbackListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public IActionResult List([FromQuery] FeedbackListRequest request)
    {
        if (feedback is null) return NotConfigured();
        if (Caller() is not { } caller) return IdentityRequired();

        if (!string.IsNullOrWhiteSpace(request.Status) && FeedbackStatus.Normalise(request.Status) is null)
            return Error(400, "PARAMETER_VALIDATION_FAILED",
                $"status must be one of: {string.Join(", ", FeedbackStatus.All)}.");

        var items = feedback.List(request.Status, request.Mine ? caller.User : null);
        return Ok(new FeedbackListResponse(items.Select(ToDto).ToList(), FeedbackKind.All, FeedbackStatus.All,
            HttpContext.TraceIdentifier));
    }

    /// <summary>Set an item's status and, optionally, answer it. Managers only.</summary>
    /// <response code="200">Saved; the item as stored.</response>
    /// <response code="400">Identity headers missing, an unknown status, or an answer that is too long.</response>
    /// <response code="403">The caller is not a manager.</response>
    /// <response code="404">No such item.</response>
    /// <response code="503">The Workbench is not configured, or its store is busy (Retry-After).</response>
    [HttpPatch("{id:long}")]
    [ProducesResponseType(typeof(FeedbackSavedResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status503ServiceUnavailable)]
    public IActionResult Update(long id, [FromBody] FeedbackUpdateRequest request)
    {
        if (feedback is null) return NotConfigured();
        if (Caller() is not { } caller) return IdentityRequired();

        return Answer(feedback.ChangeStatus(caller, id, request.Status, request.Response), StatusCodes.Status200OK);
    }

    private SupplyChainCaller? Caller() =>
        SupplyChainCaller.TryParse(Request.Headers[SupplyChainCaller.UserHeader].ToString(),
            Request.Headers[SupplyChainCaller.RoleHeader].ToString(), out var caller)
            ? caller
            : null;

    private IActionResult Answer(FeedbackResult result, int savedStatus) => result.Outcome switch
    {
        FeedbackOutcome.Saved => StatusCode(savedStatus, new FeedbackSavedResponse(ToDto(result.Item!), HttpContext.TraceIdentifier)),
        FeedbackOutcome.Invalid => Error(400, "PARAMETER_VALIDATION_FAILED", result.Message ?? "The request is not valid."),
        FeedbackOutcome.TooLong => Error(400, "TEXT_TOO_LONG", result.Message ?? "The text is too long."),
        FeedbackOutcome.Forbidden => Error(403, "FEEDBACK_MANAGERS_ONLY", result.Message ?? "Only managers change feedback."),
        FeedbackOutcome.NotFound => Error(404, "FEEDBACK_NOT_FOUND", result.Message ?? "No such feedback item."),
        FeedbackOutcome.Busy => Busy(result.Message),
        _ => throw new InvalidOperationException($"Unhandled feedback outcome {result.Outcome}."),
    };

    private static FeedbackDto ToDto(FeedbackItem i) =>
        new(i.Id, i.CreatedUtc, i.CreatedBy, i.Role, i.Kind, i.Text, i.Context, i.Status, i.StatusBy, i.StatusUtc, i.Response);

    private IActionResult IdentityRequired() =>
        Error(400, "IDENTITY_REQUIRED",
            $"{SupplyChainCaller.UserHeader} and {SupplyChainCaller.RoleHeader} (buyer, planner or manager) are required.");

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
