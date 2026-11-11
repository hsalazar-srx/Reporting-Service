namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

public enum SupplyChainRole
{
    Buyer,
    Planner,
    Manager,
}

/// <summary>The entry fields a person can write against a line.</summary>
public enum EntryField
{
    Category,
    Details,
    PlannersNotes,
}

/// <summary>Which lines a role can see (and, for editable fields, edit).</summary>
public enum LineScope
{
    /// <summary>Only lines whose buyer code is one of the person's own.</summary>
    Own,

    /// <summary>Every line.</summary>
    All,
}

/// <param name="Sees">Which lines the role can see.</param>
/// <param name="Edits">The fields the role may write, with the scope each applies to.</param>
/// <param name="CanEditGenericCodes">Whether the role may edit lines held by a manager-only (generic) buyer code.</param>
public sealed record RolePermission(
    LineScope Sees,
    IReadOnlyDictionary<EntryField, LineScope> Edits,
    bool CanEditGenericCodes);

/// <summary>
/// The one place that says who sees and edits what. Matches the roles table agreed with purchasing
/// on 2026-11-05 (design note "Purchasing answers", plan "Roles"):
///
/// | Role    | Sees      | Edits                                                          |
/// | Buyer   | own lines | Category, Details on own lines (never generic buyer codes)     |
/// | Planner | all lines | Planners Notes only                                            |
/// | Manager | all lines | Category, Details on all lines, including generic buyer codes  |
///
/// A new role or field is a change here and a test row, not a hunt through the code.
/// </summary>
public static class SupplyChainPermissions
{
    private static readonly IReadOnlyDictionary<SupplyChainRole, RolePermission> Table =
        new Dictionary<SupplyChainRole, RolePermission>
        {
            [SupplyChainRole.Buyer] = new(LineScope.Own, new Dictionary<EntryField, LineScope>
            {
                [EntryField.Category] = LineScope.Own,
                [EntryField.Details] = LineScope.Own,
            }, CanEditGenericCodes: false),

            [SupplyChainRole.Planner] = new(LineScope.All, new Dictionary<EntryField, LineScope>
            {
                [EntryField.PlannersNotes] = LineScope.All,
            }, CanEditGenericCodes: true),

            [SupplyChainRole.Manager] = new(LineScope.All, new Dictionary<EntryField, LineScope>
            {
                [EntryField.Category] = LineScope.All,
                [EntryField.Details] = LineScope.All,
            }, CanEditGenericCodes: true),
        };

    public static RolePermission For(SupplyChainRole role) => Table[role];

    /// <summary>Every role that has an entry; a test fails if a role is added to the enum without one.</summary>
    public static IEnumerable<SupplyChainRole> Roles => Table.Keys;
}
