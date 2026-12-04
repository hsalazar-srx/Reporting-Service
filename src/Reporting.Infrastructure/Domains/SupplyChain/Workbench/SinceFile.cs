namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>A PO line MOVEX holds that was entered after the morning MSP file was written.</summary>
/// <param name="Ref">The PO line.</param>
/// <param name="Status">Its lowest status now (15 = not yet sent, 20 = awaiting confirmation, ...).</param>
/// <param name="Entered">When the PO was entered (<c>MPHEAD.IARGDT</c> + <c>IARGTM</c>), server local time.</param>
public sealed record RaisedPo(PoLineRef Ref, string? Status, DateTime Entered);

/// <summary>
/// What changed in MOVEX since the morning MSP file (2026-12-03, "change 2" of the Buy status note). The file stays the
/// source of the MSP columns; this only overlays the PO raised since, so a buyer who raises a PO in the afternoon sees
/// the line leave No PO straight away instead of the next morning.
///
/// A PO is matched to a No PO line by item, within the division the open PO lines were read for. That is no looser
/// than MSP itself, which matches POs to MOs by item alone (<c>MSP/context/MSP_Source_Code/db/dbmovex.php:1244</c>,
/// read 2026-12-03). So the line says a PO was raised for the item, not that it covers this MO; the next file says
/// which MO MSP gives it to.
/// </summary>
public static class SinceFile
{
    /// <summary>
    /// For each item, the first PO line entered at or after <paramref name="fileWrittenAt"/> that no stored line already
    /// carries. A PO line on a stored line was in the file (entered that morning before it was written), so it is
    /// not news. Lines without an entry time are left out.
    /// </summary>
    public static IReadOnlyDictionary<string, RaisedPo> RaisedByItem(
        IEnumerable<PoAction> openLines, DateTime fileWrittenAt, IReadOnlySet<PoLineRef> onStoredLines) =>
        openLines
            .Where(a => a.Entered is { } entered && entered >= fileWrittenAt && !onStoredLines.Contains(a.Ref))
            .GroupBy(a => a.Item.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(a => a.Entered).ThenBy(a => a.Ref.Po, StringComparer.Ordinal).ThenBy(a => a.Ref.Line)
                    .ThenBy(a => a.Ref.Sub).Select(a => new RaisedPo(a.Ref, a.Status, a.Entered!.Value)).First(),
                StringComparer.OrdinalIgnoreCase);
}
