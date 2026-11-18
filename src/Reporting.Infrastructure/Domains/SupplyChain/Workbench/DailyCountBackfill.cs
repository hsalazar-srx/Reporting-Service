using Microsoft.Extensions.Logging;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// One day the backfill looked at. OpenLines and Buyers are what was (or would be) written. RangeMonths is how many
/// months of MO starts the day's file held, read from its name (null = the name did not say, or the file was not read).
/// </summary>
public sealed record BackfillDay(
    DateOnly Day, string File, string Outcome, int OpenLines, int Buyers, string? Message, int? RangeMonths = null)
{
    public const string Written = "Written";
    public const string WouldWrite = "WouldWrite";
    public const string Skipped = "Skipped";
    public const string Failed = "Failed";
}

/// <summary>
/// What a backfill call did. <see cref="AlreadyHadFigures"/> counts days with a file whose figures exist already (not
/// read, not changed); <see cref="Remaining"/> counts days still to do after this call's batch.
/// </summary>
public sealed record BackfillReport(
    string Division, DateOnly From, DateOnly To, bool DryRun,
    IReadOnlyList<BackfillDay> Days, int AlreadyHadFigures, int Remaining);

/// <summary>
/// Fills the Dashboard trend for the days before the daily figures were kept, from the scheduled MSP files already in
/// the Output folder (see <see cref="HistoricalCounts"/> for what a file can and cannot tell).
///
/// It only fills gaps: a day that has figures from any source is never read and never changed, and today is left to
/// the sync, so running it again, or while the sync runs, is harmless. The file for a day is the one the sync would have
/// picked (<see cref="WorkbenchSync.EarliestDailyFilePerDay"/>), under its write date. Newest days first, a batch at a
/// time, so each call is short; the report says how many are left.
///
/// Reads the Output folder only. The caller connects to the share first, as the sync does.
/// </summary>
public sealed class DailyCountBackfill(
    WorkbenchSyncOptions options,
    WorkbenchStore store,
    IOkNgPolicy policy,
    Func<string, string, string, IEnumerable<MspOutputCandidate>> listFiles,
    Func<string, MspOutputFile> readFile,
    TimeProvider clock,
    ILogger<DailyCountBackfill> logger)
{
    public const int DefaultWeeks = 26;
    public const int MaxWeeks = 52;
    public const int DefaultMaxFiles = 20;
    public const int MaxFilesPerCall = 50;

    public BackfillReport Run(string division, int weeks, bool dryRun, int maxFiles)
    {
        if (weeks is < 1 or > MaxWeeks)
            throw new ArgumentOutOfRangeException(nameof(weeks), weeks, $"Weeks must be 1 to {MaxWeeks}.");
        if (maxFiles is < 1 or > MaxFilesPerCall)
            throw new ArgumentOutOfRangeException(nameof(maxFiles), maxFiles, $"Files per call must be 1 to {MaxFilesPerCall}.");

        division = (division ?? string.Empty).Trim().ToUpperInvariant();
        if (!options.DivisionsToSync.Contains(division, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Division '{division}' is not one of the synced divisions.", nameof(division));

        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var from = today.AddDays(-7 * weeks);
        var to = today.AddDays(-1);

        var candidates = WorkbenchSync.EarliestDailyFilePerDay(listFiles(options.OutputFolder, division, options.Company), division, options.Company)
            .Select(file => (Day: DateOnly.FromDateTime(file.WrittenAt), File: file))
            .Where(c => c.Day >= from && c.Day <= to)
            .ToList();

        var alreadyHad = candidates.Count(c => store.HasAnyDailyCounts(c.Day, division));
        var todo = candidates.Where(c => !store.HasAnyDailyCounts(c.Day, division)).ToList();
        var batch = todo.Take(maxFiles).ToList();

        var days = batch.Select(c => Process(division, c.Day, c.File, dryRun)).ToList();

        logger.LogInformation(
            "[Backfill] {Division} {From} to {To}{Mode}: {Written} written, {Failed} failed, {AlreadyHad} already had figures, {Remaining} left",
            division, from, to, dryRun ? " (dry run)" : string.Empty,
            days.Count(d => d.Outcome is BackfillDay.Written or BackfillDay.WouldWrite),
            days.Count(d => d.Outcome == BackfillDay.Failed), alreadyHad, todo.Count - batch.Count);

        return new BackfillReport(division, from, to, dryRun, days, alreadyHad, todo.Count - batch.Count);
    }

    private BackfillDay Process(string division, DateOnly day, MspOutputCandidate file, bool dryRun)
    {
        var name = Path.GetFileName(file.Path);
        IReadOnlyList<DailyCountRow> rows;
        try
        {
            rows = HistoricalCounts.FromLines(readFile(file.Path).Lines, policy);
        }
        catch (Exception ex) when (ex is MspOutputFormatException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("[Backfill] {Division} {Day} {File}: {Message}", division, day, name, ex.Message);
            return new BackfillDay(day, name, BackfillDay.Failed, 0, 0, ex.Message);
        }

        if (rows.Count == 0)
            return new BackfillDay(day, name, BackfillDay.Failed, 0, 0, "The file has no lines, so it cannot stand for a day with open lines.");

        var open = rows.Where(r => r.Kind == DailyCountRow.OpenKind).Sum(r => r.Count);
        var buyers = rows.Select(r => r.Buyer).Distinct().Count();
        var range = MspOutputFileName.TryParse(file.Path, out var parsed) ? parsed!.MonthsAhead(day) : null;
        if (dryRun)
            return new BackfillDay(day, name, BackfillDay.WouldWrite, open, buyers, null, range);

        return store.AddDailyCountsIfAbsent(day, division, rows, range)
            ? new BackfillDay(day, name, BackfillDay.Written, open, buyers, null, range)
            : new BackfillDay(day, name, BackfillDay.Skipped, open, buyers, "Figures for the day appeared while the backfill ran; left as they are.", range);
    }
}
