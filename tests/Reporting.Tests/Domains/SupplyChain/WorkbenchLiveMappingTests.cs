using System.Data;
using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Reading DB2 rows into planned buys, demand and open PO actions, by column position in the order the SQL selects
/// them (<see cref="PlannedBuyQueries"/>, <see cref="PoActionQueries"/>). DB2 returns DECIMAL for numbers and dates,
/// CHAR for text, and NULL from outer joins; zero dates become no date.
/// </summary>
public sealed class WorkbenchLiveMappingTests
{
    private static IDataRecord Record(params object?[] values)
    {
        var table = new DataTable();
        for (var i = 0; i < values.Length; i++)
            table.Columns.Add($"C{i}", values[i]?.GetType() ?? typeof(string));
        table.Rows.Add(values.Select(v => v ?? DBNull.Value).ToArray());
        var reader = table.CreateDataReader();
        reader.Read();
        return reader;
    }

    [Fact]
    public void Buy_ReadsEveryColumn_InSelectOrder()
    {
        var buy = WorkbenchLiveMapping.Buy(Record(
            "D", "D01", "LFHY410004", 4911066m, 0m, 0m,
            "B1", 12.5m, 20261210m, 20261126m, 100m, "10", null,
            "SUP01", "Supplier One", "REF1", "AUD", "IC NAND", 1.25m,
            "010", 20261205m, 1.10m, "", "MT29F4G", "Note text",
            "D", "BUYER1"));

        buy.Should().Be(new PlannedBuy("D", "D01", "LFHY410004", 4911066, 0, 0, "B1", 12.5m,
            new DateOnly(2026, 12, 10), new DateOnly(2026, 11, 26), 100m, "10", null, "SUP01", "Supplier One", "REF1",
            "AUD", "IC NAND", 1.25m, "010", new DateOnly(2026, 12, 5), 1.10m, null, "MT29F4G", "Note text", "D", "BUYER1"));
    }

    [Fact]
    public void Buy_ZeroDatesAndMissingExtensionRow_AreEmpty()
    {
        var buy = WorkbenchLiveMapping.Buy(Record(
            "D", "D01", "ITEM", 1m, 0m, 0m, null, null, 0m, 0m, null, "10", null,
            null, null, null, null, null, null, null, 0m, null, null, null, null, "D", null));

        buy.PlanDate.Should().BeNull();
        buy.ReleaseDate.Should().BeNull();
        buy.AlternatePlanDate.Should().BeNull();
        buy.Mpn.Should().BeNull();
        buy.Buyer.Should().BeNull();
    }

    [Fact]
    public void Demand_ReadsWarehouseItemCustomerItemGroupAndLabel_BlankAsNull()
    {
        WorkbenchLiveMapping.Demand(Record("D01", "ITEM", "1001", null, "CUSTOMER PTY LTD"))
            .Should().Be(new PlannedBuyDemand("D01", "ITEM", "1001", null, "CUSTOMER PTY LTD"));
        WorkbenchLiveMapping.Demand(Record("D01", "ITEM", "", "1001", "CUSTOMER PTY LTD"))
            .CustomerNumber.Should().BeNull();
    }

    [Fact]
    public void PoAction_ReadsEveryColumn_InSelectOrder()
    {
        var action = WorkbenchLiveMapping.PoAction(Record(
            "5306540", 1m, 0m, "L01", "LDL2007167", "FILTER EMC CHIP", 4000m, 0m, "35",
            20260925m, 20261214m, 20261228m, 20270222m, 20270222m,
            "CFTHUM", "SUP02", "L", 38m, PoActionCode.Defer, "B1", "", "SUPPLIER TWO PTY LTD", 20260924m, 93015m));

        action.Should().Be(new PoAction(new PoLineRef("5306540", 1, 0), "L01", "LDL2007167", "FILTER EMC CHIP",
            4000m, 0m, "35", new DateOnly(2026, 9, 25), new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 28),
            new DateOnly(2027, 2, 22), new DateOnly(2027, 2, 22), "CFTHUM", "SUP02", "L", 38, PoActionCode.Defer,
            "B1", null, "SUPPLIER TWO PTY LTD", new DateTime(2026, 9, 24, 9, 30, 15)));
    }

    [Theory]
    [InlineData(0, 93015)]          // no entry date
    [InlineData(20260924, 246000)]  // not a time
    public void PoAction_WithoutAReadableEntryDateAndTime_HasNoEntered(int date, int time)
    {
        var action = WorkbenchLiveMapping.PoAction(Record(
            "5306540", 1m, 0m, "L01", "ITEM", null, 1m, 0m, "15", 0m, 20261201m, 0m, 0m, 0m,
            null, "SUP01", "L", null, PoActionCode.NotSent, "", "", null, (decimal)date, (decimal)time));

        action.Entered.Should().BeNull();
    }

    [Fact]
    public void PoAction_WithoutCalendarDays_HasNoWorkingDays()
    {
        var action = WorkbenchLiveMapping.PoAction(Record(
            "J11305", 2m, 0m, "D01", "ITEM", null, 1m, 0m, "20", 0m, 20261201m, 0m, 0m, 0m,
            null, "SUP01", "D", null, PoActionCode.Confirm, "", "", null, 0m, 0m));

        action.Ref.Should().Be(new PoLineRef("J11305", 2, 0));
        action.WorkingDays.Should().BeNull();
        action.ConfirmedDate.Should().BeNull();
        action.ActionCode.Should().Be(PoActionCode.Confirm);
        action.ReportAm.Should().BeNull();
    }
}
