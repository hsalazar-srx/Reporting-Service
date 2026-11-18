using Microsoft.AspNetCore.Mvc;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Api.Controllers;

/// <summary>
/// Supply Chain Workbench: the daily sync of the legacy MSP report into the Workbench store.
/// Pages and the edit API come later; for now this only starts and reports the sync.
///
/// Authentication: X-API-Key header (ApiKeyMiddleware, applied globally).
/// </summary>
[ApiController]
[Route("api/v1/supplychain/workbench")]
[Produces("application/json")]
public sealed class WorkbenchController(
    WorkbenchSyncService syncService, ILogger<WorkbenchController> logger, DailyCountBackfillService? backfill = null)
    : ControllerBase
{
    /// <summary>
    /// Runs the sync now. Called by a Windows scheduled task on SRXWEBAPP1 after MSP's 05:30 run,
    /// as the safety net for the in-process timer. A file already applied is skipped, so calling
    /// it again is harmless.
    /// </summary>
    /// <response code="200">Sync ran (or another run was in progress). Inspect `state` and `results`.</response>
    /// <response code="401">Missing or invalid X-API-Key.</response>
    /// <response code="503">Sync is disabled (WorkbenchSync:Enabled=false), or a division failed.</response>
    [HttpPost("sync")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Sync(CancellationToken ct)
    {
        var status = await syncService.RunNowAsync(ct).ConfigureAwait(false);
        logger.LogInformation("[WorkbenchController] Sync requested: {State}", status.State);
        return Respond(status);
    }

    /// <summary>The last sync's outcome, without running one.</summary>
    [HttpGet("sync")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Status() => Ok(Body(syncService.LastStatus));

    /// <summary>
    /// Fills the Dashboard trend for past days from the daily MSP files already in the Output folder. Operator use
    /// (API key); SM-Portal does not call it. Only fills gaps: a day that has figures is never read or changed, and
    /// today is left to the sync, so it is safe to repeat. Newest days first, at most <paramref name="maxFiles"/> a call;
    /// call again until `remaining` is 0. Dry run by default: pass dryRun=false to write.
    /// </summary>
    /// <response code="200">Done (or the dry-run preview). Inspect `days`, `alreadyHadFigures` and `remaining`.</response>
    /// <response code="400">Weeks, batch size or division makes no sense.</response>
    /// <response code="409">Another backfill is running.</response>
    /// <response code="503">The Workbench is not configured, or the MSP Output folder could not be read.</response>
    [HttpPost("backfill")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Backfill(
        [FromQuery] string division = "D",
        [FromQuery] int weeks = DailyCountBackfill.DefaultWeeks,
        [FromQuery] bool dryRun = true,
        [FromQuery] int maxFiles = DailyCountBackfill.DefaultMaxFiles,
        CancellationToken ct = default)
    {
        if (backfill is null)
            return Error(503, "WORKBENCH_NOT_CONFIGURED",
                "The Workbench is not configured on this server: a backfill needs both WorkbenchSync:DatabasePath and WorkbenchSync:OutputFolder.");

        try
        {
            // Reads files over the network: off the request thread.
            var report = await Task.Run(() => backfill.TryRun(division, weeks, dryRun, maxFiles), ct).ConfigureAwait(false);
            if (report is null)
                return Error(409, "BACKFILL_RUNNING", "A backfill is already running; try again when it has finished.");

            logger.LogInformation("[WorkbenchController] Backfill {Division}: {Days} days, {Remaining} left, dry run {DryRun}",
                report.Division, report.Days.Count, report.Remaining, report.DryRun);
            return Ok(Body(report));
        }
        catch (ArgumentException ex)
        {
            return Error(400, "INVALID_REQUEST", ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "[WorkbenchController] Backfill could not read the MSP Output folder");
            return Error(503, "MSP_OUTPUT_UNREACHABLE", ex.Message);
        }
    }

    private object Body(BackfillReport report) => new
    {
        division = report.Division,
        from = report.From,
        to = report.To,
        dryRun = report.DryRun,
        alreadyHadFigures = report.AlreadyHadFigures,
        remaining = report.Remaining,
        days = report.Days.Select(d => new
        {
            day = d.Day, file = d.File, outcome = d.Outcome, openLines = d.OpenLines, buyers = d.Buyers, message = d.Message,
            rangeMonths = d.RangeMonths,
        }),
        correlationId = HttpContext.TraceIdentifier,
    };

    private IActionResult Error(int status, string code, string message) =>
        StatusCode(status, new ErrorResponse(code, message, HttpContext.TraceIdentifier, DateTime.UtcNow));

    private IActionResult Respond(WorkbenchSyncStatus status) =>
        // Non-200 so the scheduled task's failure check catches a disabled or broken sync.
        status.State is WorkbenchSyncState.Disabled or WorkbenchSyncState.Failed
            ? StatusCode(StatusCodes.Status503ServiceUnavailable, Body(status))
            : Ok(Body(status));

    private object Body(WorkbenchSyncStatus status) => new
    {
        state = status.State.ToString(),
        lastRunUtc = status.LastRunUtc,
        error = status.Error,
        results = status.Results.Select(r => new
        {
            division = r.Division,
            file = r.FileName,
            result = r.Result,
            message = r.Message,
            rowsRead = r.RowsRead,
            linesNew = r.LinesNew,
            linesUpdated = r.LinesUpdated,
            linesClosed = r.LinesClosed,
            linesReopened = r.LinesReopened,
        }),
        correlationId = HttpContext.TraceIdentifier,
    };
}
