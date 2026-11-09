using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>Saving an entry: what is stored, what is logged, and what counts as "no change".</summary>
public sealed class LineEntrySaveTests : LineEntryTestBase
{
    [Fact]
    public void Buyer_SetsCategoryAndDetails_OnAnOwnLine()
    {
        var result = Service().Update(Buyer(), Division, OwnLine,
            new EntryUpdate(Category: "expediting", Details: "Chased supplier 9 Nov"));

        result.Status.Should().Be(EntryUpdateStatus.Saved);
        result.Entry!.Category.Should().Be("Expediting");   // stored in the menu's spelling
        result.Entry.Details.Should().Be("Chased supplier 9 Nov");
        result.Entry.UpdatedBy.Should().Be(@"SRXGLOBAL\abuyer01");
        Changes(OwnLine).Should().Equal(
            ("Category", null, "Expediting", @"SRXGLOBAL\abuyer01"),
            ("Details", null, "Chased supplier 9 Nov", @"SRXGLOBAL\abuyer01"));
    }

    [Fact]
    public void SendingTheSameValuesAgain_IsNoChange_AndWritesNoSecondLogRow()
    {
        var first = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Expediting"));
        Clock = Now.AddHours(1);

        var second = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Expediting"));

        second.Status.Should().Be(EntryUpdateStatus.NoChange);
        second.Entry!.UpdatedUtc.Should().Be(first.Entry!.UpdatedUtc);
        Changes(OwnLine).Should().HaveCount(1);
    }

    [Fact]
    public void OnlyTheChangedFields_AreLogged_WithTheirOldValue()
    {
        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Expediting", Details: "first"));

        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Expediting", Details: "second"));

        Changes(OwnLine).Last().Should().Be(("Details", "first", "second", @"SRXGLOBAL\abuyer01"));
        Changes(OwnLine).Should().HaveCount(3);
    }

    [Fact]
    public void AnEmptyValue_ClearsTheField()
    {
        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Details: "to remove"));

        var result = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Details: "  "));

        result.Status.Should().Be(EntryUpdateStatus.Saved);
        result.Entry!.Details.Should().BeNull();
        Changes(OwnLine).Last().Should().Be(("Details", "to remove", null, @"SRXGLOBAL\abuyer01"));
    }

    [Fact]
    public void NoFieldsSent_IsNoChange_AndCreatesNoEntry()
    {
        var result = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate());

        result.Status.Should().Be(EntryUpdateStatus.NoChange);
        EntryCount().Should().Be(0);
    }

    [Fact]
    public void ABuyersCategoryAndAPlannersNotes_BothSurvive()
    {
        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "In-Transit"));

        var result = Service().Update(Planner(), Division, OwnLine, new EntryUpdate(PlannersNotes: "Line stops Fri"));

        result.Entry!.Category.Should().Be("In-Transit");
        result.Entry.PlannersNotes.Should().Be("Line stops Fri");
    }

    [Fact]
    public void ALineGoneFromMsp_CanStillBeEdited()
    {
        var day = new DateOnly(2026, 11, 10);
        Store.ApplySnapshot(Division, "MSP-20261110.xlsx", day.ToDateTime(new TimeOnly(5, 50)), day,
            [BuyerViewStoreTests.Header(Mo)], Now, Now.AddMinutes(1));   // the three components are now closed

        var result = Service().Update(Planner(), Division, OwnLine, new EntryUpdate(PlannersNotes: "Still needed"));

        result.Status.Should().Be(EntryUpdateStatus.Saved);
    }
}
