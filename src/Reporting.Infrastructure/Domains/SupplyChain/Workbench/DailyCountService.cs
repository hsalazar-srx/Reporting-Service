using Microsoft.Extensions.Logging;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>What writing a day's figures did. LiveAvailable is false when MOVEX could not be read.</summary>
public sealed record DailyCountOutcome(bool Written, bool LiveAvailable);

/// <summary>
/// One day of the trend. A card is null when that day's figures were written without MOVEX. RangeMonths is how many
/// months of MO starts the day's MSP file held (null = unknown); a change from one day to the next means the figures
/// either side are not comparable line for line.
/// </summary>
public sealed record TrendDay(DateOnly Day, int OpenLines, IReadOnlyDictionary<Card, int?> Cards, int? RangeMonths);

/// <summary>
/// The daily figures behind the Dashboard trend: after each sync, one row per buyer and bucket (open lines and
/// each trended card) is stored for the day, so the trend never has to be rebuilt from history MOVEX no longer
/// holds. The figures come from <see cref="WorkbenchSummaryService"/>, so a trend point is the number the card
/// showed that day.
///
/// If MOVEX cannot be read when a day is written, the cards that need it (NG, Awaiting confirmation) are left
/// out, not written as zero: the trend shows a gap. Later checks the same day try again until the day has them.
/// Gone lines are not trended: a card that counts lines leaving the output says nothing about the backlog.
/// </summary>
public sealed class DailyCountService(
    WorkbenchStore store,
    WorkbenchSummaryService summary,
    TimeProvider clock,
    ILogger<DailyCountService> logger)
{
    /// <summary>The cards the trend draws.</summary>
    public static readonly IReadOnlyList<Card> TrendCards =
        [Card.NoPo, Card.OverdueToOrder, Card.Ng, Card.AwaitingConfirmation, Card.NotUpdated];

    /// <summary>Counts every line, whoever owns it: a manager's view with no buyer codes.</summary>
    private static readonly SupplyChainCaller EveryLine = new("system", SupplyChainRole.Manager, []);

    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    /// <summary>
    /// Writes today's figures for a division. Unless <paramref name="force"/>, does nothing when today already has
    /// figures that include MOVEX's (nothing is read at all then).
    /// </summary>
    public async Task<DailyCountOutcome> WriteAsync(string division, bool force, CancellationToken cancellationToken = default)
    {
        var day = Today;
        if (!force && store.HasLiveDailyCounts(day, division))
            return new DailyCountOutcome(Written: false, LiveAvailable: true);

        var result = await summary.GetAsync(EveryLine, division, refresh: true, cancellationToken).ConfigureAwait(false);

        var rows = new List<DailyCountRow>();
        foreach (var buyer in result.Backlog)
        {
            rows.Add(new DailyCountRow(buyer.Buyer, DailyCountRow.OpenKind, DailyCountRow.OpenBucket, buyer.OpenLines));
            Add(rows, buyer.Buyer, Card.NoPo, buyer.NoPo);
            Add(rows, buyer.Buyer, Card.OverdueToOrder, buyer.OverdueToOrder);
            Add(rows, buyer.Buyer, Card.Ng, buyer.Ng);
            Add(rows, buyer.Buyer, Card.AwaitingConfirmation, buyer.AwaitingConfirmation);
            Add(rows, buyer.Buyer, Card.NotUpdated, buyer.NotUpdated);
        }

        store.ReplaceDailyCounts(day, division, rows);
        logger.LogInformation("[DailyCount] {Division} {Day}: {Buyers} buyers, MOVEX {Live}",
            division, day, result.Backlog.Count, result.LiveAvailable ? "read" : "unavailable (NG and Awaiting left out)");
        return new DailyCountOutcome(Written: true, result.LiveAvailable);
    }

    /// <summary>
    /// The hook after a sync. A file just applied always rewrites today (the lines changed); a file already
    /// applied writes only if today has no figures with MOVEX yet. Anything else (no file, a failed run) writes
    /// nothing. One division failing is logged and does not stop the others, and never fails the sync.
    /// </summary>
    public async Task AfterSyncAsync(IReadOnlyList<SyncRunResult> results, CancellationToken cancellationToken = default)
    {
        foreach (var result in results)
        {
            var applied = result.Result == SyncRunResult.Applied;
            var alreadyApplied = result.Result == SyncRunResult.Skipped && !string.IsNullOrEmpty(result.FileName);
            if (!applied && !alreadyApplied) continue;

            try
            {
                await WriteAsync(result.Division, force: applied, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "[DailyCount] Could not write the figures for {Division}", result.Division);
            }
        }
    }

    /// <summary>
    /// The days with figures in the last <paramref name="weeks"/> weeks (including today), oldest first, for what
    /// the caller may see: every buyer for a planner or manager, their own codes for a buyer.
    /// </summary>
    public IReadOnlyList<TrendDay> GetTrend(SupplyChainCaller caller, string division, int weeks)
    {
        var today = Today;
        var from = today.AddDays(-7 * weeks);
        var totals = store.ReadDailyCounts(division, from, today, caller.VisibleBuyerCodes);
        var ranges = store.ReadDailyScopes(division, from, today);

        return totals
            .GroupBy(t => t.Day)
            .Select(day =>
            {
                int? Figure(Card card) => day
                    .Where(t => t.Kind == DailyCountRow.CardKind && t.Bucket == card.ToString())
                    .Select(t => (int?)t.Count).SingleOrDefault();

                var open = day.Where(t => t.Kind == DailyCountRow.OpenKind).Sum(t => t.Count);
                return new TrendDay(day.Key, open, TrendCards.ToDictionary(card => card, Figure), ranges.GetValueOrDefault(day.Key));
            })
            .OrderBy(d => d.Day)
            .ToList();
    }

    private static void Add(List<DailyCountRow> rows, string buyer, Card card, int? count)
    {
        if (count is { } value)
            rows.Add(new DailyCountRow(buyer, DailyCountRow.CardKind, card.ToString(), value));
    }
}
