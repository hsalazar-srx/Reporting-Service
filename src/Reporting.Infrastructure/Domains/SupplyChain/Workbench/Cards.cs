using System.Globalization;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// The Workbench's stat cards. Each is a one-click filter on the list and a count on the Dashboard.
/// MRP actions and PPW planned buys join when those rows exist (PRs C and D).
/// </summary>
public enum Card
{
    /// <summary>MSP lines that have no purchase order yet.</summary>
    NoPo,

    /// <summary>No-PO lines that would arrive after their MO starts even if ordered today.</summary>
    OverdueToOrder,

    /// <summary>Lines whose OK/NG is NG: no ETA, or an ETA after the MO starts.</summary>
    Ng,

    /// <summary>A PO exists but the supplier has not confirmed a date (PO status 20).</summary>
    AwaitingConfirmation,

    /// <summary>No change to the line's entry in more than a week.</summary>
    NotUpdated,

    /// <summary>Lines that have dropped out of the MSP output. Kept for reference.</summary>
    Gone,
}

/// <summary>What the cards need besides the row: today's date, the time now (UTC) and the OK/NG policy.</summary>
public sealed record CardContext(DateOnly Today, DateTime NowUtc, IOkNgPolicy Policy);

/// <summary>
/// One definition per card, used both to count it and to list its lines, so the number on a card is always the
/// number of lines the card shows.
///
/// Every card but <see cref="Card.Gone"/> looks at open lines only; a gone line is in "Gone from MSP" and nowhere else.
///
/// Where the definitions come from (legacy MSP, read 2026-11-10; the 10 Nov 2026 D100 file agrees):
///  - "No purchase order" is the Buy Status MSP writes for an item that needs a PO and has none
///    (Model/MSP.php:332).
///  - "Unconfirmed PO" is MSP's name for a PO line at status 20 (MSP.php:270-275), which is why Awaiting
///    confirmation uses the statuses that carry no ETA.
///  - On a no-PO line MSP writes Planned Date as today plus the item's lead time in weekdays (MSP.php:326), the
///    day the goods would arrive if ordered now. MSP calls a PO "Late Order" when its planned date is after the
///    MO's material due date (MSP.php:282); the same test on a no-PO line is "overdue to order": Planned Date
///    after MO Start. Using MSP's own Planned Date avoids re-doing the weekday arithmetic.
/// Not from MSP: the 7-day window of Not updated (mockup v4, to confirm with Ruwani and Kar Mei).
///
/// Corrected during the day (2026-12-03), so No PO and Overdue to order are partly live:
///  - a line with a PO raised for its item since the file (<see cref="WorkbenchRow.RaisedSinceFile"/>) leaves both;
///  - a line whose PO is cancelled in MOVEX (<see cref="WorkbenchRow.PoCancelled"/>) joins No PO (Hector, 2026-12-03:
///    the buyer's next step is the same, raise a PO). Its Planned Date in the file is the cancelled PO's, so Overdue to
///    order works out MSP's no-PO date itself: today plus the line's lead time in weekdays.
/// When MOVEX cannot be read neither correction is made, and the cards are the file's view.
/// </summary>
public static class Cards
{
    public const string NoPoBuyStatus = "No purchase order";

    /// <summary>A line with no entry change in more than this many days is "not updated".</summary>
    public const int NotUpdatedAfterDays = 7;

    private const string StampFormat = "yyyy-MM-ddTHH:mm:ss";

    /// <summary>Whether the card can only be worked out with MOVEX's answer (the PO status or the ETA).</summary>
    public static bool NeedsLive(Card card) => card is Card.Ng or Card.AwaitingConfirmation;

    public static bool Matches(Card card, WorkbenchRow row, CardContext context)
    {
        if (!Enum.IsDefined(card)) throw new ArgumentOutOfRangeException(nameof(card), card, "Unknown card.");

        var line = row.Line;
        if (card == Card.Gone) return line.ClosedDate is not null;
        if (line.ClosedDate is not null) return false;

        return card switch
        {
            Card.NoPo => IsNoPo(row),
            Card.OverdueToOrder => IsNoPo(row) && ArrivesAfterMoStarts(row, context.Today),
            Card.Ng => row.OkNg == OkNg.Ng,
            Card.AwaitingConfirmation => row.Live == LiveData.Found && context.Policy.IsAwaitingConfirmation(row.PoStatus),
            Card.NotUpdated => IsNotUpdated(line.Entry.UpdatedUtc, context.NowUtc),
            _ => throw new ArgumentOutOfRangeException(nameof(card), card, "Unknown card."),
        };
    }

    private static bool IsNoPo(WorkbenchRow row) =>
        row.RaisedSinceFile is null && (row.PoCancelled || IsNoPoBuyStatus(row.Line.BuyStatus));

    private static bool ArrivesAfterMoStarts(WorkbenchRow row, DateOnly today)
    {
        var line = row.Line;
        var arrives = row.PoCancelled
            ? line.LeadTimeDays is { } days ? AddWeekdays(today, days) : (DateOnly?)null
            : line.PlannedDate;
        return ArrivesAfterMoStarts(arrives, line.MoStartDate);
    }

    /// <summary>
    /// The day <paramref name="days"/> weekdays after <paramref name="from"/>, Saturdays and Sundays skipped and public
    /// holidays not: MSP's own <c>strtotime("+N weekdays")</c> (MSP.php:326).
    /// </summary>
    public static DateOnly AddWeekdays(DateOnly from, int days)
    {
        var day = from;
        while (days > 0)
        {
            day = day.AddDays(1);
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) days--;
        }
        return day;
    }

    /// <summary>
    /// Whether MSP's Buy Status says the line has no purchase order. The one definition: the live cards and the
    /// trend rebuilt from past MSP files both use it.
    /// </summary>
    public static bool IsNoPoBuyStatus(string? buyStatus) =>
        string.Equals(buyStatus?.Trim(), NoPoBuyStatus, StringComparison.OrdinalIgnoreCase);

    /// <summary>Arriving on the MO start day is on time; without both dates the line is not called overdue.</summary>
    public static bool ArrivesAfterMoStarts(DateOnly? plannedDate, DateOnly? moStartDate) =>
        plannedDate is { } planned && moStartDate is { } start && planned > start;

    private static bool IsNotUpdated(string? updatedUtc, DateTime nowUtc) =>
        !DateTime.TryParseExact(updatedUtc, StampFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var updated) ||
        nowUtc - updated > TimeSpan.FromDays(NotUpdatedAfterDays);
}
