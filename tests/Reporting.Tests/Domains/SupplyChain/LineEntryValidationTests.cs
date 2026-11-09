using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>Category must be on the menu, text has a length limit, and a stale screen is refused (409).</summary>
public sealed class LineEntryValidationTests : LineEntryTestBase
{
    [Theory]
    [InlineData("Made up")]
    [InlineData("Retired thing")]
    public void ACategoryNotOnTheMenu_IsRefused(string category)
    {
        var result = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: category));

        result.Status.Should().Be(EntryUpdateStatus.InvalidCategory);
        result.Field.Should().Be("Category");
        EntryCount().Should().Be(0);
    }

    [Fact]
    public void ARetiredCategory_AlreadyOnTheLine_CanBeSentBackUnchanged()
    {
        // The category was valid when chosen; retiring it later must not break editing the line's Details.
        Store.AddCategory("Soon retired", null);
        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Soon retired"));
        Store.RetireCategory("Soon retired");

        var result = Service().Update(Buyer(), Division, OwnLine,
            new EntryUpdate(Category: "Soon retired", Details: "still waiting"));

        result.Status.Should().Be(EntryUpdateStatus.Saved);
        result.Entry!.Category.Should().Be("Soon retired");
    }

    [Fact]
    public void TextOverTheLimit_IsRefused()
    {
        var tooLong = new string('x', LineEntryService.MaxTextLength + 1);

        var result = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Details: tooLong));

        result.Status.Should().Be(EntryUpdateStatus.TooLong);
        result.Field.Should().Be("Details");
        EntryCount().Should().Be(0);
    }

    [Fact]
    public void TextAtTheLimit_IsAccepted()
    {
        var atLimit = new string('x', LineEntryService.MaxTextLength);

        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Details: atLimit)).Status
            .Should().Be(EntryUpdateStatus.Saved);
    }

    [Fact]
    public void ExpectedValueMatches_TheSaveGoesThrough()
    {
        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Details: "v1"));

        var result = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(
            Details: "v2", Expected: new Dictionary<EntryField, string?> { [EntryField.Details] = "v1" }));

        result.Status.Should().Be(EntryUpdateStatus.Saved);
        result.Entry!.Details.Should().Be("v2");
    }

    [Fact]
    public void ExpectedValueIsStale_IsRefusedWithTheCurrentEntry_AndNothingIsWritten()
    {
        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Details: "v1"));
        Service().Update(Manager(), Division, OwnLine, new EntryUpdate(Details: "v2 by manager"));
        var changesBefore = ChangeCount();

        // The buyer's screen still shows v1.
        var result = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(
            Details: "v2 by buyer", Expected: new Dictionary<EntryField, string?> { [EntryField.Details] = "v1" }));

        result.Status.Should().Be(EntryUpdateStatus.Conflict);
        result.Field.Should().Be("Details");
        result.Entry!.Details.Should().Be("v2 by manager");
        ChangeCount().Should().Be(changesBefore);
    }

    [Fact]
    public void Conflict_NamesWhoChangedThatField_AndWhen_NotWhoLastTouchedTheLine()
    {
        // The manager changes Details at 02:00; afterwards the buyer changes Category at 03:00, so the
        // entry's own "last updated" now points at the buyer. The conflict must still name the manager.
        Clock = Now.AddHours(1);
        Service().Update(Manager(@"SRXGLOBAL\ruwani"), Division, OwnLine, new EntryUpdate(Details: "manager's text"));
        Clock = Now.AddHours(2);
        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Expediting"));

        var result = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(
            Details: "mine", Expected: new Dictionary<EntryField, string?> { [EntryField.Details] = "stale" }));

        result.Status.Should().Be(EntryUpdateStatus.Conflict);
        result.Entry!.UpdatedBy.Should().Be(@"SRXGLOBAL\abuyer01");   // last touch of any field
        result.ChangedBy.Should().Be(@"SRXGLOBAL\ruwani");            // last change to Details
        result.ChangedUtc.Should().Be("2026-11-09T02:00:00");
        result.Message.Should().Contain(@"SRXGLOBAL\ruwani").And.Contain("Details");
    }

    [Fact]
    public void ExpectedEmpty_MatchesAFieldNobodyHasSet_AndAnEmptyString()
    {
        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(
            Details: "first", Expected: new Dictionary<EntryField, string?> { [EntryField.Details] = "" }))
            .Status.Should().Be(EntryUpdateStatus.Saved);
    }

    [Fact]
    public void WithoutExpectedValues_ABulkEditOverwritesOnPurpose()
    {
        Service().Update(Manager(), Division, OwnLine, new EntryUpdate(Category: "Received"));

        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Expediting")).Status
            .Should().Be(EntryUpdateStatus.Saved);
    }

    [Fact]
    public void ExpectedValueOnAFieldNotBeingChanged_IsIgnored()
    {
        Service().Update(Manager(), Division, OwnLine, new EntryUpdate(Details: "moved on"));

        var result = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(
            Category: "Expediting", Expected: new Dictionary<EntryField, string?> { [EntryField.Details] = "stale" }));

        result.Status.Should().Be(EntryUpdateStatus.Saved);
    }
}
