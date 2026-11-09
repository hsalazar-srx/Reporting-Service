using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>Who may write what, and that a refused request writes nothing at all.</summary>
public sealed class LineEntryPermissionTests : LineEntryTestBase
{
    [Fact]
    public void Buyer_OnAnotherBuyersLine_GetsNotFound_AndNothingIsWritten()
    {
        var result = Service().Update(Buyer(), Division, OtherLine, new EntryUpdate(Category: "Expediting"));

        result.Status.Should().Be(EntryUpdateStatus.NotFound);   // not "forbidden": the line isn't theirs to see
        EntryCount().Should().Be(0);
        ChangeCount().Should().Be(0);
    }

    [Fact]
    public void UnknownLine_AndMoHeaderRow_AreNotFound()
    {
        Service().Update(Manager(), Division, $"{Mo}|NOPE|1", new EntryUpdate(Details: "x")).Status
            .Should().Be(EntryUpdateStatus.NotFound);
        Service().Update(Manager(), Division, HeaderLine, new EntryUpdate(Details: "x")).Status
            .Should().Be(EntryUpdateStatus.NotFound);
    }

    [Fact]
    public void Planner_CannotSetCategoryOrDetails()
    {
        var result = Service().Update(Planner(), Division, OwnLine, new EntryUpdate(Category: "Expediting"));

        result.Status.Should().Be(EntryUpdateStatus.Forbidden);
        result.Field.Should().Be("Category");
        EntryCount().Should().Be(0);
    }

    [Fact]
    public void Planner_CanWritePlannersNotes_OnAnyLine()
    {
        Service().Update(Planner(), Division, OtherLine, new EntryUpdate(PlannersNotes: "ok")).Status
            .Should().Be(EntryUpdateStatus.Saved);
        Service().Update(Planner(), Division, GenericLine, new EntryUpdate(PlannersNotes: "ok")).Status
            .Should().Be(EntryUpdateStatus.Saved);
    }

    [Fact]
    public void Manager_CannotWritePlannersNotes()
    {
        var result = Service().Update(Manager(), Division, OwnLine, new EntryUpdate(PlannersNotes: "x"));

        result.Status.Should().Be(EntryUpdateStatus.Forbidden);
        result.Field.Should().Be("PlannersNotes");
    }

    [Fact]
    public void Manager_CanEditAnyLine_IncludingGenericCodes()
    {
        Service().Update(Manager(), Division, OtherLine, new EntryUpdate(Category: "Received")).Status
            .Should().Be(EntryUpdateStatus.Saved);
        Service().Update(Manager(), Division, GenericLine, new EntryUpdate(Details: "reassign")).Status
            .Should().Be(EntryUpdateStatus.Saved);
    }

    [Fact]
    public void Buyer_CannotEditAGenericCodeLine_EvenWhenTheirCodesListIt()
    {
        var result = Service().Update(Buyer(codes: [OwnBuyer, GenericBuyer]), Division, GenericLine,
            new EntryUpdate(Category: "Expediting"));

        result.Status.Should().Be(EntryUpdateStatus.Forbidden);
        EntryCount().Should().Be(0);
    }

    [Fact]
    public void OneForbiddenField_StopsTheWholeRequest()
    {
        // A buyer may set Category but not Planners Notes: neither is saved.
        var result = Service().Update(Buyer(), Division, OwnLine,
            new EntryUpdate(Category: "Expediting", PlannersNotes: "sneaky"));

        result.Status.Should().Be(EntryUpdateStatus.Forbidden);
        result.Field.Should().Be("PlannersNotes");
        EntryCount().Should().Be(0);
        ChangeCount().Should().Be(0);
    }
}
