using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The PlannedBuys settings: the release-date window per division (D 14 days, L 7, purchasing 2026-11-18) and the
/// long-window customers, configured by customer number and item group. Bound from configuration the way the
/// service binds them, so a list default that would be appended to is caught here.
/// </summary>
public sealed class PlannedBuysOptionsTests
{
    private static PlannedBuysOptions Bind(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build()
            .GetSection(PlannedBuysOptions.SectionName).Get<PlannedBuysOptions>() ?? new PlannedBuysOptions();

    private static Dictionary<string, string?> Configured() => new()
    {
        ["PlannedBuys:WindowDays:D"] = "14",
        ["PlannedBuys:WindowDays:L"] = "7",
        ["PlannedBuys:LongWindowDays"] = "730",
        ["PlannedBuys:LongWindowCustomers:0:Name"] = "Customer A",
        ["PlannedBuys:LongWindowCustomers:0:CustomerNumbers:0"] = "1001",
        ["PlannedBuys:LongWindowCustomers:0:CustomerNumbers:1"] = "1002",
        ["PlannedBuys:LongWindowCustomers:0:ItemGroups:0"] = "1001",
        ["PlannedBuys:LongWindowCustomers:1:Name"] = "Customer B",
        ["PlannedBuys:LongWindowCustomers:1:ItemGroups:0"] = "2001",
    };

    [Fact]
    public void Bound_FromConfiguration_HoldsExactlyWhatIsConfigured()
    {
        var options = Bind(Configured()).Validated();

        options.WindowDaysFor("D").Should().Be(14);
        options.WindowDaysFor("L").Should().Be(7);
        options.LongWindowDays.Should().Be(730);
        options.LongWindowCustomers.Should().HaveCount(2);
        options.LongWindowCustomers[0].CustomerNumbers.Should().Equal("1001", "1002");
        options.LongWindowCustomers[1].ItemGroups.Should().Equal("2001");
    }

    [Fact]
    public void WindowDaysFor_IgnoresCaseAndSpaces_AndIsNullForAnUnconfiguredDivision()
    {
        var options = Bind(Configured()).Validated();

        options.WindowDaysFor(" d ").Should().Be(14);
        options.WindowDaysFor("X").Should().BeNull();
        options.WindowDaysFor(null).Should().BeNull();
    }

    [Fact]
    public void Defaults_HaveNoWindowsAndNoCustomers_SoNothingIsShownUntilConfigured()
    {
        var options = Bind([]).Validated();

        options.WindowDaysFor("D").Should().BeNull();
        options.LongWindowCustomers.Should().BeEmpty();
        options.LongWindowDays.Should().Be(730);
    }

    [Theory]
    [InlineData("1001", null, true)]       // a customer number
    [InlineData(" 1002 ", null, true)]     // MOVEX pads codes
    [InlineData(null, "2001", true)]       // an item group (MO without a customer order)
    [InlineData(null, "1001", true)]       // item groups and numbers are separate lists
    [InlineData("2001", null, false)]      // 2001 is only an item group
    [InlineData(null, null, false)]
    [InlineData("9999", "9999", false)]
    public void LongWindowCustomerFor_MatchesANumberOrAnItemGroup(string? customerNumber, string? itemGroup, bool matches)
    {
        var options = Bind(Configured()).Validated();

        (options.LongWindowCustomerFor(customerNumber, itemGroup) is not null).Should().Be(matches);
    }

    [Fact]
    public void LongWindowCustomerFor_NamesTheConfiguredCustomer()
    {
        var options = Bind(Configured()).Validated();

        options.LongWindowCustomerFor(null, "2001").Should().Be("Customer B");
    }

    [Theory]
    [InlineData("PlannedBuys:WindowDays:D", "0")]
    [InlineData("PlannedBuys:WindowDays:D", "-1")]
    [InlineData("PlannedBuys:WindowDays:D", "4000")]
    [InlineData("PlannedBuys:LongWindowDays", "7")]      // shorter than D's 14-day window
    [InlineData("PlannedBuys:LongWindowDays", "4000")]
    [InlineData("PlannedBuys:LongWindowCustomers:0:Name", " ")]
    public void Validated_RefusesValuesThatWouldMisbehave(string key, string value)
    {
        var values = Configured();
        values[key] = value;

        var act = () => Bind(values).Validated();

        act.Should().Throw<InvalidOperationException>().WithMessage("*PlannedBuys*");
    }

    [Fact]
    public void Validated_RefusesACustomerWithNoNumberAndNoItemGroup()
    {
        var values = Configured();
        values["PlannedBuys:LongWindowCustomers:2:Name"] = "Customer C";

        var act = () => Bind(values).Validated();

        act.Should().Throw<InvalidOperationException>().WithMessage("*Customer C*");
    }
}
