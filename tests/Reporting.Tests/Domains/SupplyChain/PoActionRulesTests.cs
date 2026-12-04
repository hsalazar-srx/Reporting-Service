using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Open PO actions: one row per PO line. The action itself comes from the SQL port of the weekly supplier action
/// report (identical on all 5,518 PO lines, 2026-11-19) as a fixed code; what is decided here is the key, the codes,
/// and which MRP entry wins when MOVEX holds two for one PO line (seen once on 2026-11-19, dates a day apart).
/// </summary>
public sealed class PoActionRulesTests
{
    private static PoAction Action(string po, int line = 1, int sub = 0, DateOnly? newRequired = null,
        string code = PoActionCode.Defer) =>
        PoActionTestData.Action(po, line, sub, newRequired, code);

    [Fact]
    public void OneRowPerPoLine_IsKeptAsItIs()
    {
        var rows = PoActionRules.OneRowPerPoLine([Action("5306540"), Action("5306541")]);

        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(r => r.OtherMrpEntries == 0);
    }

    [Fact]
    public void TwoMrpEntriesForOnePoLine_KeepTheEarliestNewRequiredDate_AndSayThereIsAnother()
    {
        var rows = PoActionRules.OneRowPerPoLine(
        [
            Action("5294645", 12, 6, new DateOnly(2026, 8, 14)),
            Action("5294645", 12, 6, new DateOnly(2026, 8, 13)),
        ]);

        var row = rows.Should().ContainSingle().Subject;
        row.Action.NewRequiredDate.Should().Be(new DateOnly(2026, 8, 13));
        row.OtherMrpEntries.Should().Be(1);
    }

    [Fact]
    public void AnEntryWithADate_WinsOverOneWithout()
    {
        var rows = PoActionRules.OneRowPerPoLine(
        [
            Action("5300001", newRequired: null, code: PoActionCode.NoteNoAction),
            Action("5300001", newRequired: new DateOnly(2026, 12, 1)),
        ]);

        rows.Single().Action.NewRequiredDate.Should().Be(new DateOnly(2026, 12, 1));
    }

    [Fact]
    public void LinesWithThreeDigitNumbers_KeepTheirRealNumbers()
    {
        // The DBSRV view writes CONVERT(varchar(2), line): lines 100+ reach suppliers as '*'. Not here.
        var row = PoActionRules.OneRowPerPoLine([Action("5307238", 280, 1)]).Single();

        row.Action.Ref.ToString().Should().Be("5307238.280.1");
        row.Action.Key.Should().Be("PO|5307238.280.1");
    }

    [Fact]
    public void Key_RoundTrips_AndRefusesAnythingElse()
    {
        PoActionKey.For(new PoLineRef("J11305", 2, 0)).Should().Be("PO|J11305.2.0");

        PoActionKey.TryParse("PO|J11305.2.0", out var reference).Should().BeTrue();
        reference.Should().Be(new PoLineRef("J11305", 2, 0));

        PoActionKey.TryParse("PO|J11305.2", out _).Should().BeFalse();
        PoActionKey.TryParse("PPW|D01|ITEM", out _).Should().BeFalse();
        PoActionKey.TryParse("9118010|ITEM1|1", out _).Should().BeFalse();
    }

    [Fact]
    public void Rows_AreInPoLineOrder()
    {
        var rows = PoActionRules.OneRowPerPoLine([Action("5306541"), Action("5306540", 2), Action("5306540", 1)]);

        rows.Select(r => r.Action.Ref.ToString()).Should().Equal("5306540.1.0", "5306540.2.0", "5306541.1.0");
    }

    [Fact]
    public void Codes_AreFixed_OnePerBranchOfTheSupplierReport_ThenNotYetSent()
    {
        // NOT_SENT (status 15) is not a branch of the report; it is last so the report's order is unchanged.
        PoActionCode.All.Should().Equal("CANCEL", "CONFIRM", "DEFER", "BRING_FORWARD", "NO_ACTION", "NOTE_NO_ACTION",
            "NOT_SENT");
        PoActionCode.IsKnown("defer").Should().BeTrue();
        PoActionCode.IsKnown("not_sent").Should().BeTrue();
        PoActionCode.IsKnown("SOMETHING").Should().BeFalse();
    }

    [Fact]
    public void DefaultMenu_NamesEveryCode_InTheSupplierReportsOwnWords()
    {
        PoActionMenu.Default.Select(d => d.Code).Should().Equal(PoActionCode.All);
        PoActionMenu.Default.Select(d => d.Name).Should().Equal(
            "Cancellation", "Please confirm order", "Goods to be Deferred", "Goods to be brought forward",
            "No action required", "Note: No action required", "Not yet sent");
    }

    [Fact]
    public void NameOf_GivesTheFixedName_AndFallsBackToTheCode()
    {
        PoActionMenu.NameOf(PoActionCode.Defer).Should().Be("Goods to be Deferred");
        PoActionMenu.NameOf("bring_forward").Should().Be("Goods to be brought forward");
        PoActionMenu.NameOf("SOMETHING").Should().Be("SOMETHING");
    }
}

internal static class PoActionTestData
{
    public static PoAction Action(string po, int line = 1, int sub = 0, DateOnly? newRequired = null,
        string code = PoActionCode.Defer, string? buyer = "BUYER1", string warehouse = "D01", string item = "ITEM1",
        string status = "35", DateTime? entered = null) =>
        new(new PoLineRef(po, line, sub), warehouse, item, ItemDescription: $"{item} description", OrderQty: 100m,
            ReceivedQty: 0m, Status: status, OrderSent: new DateOnly(2026, 10, 1), RequestedDate: new DateOnly(2026, 12, 1),
            ConfirmedDate: new DateOnly(2026, 12, 1), NewRequiredDate: newRequired, DevConfirmDate: null, Buyer: buyer,
            Supplier: "SUP01", Facility: warehouse[..1], WorkingDays: 10, ActionCode: code,
            ReportAm: "B3", MrpActionMessage: "B3", Entered: entered);
}
