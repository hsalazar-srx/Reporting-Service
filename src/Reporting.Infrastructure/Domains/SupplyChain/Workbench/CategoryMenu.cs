namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>One entry of the Category menu, with the Workbench views it is offered on (<see cref="CategoryView"/>).</summary>
public sealed record CategoryEntry(string Name, string? Example, bool IsActive, IReadOnlyList<string> Views);

/// <summary>An entry to load into the menu, offered on the given views.</summary>
public sealed record CategorySeed(string Name, string? Example, IReadOnlyList<string> Views);

/// <summary>
/// The Workbench views a Category entry can be offered on. Buyers already keep one reason list per Excel sheet (the MSP
/// workbook's Category Menu, the PPW KPI reason codes, the OPO PPC reason codes); the Workbench keeps them as one menu
/// in which each entry says where it applies, so words the sheets share are one entry.
/// </summary>
public static class CategoryView
{
    public const string Msp = "msp";
    public const string Ppw = "ppw";
    public const string Po = "po";

    public static readonly IReadOnlyList<string> All = [Msp, Ppw, Po];

    public static bool IsKnown(string? view) => view is not null && All.Contains(view);

    /// <summary>The view a row belongs to, from its key: <c>PPW|…</c> planned buys, <c>PO|…</c> open PO lines, anything else an MSP line.</summary>
    public static string ForLineKey(string? lineKey) =>
        PlannedBuyKey.TryParse(lineKey, out _, out _) ? Ppw
        : PoActionKey.TryParse(lineKey, out _) ? Po
        : Msp;

    /// <summary>
    /// The views whose entries a row takes. An MSP line also takes the Open PO codes: the Open PO actions tab was folded
    /// into MSP lines (two tabs, 2026-12-04), so a PO action is worked on its MSP line. This is the plan's default for
    /// question Q9 to purchasing; the screen offers those codes only on lines with a PO action.
    /// </summary>
    public static IReadOnlyList<string> AcceptedFor(string? lineKey) =>
        ForLineKey(lineKey) is var view && view == Msp ? [Msp, Po] : [view];

    /// <summary>How a refusal names the view to a person.</summary>
    public static string Describe(string view) => view switch
    {
        Ppw => "PPW planned buys",
        Po => "open PO lines",
        _ => "MSP lines",
    };

    /// <summary>The stored form: the known views in <see cref="All"/>'s order, comma-separated.</summary>
    internal static string Join(IEnumerable<string> views)
    {
        var wanted = views.Select(v => v.Trim().ToLowerInvariant()).ToHashSet();
        return string.Join(",", All.Where(wanted.Contains));
    }

    internal static IReadOnlyList<string> Split(string? stored)
    {
        var found = (stored ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return All.Where(found.Contains).ToList();
    }
}

/// <summary>
/// The menu loaded into an empty database on first run, and added to a schema-1 database once on upgrade. After that
/// the database is the source of truth and managers add and retire entries.
///
/// Sources (IT-Strategy/Improvements/Purchasing-Processes):
/// <list type="bullet">
/// <item>MSP lines: the 19 entries of the "Category Menu" tab of <c>WW 41_Single Real-Time Weekly MSP Report_05-Oct-2026.xlsx</c>,
/// with the example remarks from its ReadMe; names checked against the tab 2026-11-25.</item>
/// <item>PPW planned buys: the "KPI code" tab of <c>PPW_28Sep26 Planned buys weekly generated demand.xlsx</c> (codes effective
/// 22 Jul 2024, without their numbers), plus "PO Released", the most used value in its KPI reason code column.</item>
/// <item>Open PO lines: the "reason code" tab of <c>OPO_280926_WW40_L01 outstanding orders.xlsx</c> (PPC reason codes, every
/// action type's list together).</item>
/// </list>
/// Where two sheets use the same words, one entry is offered on both. Near-synonyms ("Expediting" and "Expedition In
/// Progress", "In-Transit" and "Part In-Transit", "Others-Please specify" and "Others-Please explain") are kept apart
/// until purchasing agrees one standard list.
/// </summary>
public static class CategoryMenu
{
    private static CategorySeed Entry(string name, params string[] views) => new(name, null, views);

    public static readonly IReadOnlyList<CategorySeed> Default =
    [
        // MSP workbook menu, in its order. The first six and "Pending Supplier/Pending Buyer Action" are PPW KPI codes too.
        Entry("EOL Component/EOL Project/MPN Issue", CategoryView.Msp, CategoryView.Ppw),
        Entry("NPI/ECN/Pending First Article Inspection", CategoryView.Msp, CategoryView.Ppw),
        Entry("Attrition/Pending Demand Close Short", CategoryView.Msp, CategoryView.Ppw),
        Entry("Pending PPV/Excess Approval/Pending Quote from MQA/Pending STD Cost update", CategoryView.Msp, CategoryView.Ppw),
        Entry("Customer Supply", CategoryView.Msp, CategoryView.Ppw, CategoryView.Po),
        Entry("On Hold - Management Direction", CategoryView.Msp, CategoryView.Ppw),
        new("Propose Alternative - Available", "MPN ABC123 → ABC456 / Manufacturer XYZ / Supplier Mouser / Customer approval required",
            [CategoryView.Msp]),
        new("Propose Alternative - Not Available", "No drop-in equivalent, manufacturer-specific design", [CategoryView.Msp]),
        new("Broker Option", "Engaged broker has 5K pcs available, PPV submitted", [CategoryView.Msp]),
        new("Sole-source with no viable alternative", "Current PO under expediting", [CategoryView.Msp]),
        Entry("Pending Supplier/Pending Buyer Action", CategoryView.Msp, CategoryView.Ppw, CategoryView.Po),
        Entry("Pending PO confirmation", CategoryView.Msp),
        Entry("Sourcing Rule related issue", CategoryView.Msp),
        Entry("Pending Status : 42/43/B2BE", CategoryView.Msp),
        new("Received", "Makes the line OK", [CategoryView.Msp]),
        Entry("In-Transit", CategoryView.Msp),
        Entry("Expediting", CategoryView.Msp),
        Entry("Others-Please specify", CategoryView.Msp),
        Entry("No Purchase Action Required", CategoryView.Msp),

        // PPW KPI reason codes not on the MSP menu.
        Entry("LT Improvement/BIM/To be STP", CategoryView.Ppw),
        Entry("PO Released", CategoryView.Ppw),

        // OPO PPC reason codes not on the MSP menu: pull in, push out and cancellation, then please confirm.
        Entry("Credit Hold", CategoryView.Po),
        Entry("Part On Allocation", CategoryView.Po),
        Entry("Expedition In Progress", CategoryView.Po),
        Entry("NCNR / Out of Reschedule / Cancellation Windows", CategoryView.Po),
        Entry("Part In-Transit", CategoryView.Po),
        Entry("Pending Plant's Feedback", CategoryView.Po),
        Entry("TT Payment", CategoryView.Po),
        Entry("Pending EQ/First Article Inspection", CategoryView.Po),
        Entry("Buyer Missed Out", CategoryView.Po),
        Entry("Pending Supplier", CategoryView.Po),
        Entry("Pricing/MOQ/MFR/MPN/NRND Issue", CategoryView.Po),
        Entry("NCNR pending approval", CategoryView.Po),
        Entry("Executed", CategoryView.Po),
        Entry("Others", CategoryView.Po),
        Entry("Others-Please explain", CategoryView.Po),
    ];
}
