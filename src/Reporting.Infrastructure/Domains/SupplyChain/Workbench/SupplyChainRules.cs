namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// The tunable values behind the Workbench's business rules. Bound from the <c>SupplyChainRules</c>
/// configuration section so a rename or a new status is a settings change, not a deploy.
///
/// Lists default to empty here and take their values from appsettings.json: .NET configuration
/// binding appends to a list's default instead of replacing it (the duplicate-division bug).
/// The formula itself (see <see cref="OkNgPolicy"/>) is deliberately not configurable: purchasing
/// agreed one rule on 2026-11-05 and an editable expression could not be tested or audited.
/// </summary>
public sealed class SupplyChainRules
{
    public const string SectionName = "SupplyChainRules";

    /// <summary>The category that makes a line OK whatever its ETA (purchasing, 2026-11-05).</summary>
    public string OkCategory { get; set; } = string.Empty;

    /// <summary>
    /// PO line statuses at which the ETA is shown empty. "20" = waiting for the supplier's confirmation,
    /// when the date is only the requested one (Kar Mei, 2026-11-06).
    /// </summary>
    public List<string> NoEtaStatuses { get; set; } = [];

    /// <summary>
    /// PO line statuses that mean the order was cancelled. "99" = cancelled order (a buyer to Hector, 2026-12-03). Such
    /// a line has no ETA, is always NG, and counts in No PO: the buyer's next step is to raise a PO (Hector, 2026-12-03).
    /// </summary>
    public List<string> CancelledStatuses { get; set; } = [];

    /// <summary>
    /// Generic buyer codes (e.g. PRGMGRD01) that only managers may edit, until the lines are
    /// reassigned in MOVEX (purchasing, 2026-11-05).
    /// </summary>
    public List<string> ManagerOnlyBuyerCodes { get; set; } = [];

    /// <summary>Refuses a configuration that would silently change the rules (an empty OK category).</summary>
    public SupplyChainRules Validated()
    {
        if (string.IsNullOrWhiteSpace(OkCategory))
            throw new InvalidOperationException(
                $"{SectionName}:OkCategory is not set. Without it no category can make a line OK; see appsettings.json.");
        return this;
    }
}
