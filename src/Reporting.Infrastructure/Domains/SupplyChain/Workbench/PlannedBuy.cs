namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// One PPW planned buy: a purchase proposal (<c>MPOPLP</c>) with the columns of Stargile's PPW export
/// (<c>MSP/context/DBSRV-discovery/07-ppw-all-buyers.sql</c>, validated against Kar Mei's export 2026-10-27) and its
/// release date. Dates of 0 in MOVEX are null here.
/// </summary>
public sealed record PlannedBuy(
    string Facility,
    string Warehouse,
    string Item,
    long PlanOrder,
    int PlanSub,
    int PlanSub2,
    string? ActionMessage,
    decimal? ShortageQty,
    DateOnly? PlanDate,
    DateOnly? ReleaseDate,
    decimal? PlanQty,
    string? Status,
    string? WarningMessage,
    string? Supplier,
    string? SupplierName,
    string? OurReference,
    string? Currency,
    string? ItemName,
    decimal? PurchasePrice,
    string? GoodsReceivingMethod,
    DateOnly? AlternatePlanDate,
    decimal? CostPrice,
    string? ExternalInstruction,
    string? Mpn,
    string? Text,
    string Division,
    string? Buyer)
{
    /// <summary>The key notes are kept under: warehouse + item, so they survive MRP renumbering the proposal.</summary>
    public string Key => PlannedBuyKey.For(Warehouse, Item);
}

/// <summary>
/// An open MO's use of an item in a warehouse, with the MO's customer as MSP names it: the customer order's customer
/// number when the MO has one, otherwise the item group of the MO's product (<c>dbmovex.php:382-387</c>).
/// <paramref name="Label"/> is the text MSP would print (account name, or the item group's text).
/// </summary>
public sealed record PlannedBuyDemand(string Warehouse, string Item, string? CustomerNumber, string? ItemGroup, string? Label);

/// <summary>What MOVEX holds for a division: the planned buys up to a release date, and the open-MO demand for their items.</summary>
public sealed record PlannedBuySnapshot(IReadOnlyList<PlannedBuy> Buys, IReadOnlyList<PlannedBuyDemand> Demand);

/// <summary>A planned buy as the Workbench shows it.</summary>
/// <param name="Customers">Every customer whose open MOs use the item in the warehouse, as MSP names them, sorted.</param>
/// <param name="LongWindowCustomer">The configured long-window customer it serves, or null.</param>
/// <param name="WithinWindow">Release date before today + the division's window: what Stargile's PPW shows.</param>
public sealed record PlannedBuyRow(PlannedBuy Buy, IReadOnlyList<string> Customers, string? LongWindowCustomer, bool WithinWindow);

/// <summary>The key a planned buy's notes are stored under in <c>LineEntry</c>: <c>PPW|warehouse|item</c>.</summary>
public static class PlannedBuyKey
{
    public const string Prefix = "PPW|";

    public static string For(string warehouse, string item) => $"{Prefix}{warehouse.Trim()}|{item.Trim()}";

    /// <summary>Reads a key back. The item may itself contain '|'; the warehouse may not.</summary>
    public static bool TryParse(string? key, out string warehouse, out string item)
    {
        warehouse = item = string.Empty;
        if (key is null || !key.StartsWith(Prefix, StringComparison.Ordinal)) return false;

        var rest = key[Prefix.Length..];
        var bar = rest.IndexOf('|');
        if (bar <= 0 || bar == rest.Length - 1) return false;

        warehouse = rest[..bar];
        item = rest[(bar + 1)..];
        return true;
    }
}

/// <summary>
/// Which planned buys the Workbench shows (purchasing, 2026-11-18): release date before today + the division's window,
/// or before today + the long window when an open MO of a long-window customer uses the item in the same warehouse.
/// A shared component takes the long window. Verified on division D, 2026-11-18: of 1,313 buys due in 14 days to two
/// years, 1,312 traced to an open MO (MSP/context/DBSRV-discovery/12-ppw-long-window-checks.sql).
/// </summary>
public static class PlannedBuyRules
{
    /// <summary>
    /// The release date MOVEX must be asked for buys before: the long window when long-window customers are
    /// configured (their buys can be that far out), else the division's window. Null for a division with no window.
    /// </summary>
    public static DateOnly? ReleaseCutoff(PlannedBuysOptions options, string division, DateOnly today)
    {
        if (options.WindowDaysFor(division) is not { } days) return null;
        return today.AddDays(options.LongWindowCustomers.Count > 0 ? options.LongWindowDays : days);
    }

    /// <summary>The planned buys to show, earliest release first, then warehouse, item and plan order.</summary>
    public static IReadOnlyList<PlannedBuyRow> Rows(
        PlannedBuySnapshot snapshot, PlannedBuysOptions options, string division, DateOnly today)
    {
        if (options.WindowDaysFor(division) is not { } days) return [];

        var windowEnd = today.AddDays(days);
        var longEnd = today.AddDays(options.LongWindowDays);

        var demand = snapshot.Demand
            .GroupBy(d => (d.Warehouse.Trim(), d.Item.Trim()))
            .ToDictionary(g => g.Key, g => g.ToList());

        var rows = new List<PlannedBuyRow>();
        foreach (var buy in snapshot.Buys)
        {
            var uses = demand.GetValueOrDefault((buy.Warehouse.Trim(), buy.Item.Trim())) ?? [];
            var longCustomer = uses
                .Select(d => options.LongWindowCustomerFor(d.CustomerNumber, d.ItemGroup))
                .FirstOrDefault(name => name is not null);

            // Stargile compares "release date < cutoff"; a zero (unknown) release date passes that test.
            var withinWindow = buy.ReleaseDate is not { } release || release < windowEnd;
            var withinLong = longCustomer is not null && (buy.ReleaseDate is not { } r || r < longEnd);
            if (!withinWindow && !withinLong) continue;

            var customers = uses
                .Select(d => d.Label?.Trim())
                .Where(label => !string.IsNullOrEmpty(label))
                .Select(label => label!)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();

            rows.Add(new PlannedBuyRow(buy, customers, longCustomer, withinWindow));
        }

        return rows
            .OrderBy(r => r.Buy.ReleaseDate ?? DateOnly.MinValue)
            .ThenBy(r => r.Buy.Warehouse, StringComparer.Ordinal)
            .ThenBy(r => r.Buy.Item, StringComparer.Ordinal)
            .ThenBy(r => r.Buy.PlanOrder)
            .ToList();
    }
}
