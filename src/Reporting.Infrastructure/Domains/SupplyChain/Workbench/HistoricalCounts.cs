using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// The Dashboard figures of a past day, worked out from that day's MSP file, for the days before the daily figures
/// were being kept. Per buyer: the open lines, and three of the trended cards: No PO, Overdue to order and
/// Awaiting confirmation.
///
/// They are the numbers the cards would have shown that morning, because they use the same definitions
/// (<see cref="Cards"/>) over the same rows (component rows only: the store skips MO header rows):
///  - No PO and Overdue to order read only MSP's own columns (Buy Status, Planned Date, MO Start Date).
///  - Awaiting confirmation reads the file's Status column, which holds the PO line's status as MOVEX had it when MSP
///    ran (MSP.php:264-265, hotfix base: <c>getStatus() == 20</c> is labelled "Unconfirmed PO"; the reader's
///    fixtures show the column carrying "35", "51", "20"). The live card reads the same status from MOVEX, so a
///    day's figure agrees with what the card showed, as the cross-check test confirms.
///
/// NG and Not updated are not worked out: NG needs the PO's confirmed date from MOVEX, and Not updated needs when
/// each line's entry last changed, neither of which a past file holds. They are left out, so the trend shows a gap
/// there, never a zero.
/// </summary>
public static class HistoricalCounts
{
    /// <summary>Every figure for the day; empty when the file has no component rows.</summary>
    public static IReadOnlyList<DailyCountRow> FromLines(IEnumerable<MspOutputLine> lines, IOkNgPolicy policy)
    {
        var rows = new List<DailyCountRow>();
        foreach (var buyer in lines
                     .Where(l => !l.IsMoHeader)
                     .GroupBy(l => WorkbenchSummaryService.BuyerOf(l.Buyer))
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var noPo = buyer.Where(l => Cards.IsNoPoBuyStatus(l.BuyStatus)).ToList();

            rows.Add(new DailyCountRow(buyer.Key, DailyCountRow.OpenKind, DailyCountRow.OpenBucket, buyer.Count()));
            rows.Add(CardRow(buyer.Key, Card.NoPo, noPo.Count));
            rows.Add(CardRow(buyer.Key, Card.OverdueToOrder,
                noPo.Count(l => Cards.ArrivesAfterMoStarts(l.PlannedDate, l.MoStartDate))));
            rows.Add(CardRow(buyer.Key, Card.AwaitingConfirmation,
                buyer.Count(l => !Cards.IsNoPoBuyStatus(l.BuyStatus) && policy.IsAwaitingConfirmation(l.Status))));
        }

        return rows;
    }

    private static DailyCountRow CardRow(string buyer, Card card, int count) =>
        new(buyer, DailyCountRow.CardKind, card.ToString(), count);
}
