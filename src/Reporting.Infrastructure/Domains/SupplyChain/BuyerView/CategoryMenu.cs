namespace Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

/// <summary>One entry of the Category menu.</summary>
public sealed record CategoryEntry(string Name, string? Example, bool IsActive);

/// <summary>
/// The menu loaded into an empty database on first run: the 19 entries of the "Category Menu" tab in
/// Kar Mei's WW41 workbook, with the example remarks from its ReadMe. After that the database is the
/// source of truth and managers add and retire entries.
///
/// Unverified: the names were copied from the Supply Chain mockup, which transcribed the workbook.
/// Check them against the workbook before UAT.
/// </summary>
public static class CategoryMenu
{
    public static readonly IReadOnlyList<(string Name, string? Example)> Default =
    [
        ("EOL Component/EOL Project/MPN Issue", null),
        ("NPI/ECN/Pending First Article Inspection", null),
        ("Attrition/Pending Demand Close Short", null),
        ("Pending PPV/Excess Approval/Pending Quote from MQA/Pending STD Cost update", null),
        ("Customer Supply", null),
        ("On Hold - Management Direction", null),
        ("Propose Alternative - Available", "MPN ABC123 → ABC456 / Manufacturer XYZ / Supplier Mouser / Customer approval required"),
        ("Propose Alternative - Not Available", "No drop-in equivalent, manufacturer-specific design"),
        ("Broker Option", "Engaged broker has 5K pcs available, PPV submitted"),
        ("Sole-source with no viable alternative", "Current PO under expediting"),
        ("Pending Supplier/Pending Buyer Action", null),
        ("Pending PO confirmation", null),
        ("Sourcing Rule related issue", null),
        ("Pending Status : 42/43/B2BE", null),
        ("Received", "Makes the line OK"),
        ("In-Transit", null),
        ("Expediting", null),
        ("Others-Please specify", null),
        ("No Purchase Action Required", null),
    ];
}
