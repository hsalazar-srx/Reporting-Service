using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The Category menu buyers pick from (Kar Mei's "Category Menu", 19 entries). It is stored in the
/// database so managers can add and retire entries; retired entries stay so old values remain readable.
/// </summary>
public sealed class CategoryMenuTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"buyerview-cat-{Guid.NewGuid():N}.db");
    private readonly BuyerViewStore _store;

    public CategoryMenuTests()
    {
        _store = new BuyerViewStore(_path);
        _store.EnsureSchema();
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    [Fact]
    public void DefaultMenu_Has19Entries_IncludingTheOkCategory()
    {
        CategoryMenu.Default.Should().HaveCount(19);
        CategoryMenu.Default.Select(c => c.Name).Should().OnlyHaveUniqueItems().And.Contain("Received");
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
