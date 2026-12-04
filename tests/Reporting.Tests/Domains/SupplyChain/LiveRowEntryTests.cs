using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Notes on the live row types (PPW planned buys, open PO actions) use the same entry rules, tables and history as
/// MSP lines. They have no row in the Line table, so the caller passes the row as MOVEX holds it now (its buyer); the
/// same permission, category, length and stale-screen rules then apply.
/// </summary>
public sealed class LiveRowEntryTests : LineEntryTestBase
{
    private const string PpwKey = "PPW|D01|LFHY410004";
    private const string PoKey = "PO|5306540.1.0";

    private static LineState HeldBy(string buyer) => new(buyer, IsMoHeader: false, ClosedDate: null);

    [Fact]
    public void ABuyer_SavesANoteOnTheirOwnPlannedBuy_AndItIsKeptWithHistory()
    {
        var result = Service().Update(Buyer(), Division, PpwKey, new EntryUpdate(Details: "Quote requested"), HeldBy(OwnBuyer));

        result.Status.Should().Be(EntryUpdateStatus.Saved);
        Store.ReadEntries(Division, [PpwKey])[PpwKey].Details.Should().Be("Quote requested");
        Changes(PpwKey).Should().ContainSingle().Which.NewValue.Should().Be("Quote requested");
    }

    [Fact]
    public void ABuyer_CannotSeeAnotherBuyersOpenPoLine()
    {
        var result = Service().Update(Buyer(), Division, PoKey, new EntryUpdate(Details: "x"), HeldBy(OtherBuyer));

        result.Status.Should().Be(EntryUpdateStatus.NotFound);
        EntryCount().Should().Be(0);
    }

    [Fact]
    public void ARowMovexNoLongerHolds_IsNotFound()
    {
        Service().Update(Manager(), Division, PoKey, new EntryUpdate(Details: "x"), liveLine: null)
            .Status.Should().Be(EntryUpdateStatus.NotFound);
    }

    [Fact]
    public void GenericBuyerCodes_StayManagerOnly_OnLiveRowsToo()
    {
        Service().Update(Buyer(codes: [GenericBuyer]), Division, PoKey, new EntryUpdate(Category: "Expediting"), HeldBy(GenericBuyer))
            .Status.Should().Be(EntryUpdateStatus.Forbidden);
        Service().Update(Manager(), Division, PoKey, new EntryUpdate(Category: "Expediting"), HeldBy(GenericBuyer))
            .Status.Should().Be(EntryUpdateStatus.Saved);
    }

    [Fact]
    public void AStaleScreen_IsAConflict_OnLiveRowsToo()
    {
        Service().Update(Manager(), Division, PoKey, new EntryUpdate(Details: "first"), HeldBy(OwnBuyer));

        var stale = Service().Update(Buyer(), Division, PoKey,
            new EntryUpdate(Details: "second", Expected: new Dictionary<EntryField, string?> { [EntryField.Details] = null }),
            HeldBy(OwnBuyer));

        stale.Status.Should().Be(EntryUpdateStatus.Conflict);
        stale.ChangedBy.Should().Be(@"SRXGLOBAL\amanager");
    }

    [Fact]
    public void ACategoryNotOnTheMenu_IsRefused_OnLiveRowsToo()
    {
        Service().Update(Buyer(), Division, PpwKey, new EntryUpdate(Category: "Made up"), HeldBy(OwnBuyer))
            .Status.Should().Be(EntryUpdateStatus.InvalidCategory);
    }

    [Fact]
    public void ACategory_IsAcceptedOnlyOnTheViewsItIsOfferedOn()
    {
        Store.AddCategory("PO Released", null, [CategoryView.Ppw]);

        Service().Update(Buyer(), Division, PpwKey, new EntryUpdate(Category: "PO Released"), HeldBy(OwnBuyer))
            .Status.Should().Be(EntryUpdateStatus.Saved);
        var onPo = Service().Update(Buyer(), Division, PoKey, new EntryUpdate(Category: "PO Released"), HeldBy(OwnBuyer));
        var onMsp = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "PO Released"));

        onPo.Status.Should().Be(EntryUpdateStatus.InvalidCategory);
        onPo.Message.Should().Contain("open PO");
        onMsp.Status.Should().Be(EntryUpdateStatus.InvalidCategory);
    }

    [Fact]
    public void AnMspLine_AlsoTakesTheOpenPoCodes_SinceTheirActionsMovedOntoMspLines()
    {
        // Two tabs (2026-12-04): an MSP line's PO action is worked on the MSP line, so the Open PO reason codes apply
        // there too (plan Q9's default). A planned buy still takes only its own.
        Store.AddCategory("Part On Allocation", null, [CategoryView.Po]);

        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Part On Allocation"))
            .Status.Should().Be(EntryUpdateStatus.Saved);
        Service().Update(Buyer(), Division, PpwKey, new EntryUpdate(Category: "Part On Allocation"), HeldBy(OwnBuyer))
            .Status.Should().Be(EntryUpdateStatus.InvalidCategory);
    }

    [Fact]
    public void AnMspKey_StillUsesTheStoredLine_WhateverTheCallerSays()
    {
        // The Line table is the truth for MSP lines: a caller cannot pass its own buyer for one.
        Service().Update(Buyer(), Division, OtherLine, new EntryUpdate(Details: "x"), HeldBy(OwnBuyer))
            .Status.Should().Be(EntryUpdateStatus.NotFound);
    }

    [Fact]
    public void ReadEntries_ReturnsOnlyTheGivenKeys_InTheDivision()
    {
        Service().Update(Manager(), Division, PoKey, new EntryUpdate(Details: "Supplier says 12 Dec"), HeldBy(OwnBuyer));

        var entries = Store.ReadEntries(Division, [PoKey, "PO|9999999.1.0"]);

        entries.Should().ContainSingle();
        entries[PoKey].Details.Should().Be("Supplier says 12 Dec");
        entries[PoKey].UpdatedBy.Should().Be(@"SRXGLOBAL\amanager");
        Store.ReadEntries("L", [PoKey]).Should().BeEmpty();
        Store.ReadEntries(Division, []).Should().BeEmpty();
    }

    [Theory]
    [InlineData("PPW|D01|ITEM", true)]
    [InlineData("PO|5306540.1.0", true)]
    [InlineData("9118010|ITEM1|1", false)]
    [InlineData("MO|9118010", false)]
    public void IsLiveKey_TellsTheLiveRowTypesApart(string key, bool live)
    {
        LineEntryService.IsLiveKey(key).Should().Be(live);
    }
}
