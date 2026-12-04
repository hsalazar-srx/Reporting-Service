using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// A store written by an earlier build (schema 1: one Category menu for MSP lines only) is upgraded in place on start:
/// each entry gets the views it is offered on, and the PPW and OPO reason codes are added. Managers' own entries and
/// retirements are kept, and the upgrade runs once.
/// </summary>
public sealed class WorkbenchStoreMigrationTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-migrate-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private SqliteConnection Connect()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    /// <summary>The Category table and version as schema 1 left them, with the menu seeded and a manager's changes.</summary>
    private void CreateVersion1Store()
    {
        using var connection = Connect();
        connection.Execute("""
            CREATE TABLE SchemaInfo (Version INTEGER NOT NULL);
            INSERT INTO SchemaInfo (Version) VALUES (1);
            CREATE TABLE Category (
                Name      TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
                SortOrder INTEGER NOT NULL,
                Example   TEXT,
                IsActive  INTEGER NOT NULL DEFAULT 1);
            INSERT INTO Category (Name, SortOrder, Example, IsActive) VALUES
                ('Customer Supply', 1, NULL, 1),
                ('Received', 2, 'Makes the line OK', 1),
                ('Sourcing hold', 3, NULL, 1),
                ('Executed', 4, NULL, 0);
            """);
    }

    private static Dictionary<string, CategoryEntry> ByName(WorkbenchStore store) =>
        store.GetCategories(includeRetired: true).ToDictionary(c => c.Name);

    [Fact]
    public void AVersion1Store_IsUpgraded_EntriesGetTheirViews_AndTheReasonCodesAreAdded()
    {
        CreateVersion1Store();
        var store = new WorkbenchStore(_path);

        store.EnsureSchema();

        var menu = ByName(store);
        menu["Customer Supply"].Views.Should().BeEquivalentTo(CategoryView.Msp, CategoryView.Ppw, CategoryView.Po);
        menu["Received"].Views.Should().Equal(CategoryView.Msp);
        menu["Sourcing hold"].Views.Should().Equal(CategoryView.Msp);   // a manager's entry: it was an MSP menu
        menu["PO Released"].Views.Should().Equal(CategoryView.Ppw);
        menu["Part On Allocation"].Views.Should().Equal(CategoryView.Po);
        menu.Keys.Should().Contain(CategoryMenu.Default.Select(c => c.Name));
    }

    [Fact]
    public void TheUpgrade_KeepsAManagersRetirement_AndAddsNewEntriesAtTheEnd()
    {
        CreateVersion1Store();
        var store = new WorkbenchStore(_path);

        store.EnsureSchema();

        ByName(store)["Executed"].IsActive.Should().BeFalse();
        store.GetCategories().Take(3).Select(c => c.Name).Should().Equal("Customer Supply", "Received", "Sourcing hold");
    }

    [Fact]
    public void TheUpgrade_RunsOnce()
    {
        CreateVersion1Store();
        var store = new WorkbenchStore(_path);
        store.EnsureSchema();
        store.RetireCategory("PO Released");

        store.EnsureSchema();

        ByName(store)["PO Released"].IsActive.Should().BeFalse();
        using var connection = Connect();
        connection.ExecuteScalar<int>("SELECT MAX(Version) FROM SchemaInfo;").Should().Be(WorkbenchStore.SchemaVersion);
    }

    [Fact]
    public void AVersion2Store_IsUpgradedTo3_WithAFeedbackTable_AndKeepsWhatItHeld()
    {
        CreateVersion1Store();
        new WorkbenchStore(_path).EnsureSchema();                        // as the 2026-11-25 build left it...
        using (var connection = Connect())
        {
            connection.Execute("DROP TABLE Feedback; UPDATE SchemaInfo SET Version = 2;");   // ...before Feedback existed
        }

        var store = new WorkbenchStore(_path);
        store.EnsureSchema();

        using var check = Connect();
        check.ExecuteScalar<int>("SELECT MAX(Version) FROM SchemaInfo;").Should().Be(WorkbenchStore.SchemaVersion);
        check.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Feedback';")
            .Should().Be(1);
        ByName(store)["Sourcing hold"].Views.Should().Equal(CategoryView.Msp);
        new FeedbackService(store).Submit(new SupplyChainCaller(@"SRXGLOBAL\abuyer", SupplyChainRole.Buyer, []),
            FeedbackKind.Bug, "works after the upgrade", null).Outcome.Should().Be(FeedbackOutcome.Saved);
    }

    /// <summary>LineEntry and its history as the schema 3 build left them: one "updated" stamp per line.</summary>
    private void CreateVersion3Store()
    {
        CreateVersion1Store();
        new WorkbenchStore(_path).EnsureSchema();
        using var connection = Connect();
        connection.Execute("""
            DROP TABLE LineEntry;
            CREATE TABLE LineEntry (
                Division TEXT NOT NULL, LineKey TEXT NOT NULL, Category TEXT, Details TEXT, PlannersNotes TEXT,
                UpdatedBy TEXT NOT NULL, UpdatedUtc TEXT NOT NULL, PRIMARY KEY (Division, LineKey));
            INSERT INTO LineEntry VALUES ('D', 'K1', 'Expediting', NULL, 'Line stops Fri', 'SRXGLOBAL\aplanner', '2026-11-12T03:00:00');
            INSERT INTO LineEntry VALUES ('D', 'K2', NULL, NULL, NULL, 'SRXGLOBAL\abuyer', '2026-11-13T00:00:00');
            INSERT INTO EntryChange (Division, LineKey, Field, OldValue, NewValue, ChangedBy, ChangedUtc) VALUES
                ('D', 'K1', 'Category', NULL, 'Received', 'SRXGLOBAL\abuyer', '2026-11-10T01:00:00'),
                ('D', 'K1', 'Category', 'Received', 'Expediting', 'SRXGLOBAL\amanager', '2026-11-11T02:00:00'),
                ('D', 'K1', 'PlannersNotes', NULL, 'Line stops Fri', 'SRXGLOBAL\aplanner', '2026-11-12T03:00:00'),
                ('L', 'K1', 'Details', NULL, 'another division', 'SRXGLOBAL\other', '2026-11-14T00:00:00'),
                ('D', 'K2', 'Details', 'gone', NULL, 'SRXGLOBAL\abuyer', '2026-11-13T00:00:00');
            UPDATE SchemaInfo SET Version = 3;
            """);
    }

    [Fact]
    public void AVersion3Store_IsUpgradedTo4_AndEachFieldsStampIsFilledFromTheHistory()
    {
        CreateVersion3Store();
        var store = new WorkbenchStore(_path);

        store.EnsureSchema();

        WorkbenchStore.SchemaVersion.Should().Be(4);
        var entries = store.ReadEntries("D", ["K1", "K2"]);
        entries["K1"].Should().Be(new LineEntryRecord("Expediting", null, "Line stops Fri", @"SRXGLOBAL\aplanner", "2026-11-12T03:00:00",
            CategoryUpdated: new FieldStamp(@"SRXGLOBAL\amanager", "2026-11-11T02:00:00"),   // the last change, not the first
            DetailsUpdated: null,                                                         // the L line's history is not D's
            PlannersNotesUpdated: new FieldStamp(@"SRXGLOBAL\aplanner", "2026-11-12T03:00:00")));
        entries["K2"].DetailsUpdated.Should().Be(new FieldStamp(@"SRXGLOBAL\abuyer", "2026-11-13T00:00:00"));   // cleared
    }

    [Fact]
    public void TheUpgradeTo4_RunsOnce_SoALaterSaveIsNotOverwrittenByTheHistory()
    {
        CreateVersion3Store();
        var store = new WorkbenchStore(_path);
        store.EnsureSchema();
        using (var connection = Connect())
            connection.Execute("UPDATE LineEntry SET CategoryUpdatedBy = 'later' WHERE LineKey = 'K1';");

        store.EnsureSchema();

        store.ReadEntries("D", ["K1"])["K1"].CategoryUpdated!.By.Should().Be("later");
    }

    [Fact]
    public void AVersion1StoreWithAnEmptyMenu_IsLeftForTheSeed()
    {
        CreateVersion1Store();
        using (var connection = Connect()) connection.Execute("DELETE FROM Category;");
        var store = new WorkbenchStore(_path);

        store.EnsureSchema();
        store.SeedCategories(CategoryMenu.Default);

        store.GetCategories().Should().HaveCount(CategoryMenu.Default.Count);
    }

    [Fact]
    public void ANewStore_StartsAtTheCurrentVersion()
    {
        var store = new WorkbenchStore(_path);

        store.EnsureSchema();

        using var connection = Connect();
        connection.ExecuteScalar<int>("SELECT MAX(Version) FROM SchemaInfo;").Should().Be(WorkbenchStore.SchemaVersion);
    }
}
