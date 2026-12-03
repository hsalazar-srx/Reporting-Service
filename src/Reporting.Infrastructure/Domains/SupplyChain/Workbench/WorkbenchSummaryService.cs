namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// One buyer's row in the backlog table. Ng and AwaitingConfirmation are null when MOVEX could not be read:
/// they are unknown, not zero.
/// </summary>
public sealed record BuyerBacklog(
    string Buyer, int OpenLines, int NoPo, int OverdueToOrder, int? Ng, int? AwaitingConfirmation, int NotUpdated);

/// <summary>
/// The Dashboard's figures. <see cref="OpenLines"/> counts lines still in the MSP output; <see cref="Cards"/> has one
/// count per card (null when it needs MOVEX and MOVEX could not be read). LiveAvailable is false in that case.
/// NewPosChecked is false when POs raised since the MSP file could not be looked for: No PO and Overdue to order are
/// then the file's view.
/// </summary>
public sealed record SummaryResult(
    int OpenLines, IReadOnlyDictionary<Card, int?> Cards, IReadOnlyList<BuyerBacklog> Backlog, bool LiveAvailable,
    bool NewPosChecked = false);

/// <summary>
/// A count per card and a backlog per buyer, for what the caller may see. Built on the same joined rows and card
/// definitions as the list (<see cref="WorkbenchRowsService"/>, <see cref="Cards"/>), so a card's number is the
/// number of lines its list shows.
/// </summary>
public sealed class WorkbenchSummaryService(WorkbenchRowsService rows)
{
    private const string NoBuyer = "(no buyer)";

    public async Task<SummaryResult> GetAsync(
        SupplyChainCaller caller, string division, bool refresh = false, CancellationToken cancellationToken = default)
    {
        var loaded = await rows.LoadAllAsync(caller, new LineQuery(division, OwnerCodes: null, IncludeGone: true), refresh,
            cancellationToken).ConfigureAwait(false);
        var context = rows.NewCardContext();
        var live = loaded.LiveAvailable;

        int? Count(IEnumerable<WorkbenchRow> source, Card card) =>
            Cards.NeedsLive(card) && !live ? null : source.Count(r => Cards.Matches(card, r, context));

        var open = loaded.Rows.Where(r => r.Line.ClosedDate is null).ToList();
        var cards = Enum.GetValues<Card>().ToDictionary(card => card, card => Count(loaded.Rows, card));

        var backlog = open
            .GroupBy(r => BuyerOf(r.Line.Buyer))
            .Select(g => new BuyerBacklog(g.Key, g.Count(), Count(g, Card.NoPo)!.Value, Count(g, Card.OverdueToOrder)!.Value,
                Count(g, Card.Ng), Count(g, Card.AwaitingConfirmation), Count(g, Card.NotUpdated)!.Value))
            .OrderByDescending(b => b.NoPo + b.OverdueToOrder)
            .ThenBy(b => b.Buyer, StringComparer.Ordinal)
            .ToList();

        return new SummaryResult(open.Count, cards, backlog, live, loaded.NewPosChecked);
    }

    /// <summary>Buyer codes are upper case in MOVEX, but MSP text is not trusted to be: one buyer is one row.</summary>
    public static string BuyerOf(string? code) =>
        string.IsNullOrWhiteSpace(code) ? NoBuyer : code.Trim().ToUpperInvariant();
}
