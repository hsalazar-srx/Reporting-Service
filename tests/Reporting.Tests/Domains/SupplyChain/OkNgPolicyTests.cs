using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Kar Mei's rule, recorded 2026-11-05: OK when the category is "Received", or the ETA is set and on
/// or before the MO start date. No ETA means NG. The ETA is MPLINE.IBCODT and is empty at PO status 20.
/// </summary>
public sealed class OkNgPolicyTests
{
    private static readonly DateOnly MoStart = new(2026, 11, 30);

    internal static SupplyChainRules Rules() => new()
    {
        OkCategory = "Received",
        NoEtaStatuses = ["20"],
        CancelledStatuses = ["99"],
        ManagerOnlyBuyerCodes = ["PRGMGRD01", "PRGMGRL01"],
    };

    private static readonly OkNgPolicy Policy = new(Rules());

    // ---- Cancelled PO lines (status 99 = cancelled order, a buyer to Hector, 2026-12-03) ------------

    [Theory]
    [InlineData("99", true)]
    [InlineData(" 99", true)]
    [InlineData("85", false)]
    [InlineData("35", false)]
    [InlineData(null, false)]
    public void Cancelled_IsAPoLineAtACancelledStatus(string? status, bool expected) =>
        Policy.IsCancelled(status).Should().Be(expected);

    [Fact]
    public void ACancelledLine_HasNoEta_EvenWithTheConfirmedDateItHadBefore() =>
        // The disproved assumption: a line cancelled during the day kept showing OK from its old confirmed date.
        Policy.EtaFor("99", 20261110).Should().BeNull();

    [Fact]
    public void ReceivedCategory_IsOk_EvenWithoutEta() =>
        Policy.Evaluate("Received", null, MoStart).Should().Be(OkNg.Ok);

    [Fact]
    public void ReceivedCategory_IsOk_EvenWhenEtaIsAfterMoStart() =>
        Policy.Evaluate("Received", MoStart.AddDays(10), MoStart).Should().Be(OkNg.Ok);

    [Fact]
    public void ReceivedCategory_ComparesIgnoringCaseAndSpaces() =>
        Policy.Evaluate("  received ", null, MoStart).Should().Be(OkNg.Ok);

    [Fact]
    public void EtaBeforeMoStart_IsOk() =>
        Policy.Evaluate(null, MoStart.AddDays(-3), MoStart).Should().Be(OkNg.Ok);

    [Fact]
    public void EtaOnMoStart_IsOk() =>
        Policy.Evaluate("Expediting", MoStart, MoStart).Should().Be(OkNg.Ok);

    [Fact]
    public void EtaAfterMoStart_IsNg() =>
        Policy.Evaluate("Expediting", MoStart.AddDays(1), MoStart).Should().Be(OkNg.Ng);

    [Fact]
    public void NoEta_IsNg() =>
        Policy.Evaluate("Expediting", null, MoStart).Should().Be(OkNg.Ng);

    [Fact]
    public void NoEtaAndNoCategory_IsNg() =>
        Policy.Evaluate(null, null, MoStart).Should().Be(OkNg.Ng);

    [Fact]
    public void EtaSetButNoMoStart_IsNg() =>
        Policy.Evaluate(null, MoStart, null).Should().Be(OkNg.Ng);

    [Fact]
    public void OkCategory_FollowsConfiguration()
    {
        var policy = new OkNgPolicy(new SupplyChainRules { OkCategory = "Delivered" });

        policy.Evaluate("Delivered", null, MoStart).Should().Be(OkNg.Ok);
        policy.Evaluate("Received", null, MoStart).Should().Be(OkNg.Ng);
    }

    [Fact]
    public void Status20_HasNoEta_EvenIfConfirmedDateIsSet() =>
        Policy.EtaFor("20", 20261110).Should().BeNull();

    [Fact]
    public void Status35_UsesConfirmedDate() =>
        Policy.EtaFor("35", 20261110).Should().Be(new DateOnly(2026, 11, 10));

    [Fact]
    public void NoEtaStatuses_FollowConfiguration()
    {
        var policy = new OkNgPolicy(new SupplyChainRules { OkCategory = "Received", NoEtaStatuses = ["20", "30"] });

        policy.EtaFor("30", 20261110).Should().BeNull();
        policy.EtaFor("35", 20261110).Should().NotBeNull();
    }

    [Theory]
    [InlineData("20", true)]
    [InlineData(" 20 ", true)]
    [InlineData("35", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AwaitingConfirmation_IsAPoLineAtAStatusThatHasNoEta(string? status, bool expected) =>
        Policy.IsAwaitingConfirmation(status).Should().Be(expected);

    [Fact]
    public void AwaitingConfirmation_FollowsTheSameConfiguredStatusesAsTheEta()
    {
        var policy = new OkNgPolicy(new SupplyChainRules { OkCategory = "Received", NoEtaStatuses = ["20", "30"] });

        policy.IsAwaitingConfirmation("30").Should().BeTrue();
        policy.IsAwaitingConfirmation("35").Should().BeFalse();
    }

    [Fact]
    public void ConfirmedDateZero_HasNoEta() =>
        Policy.EtaFor("35", 0).Should().BeNull();

    [Fact]
    public void NoPoLine_HasNoEta() =>
        Policy.EtaFor(null, 0).Should().BeNull();

    [Fact]
    public void InvalidDate_HasNoEta() =>
        Policy.EtaFor("35", 20261399).Should().BeNull();

    [Fact]
    public void EmptyOkCategory_IsRefused()
    {
        var act = () => new OkNgPolicy(new SupplyChainRules());

        act.Should().Throw<InvalidOperationException>().WithMessage("*OkCategory*");
    }

    [Fact]
    public void ShippedAppsettings_GiveTheAgreedRules()
    {
        var path = Path.Combine(RepositoryRoot(), "src", "Reporting.Api", "appsettings.json");
        var rules = new ConfigurationBuilder().AddJsonFile(path).Build()
            .GetSection(SupplyChainRules.SectionName).Get<SupplyChainRules>()!;

        rules.Validated().OkCategory.Should().Be("Received");
        rules.NoEtaStatuses.Should().Equal("20");
        rules.CancelledStatuses.Should().Equal("99");
        rules.ManagerOnlyBuyerCodes.Should().Equal("PRGMGRD01", "PRGMGRL01");
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Reporting.Api", "appsettings.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
