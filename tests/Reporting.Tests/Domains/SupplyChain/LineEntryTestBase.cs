using Dapper;
using Microsoft.Data.Sqlite;
using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Shared setup for the line-entry (PATCH) tests: a store holding one MO with three component lines,
/// one per buyer code, and a small Category menu.
/// </summary>
public abstract class LineEntryTestBase : IDisposable
{
    protected const string Division = "D";
    protected const string Mo = "9118010";

    protected const string OwnBuyer = "ABUYER01";
    protected const string OtherBuyer = "OTHER01";
    protected const string GenericBuyer = "PRGMGRD01";

    protected static readonly string OwnLine = $"{Mo}|ITEM1|1";
    protected static readonly string OtherLine = $"{Mo}|ITEM2|1";
    protected static readonly string GenericLine = $"{Mo}|ITEM3|1";
    protected static readonly string HeaderLine = $"MO|{Mo}";

    protected static readonly DateTime Now = new(2026, 11, 9, 1, 0, 0, DateTimeKind.Utc);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"buyerview-entry-{Guid.NewGuid():N}.db");
    protected readonly BuyerViewStore Store;
    protected DateTime Clock = Now;

    protected LineEntryTestBase(int busyTimeoutSeconds = 5)
    {
        Store = new BuyerViewStore(_path, busyTimeoutSeconds);
        Store.EnsureSchema();
        Store.SeedCategories([("Expediting", null), ("Received", null), ("In-Transit", null), ("Retired thing", null)]);
        Store.RetireCategory("Retired thing");

        var day = new DateOnly(2026, 11, 9);
        Store.ApplySnapshot(Division, "MSP-20261109.xlsx", day.ToDateTime(new TimeOnly(5, 50)), day,
        [
            BuyerViewStoreTests.Header(Mo),
            BuyerViewStoreTests.Component(Mo, "ITEM1") with { Buyer = OwnBuyer },
            BuyerViewStoreTests.Component(Mo, "ITEM2") with { Buyer = OtherBuyer },
            BuyerViewStoreTests.Component(Mo, "ITEM3") with { Buyer = GenericBuyer },
        ], Now, Now.AddMinutes(1));
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    protected LineEntryService Service() => new(Store, OkNgPolicyTests.Rules(), () => Clock);

    protected static SupplyChainCaller Buyer(string user = @"SRXGLOBAL\abuyer01", params string[] codes) =>
        new(user, SupplyChainRole.Buyer, codes.Length > 0 ? codes : [OwnBuyer]);

    protected static SupplyChainCaller Planner(string user = @"SRXGLOBAL\aplanner") =>
        new(user, SupplyChainRole.Planner, []);

    protected static SupplyChainCaller Manager(string user = @"SRXGLOBAL\amanager") =>
        new(user, SupplyChainRole.Manager, []);

    protected SqliteConnection Connect()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    protected long ChangeCount()
    {
        using var connection = Connect();
        return connection.ExecuteScalar<long>("SELECT COUNT(*) FROM EntryChange;");
    }

    protected long EntryCount()
    {
        using var connection = Connect();
        return connection.ExecuteScalar<long>("SELECT COUNT(*) FROM LineEntry;");
    }

    protected List<(string Field, string? OldValue, string? NewValue, string ChangedBy)> Changes(string lineKey)
    {
        using var connection = Connect();
        return connection
            .Query<(string Field, string? OldValue, string? NewValue, string ChangedBy)>(
                "SELECT Field, OldValue, NewValue, ChangedBy FROM EntryChange WHERE LineKey = @lineKey ORDER BY Id;",
                new { lineKey })
            .ToList();
    }
}
