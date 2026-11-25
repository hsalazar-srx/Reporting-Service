namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// Settings for the PPW planned-buy rows (section <c>PlannedBuys</c>).
///
/// A planned buy is shown when its release date is before today + the division's window (Stargile's PPW uses 14
/// days; purchasing, 2026-11-18: D 14, L 7), or before today + <see cref="LongWindowDays"/> when it serves one of the
/// <see cref="LongWindowCustomers"/>. Lists and the window map default to empty and take their values from
/// appsettings: configuration binding appends to a list's default instead of replacing it.
///
/// The long-window customers' codes are kept in the deployed appsettings only, not in the repository.
/// </summary>
public sealed class PlannedBuysOptions
{
    public const string SectionName = "PlannedBuys";

    /// <summary>The longest window accepted, about ten years: a guard against a typo, not a business rule.</summary>
    public const int MaxDays = 3650;

    /// <summary>Days ahead of today, per division (D, L), within which a planned buy's release date shows it.</summary>
    public Dictionary<string, int> WindowDays { get; set; } = [];

    /// <summary>Days ahead for the long-window customers' planned buys. Two years (purchasing, 2026-11-18).</summary>
    public int LongWindowDays { get; set; } = 730;

    public List<LongWindowCustomer> LongWindowCustomers { get; set; } = [];

    /// <summary>The division's window in days, or null when the division has none configured.</summary>
    public int? WindowDaysFor(string? division)
    {
        if (string.IsNullOrWhiteSpace(division)) return null;
        var wanted = division.Trim();
        foreach (var (key, days) in WindowDays)
            if (string.Equals(key.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                return days;
        return null;
    }

    /// <summary>
    /// The configured name of the long-window customer an MO belongs to, or null. An MO with a customer order is
    /// matched by its customer number; one without is matched by its product's item group (the way MSP names the
    /// customer). Codes are compared trimmed, because MOVEX pads them.
    /// </summary>
    public string? LongWindowCustomerFor(string? customerNumber, string? itemGroup)
    {
        foreach (var customer in LongWindowCustomers)
            if (Contains(customer.CustomerNumbers, customerNumber) || Contains(customer.ItemGroups, itemGroup))
                return customer.Name.Trim();
        return null;
    }

    /// <summary>Refuses values that would misbehave rather than show the wrong planned buys.</summary>
    public PlannedBuysOptions Validated()
    {
        foreach (var (division, days) in WindowDays)
            if (days is < 1 or > MaxDays)
                throw new InvalidOperationException(
                    $"{SectionName}:WindowDays:{division} must be 1 to {MaxDays} days, not {days}.");

        var longest = WindowDays.Count == 0 ? 1 : WindowDays.Values.Max();
        if (LongWindowDays < longest || LongWindowDays > MaxDays)
            throw new InvalidOperationException(
                $"{SectionName}:LongWindowDays must be {longest} to {MaxDays} days (at least every division's window), not {LongWindowDays}.");

        for (var i = 0; i < LongWindowCustomers.Count; i++)
        {
            var customer = LongWindowCustomers[i];
            if (string.IsNullOrWhiteSpace(customer.Name))
                throw new InvalidOperationException($"{SectionName}:LongWindowCustomers:{i}:Name is empty.");
            if (!customer.CustomerNumbers.Concat(customer.ItemGroups).Any(c => !string.IsNullOrWhiteSpace(c)))
                throw new InvalidOperationException(
                    $"{SectionName}: long-window customer '{customer.Name}' has no customer number and no item group, so nothing would match it.");
        }

        return this;
    }

    private static bool Contains(IEnumerable<string> codes, string? code) =>
        !string.IsNullOrWhiteSpace(code) &&
        codes.Any(c => string.Equals(c?.Trim(), code.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>A customer whose planned buys get the long window.</summary>
public sealed class LongWindowCustomer
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Customer numbers (OCUSMA.OKCUNO): MOs with a customer order.</summary>
    public List<string> CustomerNumbers { get; set; } = [];

    /// <summary>Item groups (MITMAS.MMITGR) of the products built for the customer: MOs without a customer order.</summary>
    public List<string> ItemGroups { get; set; } = [];
}
