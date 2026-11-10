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
        OkNg? okNg = OkNg.Ok)
    {
        var entry = new LineEntryRecord(null, null, null, updatedUtc is null ? null : "SRXGLOBAL\\x", updatedUtc);
        var line = new WorkbenchLine("9118010|ITEM1|1", "9118010", moStart, "ITEM1", null, null, null, "BUYER1", "C",
            "Late Order", buyStatus, 10m, null, planned, "5308890.1.1", closed, entry);
        return new WorkbenchRow(line, live, live == LiveData.Found ? poStatus : null, null, null, okNg);
    }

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
