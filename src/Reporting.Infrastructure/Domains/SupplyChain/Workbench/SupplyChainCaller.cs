namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// Who is calling, as SM-Portal reports it in the <c>X-SC-User</c> and <c>X-SC-Role</c> headers.
/// SM-Portal resolves the role from the person's AD groups; Reporting-Service trusts the headers
/// because only SM-Portal holds the API key. What each role may do is in <see cref="SupplyChainPermissions"/>.
/// </summary>
public sealed record SupplyChainCaller(string User, SupplyChainRole Role, IReadOnlyList<string> BuyerCodes)
{
    public const string UserHeader = "X-SC-User";
    public const string RoleHeader = "X-SC-Role";

    public static bool TryParse(string? user, string? role, out SupplyChainCaller? caller) =>
        TryParse(user, role, [], out caller);

    public static bool TryParse(string? user, string? role, IReadOnlyList<string> buyerCodes, out SupplyChainCaller? caller)
    {
        caller = null;
        var name = role?.Trim();
        // Enum.TryParse also accepts numbers ("1"); only the three names are valid.
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(name) || int.TryParse(name, out _) ||
            !Enum.TryParse<SupplyChainRole>(name, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            return false;

        caller = new SupplyChainCaller(user.Trim(), parsed, buyerCodes);
        return true;
    }

    /// <summary>The same person with the MOVEX buyer codes their account maps to.</summary>
    public SupplyChainCaller WithBuyerCodes(IReadOnlyList<string> buyerCodes) => this with { BuyerCodes = buyerCodes };

    /// <summary>The buyer codes whose lines this person may see: null for every line, else their own codes.</summary>
    public IReadOnlyCollection<string>? VisibleBuyerCodes =>
        SupplyChainPermissions.For(Role).Sees == LineScope.All ? null : BuyerCodes;

    public bool CanSee(string? lineBuyerCode) =>
        InScope(SupplyChainPermissions.For(Role).Sees, lineBuyerCode);

    /// <summary>
    /// Whether this person may write <paramref name="field"/> on a line held by <paramref name="lineBuyerCode"/>.
    /// <paramref name="managerOnlyCodes"/> are the generic buyer codes (<see cref="SupplyChainRules.ManagerOnlyBuyerCodes"/>).
    /// </summary>
    public bool CanEdit(EntryField field, string? lineBuyerCode, IReadOnlyCollection<string> managerOnlyCodes)
    {
        var permission = SupplyChainPermissions.For(Role);
        if (!permission.Edits.TryGetValue(field, out var scope)) return false;
        if (!permission.CanEditGenericCodes && IsIn(managerOnlyCodes, lineBuyerCode)) return false;
        return InScope(scope, lineBuyerCode);
    }

    private bool InScope(LineScope scope, string? lineBuyerCode) =>
        scope == LineScope.All || IsIn(BuyerCodes, lineBuyerCode);

    private static bool IsIn(IEnumerable<string> codes, string? code) =>
        !string.IsNullOrWhiteSpace(code) &&
        codes.Any(c => string.Equals(c.Trim(), code.Trim(), StringComparison.OrdinalIgnoreCase));
}
