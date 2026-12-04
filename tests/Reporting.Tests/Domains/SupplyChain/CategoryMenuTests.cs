using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The Category menu buyers pick from (Kar Mei's "Category Menu", 19 entries). It is stored in the
/// database so managers can add and retire entries; retired entries stay so old values remain readable.
/// </summary>
public sealed class CategoryMenuTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-cat-{Guid.NewGuid():N}.db");
    private readonly WorkbenchStore _store;

    public CategoryMenuTests()
    {
        _store = new WorkbenchStore(_path);
        _store.EnsureSchema();
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private static IEnumerable<string> DefaultFor(string view) =>
        CategoryMenu.Default.Where(c => c.Views.Contains(view)).Select(c => c.Name);

    [Fact]
    public void DefaultMenu_ForMspLines_IsTheWorkbooksMenu_IncludingTheOkCategory()
    {
        // The 19 entries of the "Category Menu" tab of the WW41 MSP workbook.
        DefaultFor(CategoryView.Msp).Should().HaveCount(19).And.Contain("Received");
        CategoryMenu.Default.Select(c => c.Name).Should().OnlyHaveUniqueItems();
        CategoryMenu.Default.Should().OnlyContain(c => c.Views.Count > 0 && c.Views.All(CategoryView.IsKnown));
    }

    [Fact]
    public void DefaultMenu_ForPlannedBuys_IsThePpwKpiReasonCodes()
    {
        // "KPI code" tab of the PPW workbook (codes effective 22 Jul 2024), plus "PO Released", the most used value.
        DefaultFor(CategoryView.Ppw).Should().BeEquivalentTo(
            "EOL Component/EOL Project/MPN Issue",
            "NPI/ECN/Pending First Article Inspection",
            "Attrition/Pending Demand Close Short",
            "Pending PPV/Excess Approval/Pending Quote from MQA/Pending STD Cost update",
            "Customer Supply",
            "LT Improvement/BIM/To be STP",
            "On Hold - Management Direction",
            "Pending Supplier/Pending Buyer Action",
            "PO Released");
    }

    [Fact]
    public void DefaultMenu_ForOpenPoLines_IsTheOpoPpcReasonCodes()
    {
        // "reason code" tab of the OPO workbook, every action type's list together.
        DefaultFor(CategoryView.Po).Should().BeEquivalentTo(
            "Credit Hold", "Part On Allocation", "Pending Supplier/Pending Buyer Action", "Expedition In Progress",
            "Customer Supply", "Executed", "Others", "NCNR / Out of Reschedule / Cancellation Windows", "Part In-Transit",
            "Pending Plant's Feedback", "TT Payment", "Pending EQ/First Article Inspection", "Buyer Missed Out",
            "Pending Supplier", "Pricing/MOQ/MFR/MPN/NRND Issue", "NCNR pending approval", "Others-Please explain");
    }

    [Fact]
    public void DefaultMenu_ReusesOneEntry_WhereTheSheetsUseTheSameWords()
    {
        CategoryMenu.Default.Single(c => c.Name == "Customer Supply").Views
            .Should().BeEquivalentTo(CategoryView.Msp, CategoryView.Ppw, CategoryView.Po);
        CategoryMenu.Default.Single(c => c.Name == "Received").Views.Should().Equal(CategoryView.Msp);
    }

    [Fact]
    public void Seed_KeepsEachEntrysViews()
    {
        _store.SeedCategories([
            new CategorySeed("Received", null, [CategoryView.Msp]),
            new CategorySeed("Customer Supply", null, [CategoryView.Msp, CategoryView.Po]),
        ]);

        _store.GetCategories().Select(c => (c.Name, string.Join(",", c.Views)))
            .Should().Equal(("Received", "msp"), ("Customer Supply", "msp,po"));
    }

    [Fact]
    public void Seed_WithoutViews_OffersTheEntryOnEveryView()
    {
        _store.SeedCategories([("Expediting", null)]);

        _store.GetCategories().Single().Views.Should().Equal(CategoryView.All);
    }

    [Fact]
    public void CanonicalCategory_ForAView_OnlyFindsEntriesOfferedThere()
    {
        _store.SeedCategories([
            new CategorySeed("Received", null, [CategoryView.Msp]),
            new CategorySeed("Executed", null, [CategoryView.Po]),
        ]);

        _store.CanonicalCategory("received", CategoryView.Msp).Should().Be("Received");
        _store.CanonicalCategory("received", CategoryView.Po).Should().BeNull();
        _store.CanonicalCategory("EXECUTED", CategoryView.Po).Should().Be("Executed");
        _store.CanonicalCategory("Executed", CategoryView.Ppw).Should().BeNull();
    }

    [Fact]
    public void Add_WithViews_OffersTheEntryOnThoseViewsOnly()
    {
        _store.AddCategory("PO Released", null, [CategoryView.Ppw]).Should().BeTrue();

        _store.GetCategories().Single().Views.Should().Equal(CategoryView.Ppw);
    }

    [Theory]
    [InlineData("9118010|ITEM1|1", CategoryView.Msp)]
    [InlineData("PPW|D01|LFHY410004", CategoryView.Ppw)]
    [InlineData("PO|5306540.1.0", CategoryView.Po)]
    public void TheViewOfARow_ComesFromItsKey(string lineKey, string view)
    {
        CategoryView.ForLineKey(lineKey).Should().Be(view);
    }

    [Theory]
    [InlineData("9118010|ITEM1|1", new[] { CategoryView.Msp, CategoryView.Po })]
    [InlineData("PPW|D01|LFHY410004", new[] { CategoryView.Ppw })]
    [InlineData("PO|5306540.1.0", new[] { CategoryView.Po })]
    public void TheViewsARowTakesCategoriesFrom_AddThePoViewToMspLines(string lineKey, string[] views)
    {
        CategoryView.AcceptedFor(lineKey).Should().Equal(views);
    }

    [Fact]
    public void Seed_EmptyMenu_AddsEntriesInOrder()
    {
        _store.SeedCategories([("Expediting", null), ("Received", "Makes the line OK"), ("In-Transit", null)]);

        var menu = _store.GetCategories();
        menu.Select(c => c.Name).Should().Equal("Expediting", "Received", "In-Transit");
        menu[1].Example.Should().Be("Makes the line OK");
    }

    [Fact]
    public void Seed_MenuAlreadyHasEntries_ChangesNothing()
    {
        _store.SeedCategories([("Expediting", null)]);
        _store.RetireCategory("Expediting");

        _store.SeedCategories([("Expediting", null), ("Received", null)]);

        // A manager's changes survive a restart: the seed only fills an empty menu.
        _store.GetCategories(includeRetired: true).Select(c => c.Name).Should().Equal("Expediting");
        _store.GetCategories().Should().BeEmpty();
    }

    [Fact]
    public void Add_AppendsToTheEnd_AndRefusesADuplicateIgnoringCase()
    {
        _store.SeedCategories([("Expediting", null)]);

        _store.AddCategory("Sourcing hold", "waiting on a broker").Should().BeTrue();
        _store.AddCategory("  sourcing HOLD ", null).Should().BeFalse();

        _store.GetCategories().Select(c => c.Name).Should().Equal("Expediting", "Sourcing hold");
    }

    [Fact]
    public void Add_BlankName_IsRefused()
    {
        var act = () => _store.AddCategory("   ", null);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Retire_HidesTheEntry_ButKeepsItReadable()
    {
        _store.SeedCategories([("Expediting", null), ("Received", null)]);

        _store.RetireCategory("Expediting").Should().BeTrue();
        _store.RetireCategory("Never existed").Should().BeFalse();

        _store.GetCategories().Select(c => c.Name).Should().Equal("Received");
        _store.GetCategories(includeRetired: true).Single(c => c.Name == "Expediting").IsActive.Should().BeFalse();
    }

    [Fact]
    public void CanonicalCategory_GivesTheMenuSpelling_ForActiveEntriesOnly()
    {
        _store.SeedCategories([("In-Transit", null), ("Expediting", null)]);
        _store.RetireCategory("Expediting");

        _store.CanonicalCategory(" in-transit ").Should().Be("In-Transit");
        _store.CanonicalCategory("Expediting").Should().BeNull();   // retired: can't be chosen again
        _store.CanonicalCategory("Made up").Should().BeNull();
        _store.CanonicalCategory(null).Should().BeNull();
    }
}
