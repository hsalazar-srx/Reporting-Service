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
        string? buyStatus = "Open PO", DateOnly? moStart = null, int? lead = null, DateOnly? closed = null,
        string? updatedUtc = "2026-11-09T01:00:00", LiveData live = LiveData.Found, string? poStatus = "35",
        OkNg? okNg = OkNg.Ok)
    {
        var entry = new LineEntryRecord(null, null, null, updatedUtc is null ? null : "SRXGLOBAL\\x", updatedUtc);
        var line = new WorkbenchLine("9118010|ITEM1|1", "9118010", moStart, "ITEM1", null, null, null, "BUYER1", "C",
            "Late Order", buyStatus, lead, 10m, null, null, "5308890.1.1", closed, entry);
        return new WorkbenchRow(line, live, live == LiveData.Found ? poStatus : null, null, null, okNg);
    }

    private static bool In(Card card, WorkbenchRow row) => Cards.Matches(card, row, Context);

    // ---- No PO ------------------------------------------------------------------------------

    [Theory]
    [InlineData("No purchase order", true)]
    [InlineData("  no purchase order ", true)]
    [InlineData("Unconfirmed PO", false)]
    [InlineData("Open PO", false)]
    [InlineData(null, false)]
    public void NoPo_IsALineMspSaysHasNoPurchaseOrder(string? buyStatus, bool expected) =>
        In(Card.NoPo, Row(buyStatus)).Should().Be(expected);

    // ---- Overdue to order -------------------------------------------------------------------

    [Fact]
    public void Overdue_ANoPoLine_WhoseMoStartMinusLeadTime_HasPassed()
    {
        // MO starts 20 Nov, lead time 20 days: it had to be ordered by 31 Oct.
        In(Card.OverdueToOrder, Row("No purchase order", new DateOnly(2026, 11, 20), lead: 20)).Should().BeTrue();
    }

    [Fact]
    public void Overdue_TheOrderByDayItself_IsNotYetOverdue()
    {
        // MO starts 20 Nov, lead time 10 days: the order-by day is today, 10 Nov.
        In(Card.OverdueToOrder, Row("No purchase order", new DateOnly(2026, 11, 20), lead: 10)).Should().BeFalse();
    }

    [Fact]
    public void Overdue_TimeToSpare_IsNotOverdue() =>
        In(Card.OverdueToOrder, Row("No purchase order", new DateOnly(2026, 12, 20), lead: 10)).Should().BeFalse();

    [Theory]
    [InlineData(false, true)]    // no MO start date
    [InlineData(true, false)]    // no lead time: not guessed as 0
    public void Overdue_WithoutTheDatesToWorkItOut_IsNotOverdue(bool hasMoStart, bool hasLead) =>
        In(Card.OverdueToOrder, Row("No purchase order", hasMoStart ? new DateOnly(2026, 11, 1) : null, hasLead ? 5 : null))
            .Should().BeFalse();

    [Fact]
    public void Overdue_ALineThatHasAPo_IsNotOverdueToOrder() =>
        In(Card.OverdueToOrder, Row("Open PO", new DateOnly(2026, 11, 20), lead: 20)).Should().BeFalse();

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
        var gone = Row("No purchase order", new DateOnly(2026, 11, 20), lead: 20, closed: new DateOnly(2026, 11, 5),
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
