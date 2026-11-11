namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// A PO line as MOVEX holds it now (<c>MPLINE</c>), read when the page loads rather than synced, so the
/// ETA and status are as fresh as the page (purchasing, 2026-11-05).
/// </summary>
/// <param name="Ref">The PO, line and sub-line.</param>
/// <param name="StatusLow">MPLINE.IBPUSL: the line's lowest status.</param>
/// <param name="StatusHigh">MPLINE.IBPUST: the line's highest status.</param>
/// <param name="ConfirmedDate">MPLINE.IBCODT as YYYYMMDD; 0 until the supplier confirms.</param>
/// <param name="RequestedDate">MPLINE.IBDWDT as YYYYMMDD. Shown, but never used as the ETA.</param>
public sealed record LivePoLine(PoLineRef Ref, string StatusLow, string StatusHigh, int ConfirmedDate, int RequestedDate)
{
    /// <summary>The ETA under the agreed rules: the confirmed date, empty until there is one.</summary>
    public DateOnly? Eta(IOkNgPolicy policy) => policy.EtaFor(StatusLow, ConfirmedDate);
}
