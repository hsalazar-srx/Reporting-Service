using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The Workbench cards, as drawn in the mockup (v4): one definition per card, used both to count a card and to
/// list its lines, so the two cannot disagree. Every card but "Gone from MSP" looks at open lines only.
/// </summary>
public sealed class CardsTests
{
    private static readonly DateOnly Today = new(2026, 11, 10);
    private static readonly DateTime NowUtc = new(2026, 11, 10, 1, 0, 0, DateTimeKind.Utc);
    private static readonly CardContext Context = new(Today, NowUtc, new OkNgPolicy(OkNgPolicyTests.Rules()));

    private static WorkbenchRow Row(
        string? buyStatus = "OK", DateOnly? moStart = null, DateOnly? planned = null, DateOnly? closed = null,
        string? updatedUtc = "2026-11-09T01:00:00", LiveData live = LiveData.Found, string? poStatus = "35",
        OkNg? okNg = OkNg.Ok, RaisedPo? raised = null, bool cancelled = false, int? leadTimeDays = null)
    {
        var entry = new LineEntryRecord(null, null, null, updatedUtc is null ? null : "SRXGLOBAL\\x", updatedUtc);
        var line = new WorkbenchLine("9118010|ITEM1|1", "9118010", moStart, "ITEM1", null, null, null, "BUYER1", "C",
            "Late Order", buyStatus, 10m, null, planned, "5308890.1.1", closed, entry, leadTimeDays);
        return new WorkbenchRow(line, live, live == LiveData.Found ? poStatus : null, null, null, okNg,
            RaisedSinceFile: raised, PoCancelled: cancelled);
    }

    private static readonly RaisedPo RaisedToday =
        new(new PoLineRef("5311696", 1, 0), "15", new DateTime(2026, 11, 10, 10, 30, 0));

    private static bool In(Card card, WorkbenchRow row) => Cards.Matches(card, row, Context);

    // ---- No PO ------------------------------------------------------------------------------

    [Theory]
    [InlineData("No purchase order", true)]
    [InlineData("  no purchase order ", true)]
    [InlineData("Unconfirmed PO", false)]
    [InlineData("OK", false)]
    [InlineData(null, false)]
    public void NoPo_IsALineMspSaysHasNoPurchaseOrder(string? buyStatus, bool expected) =>
        In(Card.NoPo, Row(buyStatus)).Should().Be(expected);

    // ---- Overdue to order -------------------------------------------------------------------
    // On a no-PO line MSP writes Planned Date = today + lead time in weekdays (MSP.php:326): when the goods would
    // arrive if ordered now. Figures below are from the 10 Nov 2026 D100 file.

    private static readonly DateOnly Jan22 = new(2027, 1, 22);   // planned for a 53-weekday lead time

    [Fact]
    public void Overdue_ANoPoLine_ThatWouldArriveAfterItsMoStarts()
    {
        // MO started 4 Jun 2026; ordered today it would arrive 22 Jan 2027.
        In(Card.OverdueToOrder, Row("No purchase order", new DateOnly(2026, 6, 4), planned: Jan22)).Should().BeTrue();
    }

    [Fact]
    public void Overdue_AMoFarEnoughAhead_IsNotOverdue()
    {
        In(Card.OverdueToOrder, Row("No purchase order", new DateOnly(2027, 3, 1), planned: Jan22)).Should().BeFalse();
    }

    [Fact]
    public void Overdue_ArrivingOnTheMoStartDay_IsOnTime() =>
        In(Card.OverdueToOrder, Row("No purchase order", Jan22, planned: Jan22)).Should().BeFalse();

    [Theory]
    [InlineData(false, true)]    // no MO start date
    [InlineData(true, false)]    // no planned date: not guessed
    public void Overdue_WithoutBothDates_IsNotOverdue(bool hasMoStart, bool hasPlanned) =>
        In(Card.OverdueToOrder, Row("No purchase order", hasMoStart ? new DateOnly(2026, 6, 4) : null,
            planned: hasPlanned ? Jan22 : null)).Should().BeFalse();

    [Fact]
    public void Overdue_ALineThatHasAPo_IsNotOverdueToOrder() =>
        // MSP has its own word for a late PO ("Late Order"); that is not this card.
        In(Card.OverdueToOrder, Row("Late Order", new DateOnly(2026, 6, 4), planned: Jan22)).Should().BeFalse();

    // ---- Corrections to the morning file (2026-12-03) -----------------------------------------
    // The file says what MSP saw at 05:30. A PO raised since then takes the line out of No PO; a PO cancelled in
    // MOVEX (status 99) puts it back in, because the buyer's next step is the same: raise a PO (Hector, 2026-12-03).

    [Fact]
    public void NoPo_ALineWithAPoRaisedSinceTheFile_IsNoLongerNoPo()
    {
        In(Card.NoPo, Row("No purchase order", raised: RaisedToday)).Should().BeFalse();
        In(Card.OverdueToOrder, Row("No purchase order", new DateOnly(2026, 6, 4), planned: Jan22, raised: RaisedToday))
            .Should().BeFalse();
    }

    [Fact]
    public void NoPo_ALineWhosePoWasCancelledInMovex_IsNoPo() =>
        In(Card.NoPo, Row("Unconfirmed PO", poStatus: "99", cancelled: true)).Should().BeTrue();

    [Fact]
    public void NoPo_ACancelledPoReplacedByANewOne_IsNotNoPo() =>
        In(Card.NoPo, Row("Unconfirmed PO", poStatus: "99", cancelled: true, raised: RaisedToday)).Should().BeFalse();

