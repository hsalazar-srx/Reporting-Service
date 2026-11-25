namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>What the live MOVEX read said about a row's PO line.</summary>
public enum LiveData
{
    /// <summary>The line has no usable PO line (none, or not in the PO.line.sub form), so there was nothing to look up.</summary>
    None,

    /// <summary>MOVEX holds the PO line; status and dates are as of the read.</summary>
    Found,

    /// <summary>MOVEX was read but holds no such PO line.</summary>
    NotInMovex,

    /// <summary>MOVEX could not be read. Status and ETA are unknown, not empty.</summary>
    Unavailable,
}

/// <summary>A stored MSP line joined with what MOVEX says about its PO now, and its OK/NG.</summary>
/// <param name="Line">The stored line and its entry.</param>
/// <param name="Live">Whether the MOVEX fields below are known.</param>
/// <param name="PoStatus">The PO line's lowest status (MPLINE.IBPUSL); null unless <see cref="LiveData.Found"/>.</param>
/// <param name="Eta">The confirmed delivery date under the agreed rules; null when empty or unknown.</param>
/// <param name="RequestedDate">The PO line's requested date. Shown only; never the ETA.</param>
/// <param name="OkNg">
/// Null only when it cannot be known: MOVEX is unavailable and the line is not in the OK category (a Received
/// line is OK without an ETA). It is never guessed as NG.
/// </param>
/// <param name="PoAction">
/// The weekly supplier action report's action for the row's PO line, when the line is open in MOVEX; null when it
/// is not, when the row has no PO line, or when the actions could not be read.
/// </param>
public sealed record WorkbenchRow(
    WorkbenchLine Line,
    LiveData Live,
    string? PoStatus,
    DateOnly? Eta,
    DateOnly? RequestedDate,
    OkNg? OkNg,
    PoActionRow? PoAction = null);

/// <param name="Rows">The requested page.</param>
/// <param name="Total">Rows matching across all pages (after the OK/NG filter, if one was given).</param>
/// <param name="LiveAvailable">
/// False when MOVEX could not be read. The rows are still the stored ones; with an OK/NG filter there are none,
/// because the filter cannot be applied.
/// </param>
public sealed record RowsResult(IReadOnlyList<WorkbenchRow> Rows, int Total, bool LiveAvailable);

/// <summary>Every line a caller may see, joined with MOVEX. LiveAvailable is false when MOVEX could not be read.</summary>
public sealed record LoadedRows(IReadOnlyList<WorkbenchRow> Rows, bool LiveAvailable);
