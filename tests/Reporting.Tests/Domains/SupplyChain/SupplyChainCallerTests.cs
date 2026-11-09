using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

namespace Reporting.Tests.Domains.SupplyChain;

public sealed class SupplyChainCallerTests
{
    private static readonly string[] GenericCodes = ["PRGMGRD01", "PRGMGRL01"];

    private static SupplyChainCaller Caller(SupplyChainRole role, params string[] buyerCodes) =>
        new(@"SRXGLOBAL\jsmith", role, buyerCodes);

    [Theory]
    [InlineData(@"SRXGLOBAL\JSmith", "buyer", SupplyChainRole.Buyer)]
    [InlineData(@"SRXGLOBAL\JSmith", "Planner", SupplyChainRole.Planner)]
    [InlineData(@"SRXGLOBAL\JSmith", " MANAGER ", SupplyChainRole.Manager)]
    public void TryParse_ValidHeaders_ReturnsCaller(string user, string role, SupplyChainRole expected)
    {
        SupplyChainCaller.TryParse(user, role, out var caller).Should().BeTrue();
        caller!.User.Should().Be(user);
        caller.Role.Should().Be(expected);
    }

    [Theory]
    [InlineData(null, "buyer")]
    [InlineData("", "buyer")]
    [InlineData(@"SRXGLOBAL\x", null)]
    [InlineData(@"SRXGLOBAL\x", "admin")]
    [InlineData(@"SRXGLOBAL\x", "")]
    public void TryParse_MissingOrUnknown_ReturnsFalse(string? user, string? role) =>
        SupplyChainCaller.TryParse(user, role, out _).Should().BeFalse();

    [Fact]
    public void Buyer_SeesOnlyOwnCodes()
    {
        var caller = Caller(SupplyChainRole.Buyer, "ABUYER01");
        caller.CanSee("ABUYER01").Should().BeTrue();
        caller.CanSee("abuyer01").Should().BeTrue();
        caller.CanSee("OTHER01").Should().BeFalse();
        caller.CanSee(null).Should().BeFalse();
    }

    [Fact]
    public void Buyer_WithNoCodes_SeesNothing() =>
        Caller(SupplyChainRole.Buyer).CanSee("ABUYER01").Should().BeFalse();

    [Theory]
    [InlineData(SupplyChainRole.Planner)]
    [InlineData(SupplyChainRole.Manager)]
    public void PlannerAndManager_SeeEveryLine(SupplyChainRole role)
    {
        var caller = Caller(role);
        caller.CanSee("ABUYER01").Should().BeTrue();
        caller.CanSee("PRGMGRD01").Should().BeTrue();
        caller.CanSee(null).Should().BeTrue();
    }

    [Theory]
    [InlineData(EntryField.Category)]
    [InlineData(EntryField.Details)]
    public void Buyer_EditsOwnLines_CategoryAndDetails(EntryField field) =>
        Caller(SupplyChainRole.Buyer, "ABUYER01").CanEdit(field, "ABUYER01", GenericCodes).Should().BeTrue();

    [Fact]
    public void Buyer_CannotEditPlannersNotes() =>
        Caller(SupplyChainRole.Buyer, "ABUYER01").CanEdit(EntryField.PlannersNotes, "ABUYER01", GenericCodes).Should().BeFalse();

    [Fact]
    public void Buyer_CannotEditOthersLines() =>
        Caller(SupplyChainRole.Buyer, "ABUYER01").CanEdit(EntryField.Category, "OTHER01", GenericCodes).Should().BeFalse();

    [Fact]
    public void Buyer_CannotEditGenericCodes_EvenIfListedAsTheirs() =>
        Caller(SupplyChainRole.Buyer, "PRGMGRD01").CanEdit(EntryField.Category, "PRGMGRD01", GenericCodes).Should().BeFalse();

    [Theory]
    [InlineData(EntryField.Category)]
    [InlineData(EntryField.Details)]
    public void Manager_EditsEveryLine_IncludingGenericCodes(EntryField field)
    {
        var caller = Caller(SupplyChainRole.Manager);
        caller.CanEdit(field, "ABUYER01", GenericCodes).Should().BeTrue();
        caller.CanEdit(field, "PRGMGRD01", GenericCodes).Should().BeTrue();
        caller.CanEdit(field, null, GenericCodes).Should().BeTrue();
    }

    [Fact]
    public void Manager_CannotEditPlannersNotes() =>
        Caller(SupplyChainRole.Manager).CanEdit(EntryField.PlannersNotes, "ABUYER01", GenericCodes).Should().BeFalse();

    [Fact]
    public void EveryRole_HasAPermissionEntry() =>
        SupplyChainPermissions.Roles.Should().BeEquivalentTo(Enum.GetValues<SupplyChainRole>());

    [Fact]
    public void PermissionTable_MatchesTheAgreedRolesMatrix()
    {
        var buyer = SupplyChainPermissions.For(SupplyChainRole.Buyer);
        buyer.Sees.Should().Be(LineScope.Own);
        buyer.Edits.Should().BeEquivalentTo(new Dictionary<EntryField, LineScope>
        {
            [EntryField.Category] = LineScope.Own,
            [EntryField.Details] = LineScope.Own,
        });
        buyer.CanEditGenericCodes.Should().BeFalse();

        var planner = SupplyChainPermissions.For(SupplyChainRole.Planner);
        planner.Sees.Should().Be(LineScope.All);
        planner.Edits.Keys.Should().Equal(EntryField.PlannersNotes);

        var manager = SupplyChainPermissions.For(SupplyChainRole.Manager);
        manager.Sees.Should().Be(LineScope.All);
        manager.Edits.Keys.Should().BeEquivalentTo([EntryField.Category, EntryField.Details]);
        manager.CanEditGenericCodes.Should().BeTrue();
    }

    [Fact]
    public void Planner_EditsOnlyPlannersNotes_OnAnyLine()
    {
        var caller = Caller(SupplyChainRole.Planner);
        caller.CanEdit(EntryField.PlannersNotes, "ABUYER01", GenericCodes).Should().BeTrue();
        caller.CanEdit(EntryField.PlannersNotes, "PRGMGRD01", GenericCodes).Should().BeTrue();
        caller.CanEdit(EntryField.Category, "ABUYER01", GenericCodes).Should().BeFalse();
        caller.CanEdit(EntryField.Details, "ABUYER01", GenericCodes).Should().BeFalse();
    }
}
