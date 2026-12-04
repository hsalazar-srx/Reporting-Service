namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// An open PO line with the action the weekly supplier action report gives it. Read live from DB2 by a port of the
/// DBSRV view <c>dbo.EmailSuppliersDatasource</c> and its <c>dbo.WorkingDays</c>, which matched the view on every one of
/// 5,518 PO lines on 2026-11-19 (<c>MSP/context/DBSRV-discovery/14-opo-action-port.sql</c>; Reporting-Service
/// <c>docs/supply-chain/04-open-po-actions.md</c>). Dates of 0 in MOVEX are null here.
/// </summary>
/// <param name="NewRequiredDate">MRP's alternate planning date (<c>MITPLO.MONNDT</c>), the report's "New Required ETA".</param>
/// <param name="DevConfirmDate">Deviating confirmed delivery date (<c>MPLINE.IBPDDT</c>), only when there is a new required date.</param>
/// <param name="Buyer">The item/warehouse buyer (<c>MITBAL.MBBUYE</c>), as the report uses.</param>
/// <param name="WorkingDays">Goods-receiving days between the confirmed and new required dates, both ends counted.</param>
/// <param name="ActionCode">Which of the report's rules matched: one of <see cref="PoActionCode"/>; its name is
/// <see cref="PoActionMenu.NameOf"/>.</param>
/// <param name="ReportAm">The report's "Action message (AM)" column: B7, B3, B1 or blank.</param>
/// <param name="MrpActionMessage">MRP's own action message on the line (<c>MITPLO.MOACTP</c>), blank if none.</param>
/// <param name="SupplierName">The supplier's name (<c>CIDMAS.IDSUNM</c>): buyers' OPO sheets filter on it. Not in the report's view.</param>
/// <param name="Entered">When the PO was entered in MOVEX (<c>MPHEAD.IARGDT</c> + <c>IARGTM</c>, server local time), to find
/// POs raised since the morning MSP file. Null when MOVEX holds no readable date and time. Not in the report's view.</param>
public sealed record PoAction(
    PoLineRef Ref,
    string Warehouse,
    string Item,
    string? ItemDescription,
    decimal? OrderQty,
    decimal? ReceivedQty,
    string? Status,
    DateOnly? OrderSent,
    DateOnly? RequestedDate,
    DateOnly? ConfirmedDate,
    DateOnly? NewRequiredDate,
    DateOnly? DevConfirmDate,
    string? Buyer,
    string? Supplier,
    string Facility,
    int? WorkingDays,
    string ActionCode,
    string? ReportAm,
    string? MrpActionMessage,
    string? SupplierName = null,
    DateTime? Entered = null)
{
    /// <summary>The key notes are kept under.</summary>
    public string Key => PoActionKey.For(Ref);
}

/// <summary>An open PO line as the Workbench shows it.</summary>
/// <param name="OtherMrpEntries">How many more MRP entries MOVEX holds for the line (normally 0).</param>
public sealed record PoActionRow(PoAction Action, int OtherMrpEntries);

/// <summary>
/// The fixed code of each rule of the supplier report, in the report's order (its CASE, first match wins). Rules and
/// names are fixed (Hector, 2026-11-23), so the Workbench and the report suppliers receive always agree; buyers narrow
/// the list with the Action filter. Codes rather than names travel between DB2, the API and the screen, so a
/// configurable list could be added later without touching the rules.
/// </summary>
public static class PoActionCode
{
    public const string Cancel = "CANCEL";
    public const string Confirm = "CONFIRM";
    public const string Defer = "DEFER";
    public const string BringForward = "BRING_FORWARD";
    public const string NoAction = "NO_ACTION";
    public const string NoteNoAction = "NOTE_NO_ACTION";

    /// <summary>
    /// Not a rule of the report: a PO line at status 15, released but not yet printed or sent to the supplier
    /// (2026-12-03). It has no action, since the supplier has nothing to act on yet, and is left out of the
    /// supplier report download, which stays the report's 20-74.
    /// </summary>
    public const string NotSent = "NOT_SENT";

    public static readonly IReadOnlyList<string> All = [Cancel, Confirm, Defer, BringForward, NoAction, NoteNoAction, NotSent];

    public static bool IsKnown(string? code) =>
        !string.IsNullOrWhiteSpace(code) && All.Contains(code.Trim().ToUpperInvariant());
}

/// <summary>
/// The actions' names and hints, in the supplier report's own words (<c>06-find-email-recipient.rpt.txt:28-41</c>)
/// and its order. Fixed, not configurable (Hector, 2026-11-23).
/// </summary>
public static class PoActionMenu
{
    public static readonly IReadOnlyList<(string Code, string Name, string? Hint)> Default =
    [
        (PoActionCode.Cancel, "Cancellation", "MRP says cancel the line (action message B7)."),
        (PoActionCode.Confirm, "Please confirm order", "No confirmed date yet and the line is not at status 35."),
        (PoActionCode.Defer, "Goods to be Deferred", "Confirmed more than 4 receiving days before MRP's new date."),
        (PoActionCode.BringForward, "Goods to be brought forward", "Confirmed after MRP's new date."),
        (PoActionCode.NoAction, "No action required", "At status 35 with no confirmed date, or confirmed as requested."),
        (PoActionCode.NoteNoAction, "Note: No action required", "None of the other rules applies."),
        (PoActionCode.NotSent, "Not yet sent", "Released in MOVEX but not yet printed or sent to the supplier (status 15)."),
    ];

    /// <summary>The name of a code, or the code itself if it is not one of the six.</summary>
    public static string NameOf(string code) =>
        Default.FirstOrDefault(d => string.Equals(d.Code, code, StringComparison.OrdinalIgnoreCase)).Name ?? code;
}

/// <summary>The key an open PO line's notes are stored under in <c>LineEntry</c>: <c>PO|po.line.sub</c>.</summary>
public static class PoActionKey
{
    public const string Prefix = "PO|";

    public static string For(PoLineRef reference) => Prefix + reference;

    public static bool TryParse(string? key, out PoLineRef reference)
    {
        reference = default;
        return key is not null && key.StartsWith(Prefix, StringComparison.Ordinal) &&
               PoLineRef.TryParse(key[Prefix.Length..], out reference);
    }
}

public static class PoActionRules
{
    /// <summary>
    /// One row per PO line, in PO line order. MOVEX can hold two MRP entries for one line; the supplier report then
    /// sends the line twice. Here the entry with the earliest new required date is kept (the more urgent one; an entry
    /// without a date loses to one with), and the row says how many others there were.
    /// </summary>
    public static IReadOnlyList<PoActionRow> OneRowPerPoLine(IEnumerable<PoAction> actions) =>
        actions
            .GroupBy(a => a.Ref)
            .Select(g =>
            {
                var ordered = g.OrderBy(a => a.NewRequiredDate is null).ThenBy(a => a.NewRequiredDate).ToList();
                return new PoActionRow(ordered[0], ordered.Count - 1);
            })
            .OrderBy(r => r.Action.Ref.Po, StringComparer.Ordinal)
            .ThenBy(r => r.Action.Ref.Line)
            .ThenBy(r => r.Action.Ref.Sub)
            .ToList();
}