    [Fact]
    public void Overdue_ACancelledLine_IsTestedWithTodayPlusItsLeadTimeInWeekdays()
    {
        // Today is Tuesday 10 Nov 2026. 5 weekdays on is Tuesday 17 Nov; MSP's own Planned Date (the old PO's) is ignored.
        var late = Row("Unconfirmed PO", new DateOnly(2026, 11, 16), planned: new DateOnly(2026, 11, 1), poStatus: "99",
            cancelled: true, leadTimeDays: 5);
        var onTime = Row("Unconfirmed PO", new DateOnly(2026, 11, 17), planned: Jan22, poStatus: "99",
            cancelled: true, leadTimeDays: 5);

        In(Card.OverdueToOrder, late).Should().BeTrue();
        In(Card.OverdueToOrder, onTime).Should().BeFalse();
    }

    [Fact]
    public void Overdue_ACancelledLineWithoutALeadTime_IsNotCalledOverdue() =>
        In(Card.OverdueToOrder, Row("Unconfirmed PO", new DateOnly(2026, 6, 4), poStatus: "99", cancelled: true))
            .Should().BeFalse();

    [Theory]
    [InlineData(2026, 11, 13, 1, 2026, 11, 16)]   // Friday + 1 weekday = Monday
    [InlineData(2026, 11, 14, 1, 2026, 11, 16)]   // Saturday + 1 weekday = Monday
    [InlineData(2026, 11, 10, 0, 2026, 11, 10)]
    [InlineData(2026, 11, 10, 10, 2026, 11, 24)]
    public void Weekdays_SkipSaturdayAndSunday_AsMspDoes(int y, int m, int d, int days, int ey, int em, int ed) =>
        Cards.AddWeekdays(new DateOnly(y, m, d), days).Should().Be(new DateOnly(ey, em, ed));

    // ---- NG -----------------------------------------------------------------------------------

    [Fact]
    public void Ng_IsALineOkNgSaysIsNg()
    {
        In(Card.Ng, Row(okNg: OkNg.Ng)).Should().BeTrue();
        In(Card.Ng, Row(okNg: OkNg.Ok)).Should().BeFalse();
    }

    [Fact]
    public void Ng_ALineThatCannotBeKnown_IsNotCountedAsNg() =>
        In(Card.Ng, Row(okNg: null, live: LiveData.Unavailable)).Should().BeFalse();

    // ---- Awaiting confirmation ----------------------------------------------------------------

    [Theory]
    [InlineData("20", true)]    // PO placed, supplier has not confirmed a date
    [InlineData("35", false)]
    public void Awaiting_IsAPoLineAtTheNoEtaStatus(string status, bool expected) =>
        In(Card.AwaitingConfirmation, Row(poStatus: status)).Should().Be(expected);

    [Theory]
    [InlineData(LiveData.None)]
    [InlineData(LiveData.NotInMovex)]
    [InlineData(LiveData.Unavailable)]
    public void Awaiting_WithoutALivePoLine_IsNotAwaiting(LiveData live) =>
        In(Card.AwaitingConfirmation, Row(live: live)).Should().BeFalse();

    // ---- Not updated --------------------------------------------------------------------------

    [Theory]
    [InlineData(null, true)]                     // nobody has ever touched it
    [InlineData("2026-11-02T00:59:59", true)]    // just over 7 days
    [InlineData("2026-11-03T01:00:00", false)]   // exactly 7 days
    [InlineData("2026-11-09T01:00:00", false)]
    public void NotUpdated_IsNoEntryChangeInMoreThanSevenDays(string? updatedUtc, bool expected) =>
        In(Card.NotUpdated, Row(updatedUtc: updatedUtc)).Should().Be(expected);

    [Fact]
    public void NotUpdated_ATimestampThatCannotBeRead_CountsAsNotUpdated() =>
        In(Card.NotUpdated, Row(updatedUtc: "yesterday")).Should().BeTrue();

    // ---- Gone from MSP; and gone lines are in no other card -----------------------------------

    [Fact]
    public void Gone_IsALineThatLeftTheMspOutput()
    {
        In(Card.Gone, Row(closed: new DateOnly(2026, 11, 5))).Should().BeTrue();
        In(Card.Gone, Row()).Should().BeFalse();
    }

    [Theory]
    [InlineData(Card.NoPo)]
    [InlineData(Card.OverdueToOrder)]
    [InlineData(Card.Ng)]
    [InlineData(Card.AwaitingConfirmation)]
    [InlineData(Card.NotUpdated)]
    public void AGoneLine_IsInNoOtherCard(Card card)
    {
        var gone = Row("No purchase order", new DateOnly(2026, 6, 4), planned: Jan22, closed: new DateOnly(2026, 11, 5),
            updatedUtc: null, poStatus: "20", okNg: OkNg.Ng);

        In(card, gone).Should().BeFalse();
    }

    [Theory]
    [InlineData(Card.Ng, true)]
    [InlineData(Card.AwaitingConfirmation, true)]
    [InlineData(Card.NoPo, false)]
    [InlineData(Card.OverdueToOrder, false)]
    [InlineData(Card.NotUpdated, false)]
    [InlineData(Card.Gone, false)]
    public void OnlyTheCardsThatReadThePoStatusOrEta_NeedMovex(Card card, bool expected) =>
        Cards.NeedsLive(card).Should().Be(expected);

    [Fact]
    public void AnUnknownCard_IsRefused() =>
        FluentActions.Invoking(() => Cards.Matches((Card)99, Row(), Context)).Should().Throw<ArgumentOutOfRangeException>();
}
