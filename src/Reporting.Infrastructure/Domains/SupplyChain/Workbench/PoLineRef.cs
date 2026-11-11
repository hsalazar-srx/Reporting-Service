using System.Text.RegularExpressions;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// A purchase order line as MSP writes it: <c>PO.line.subline</c>, e.g. <c>5305842.1.0</c>.
///
/// All three parts matter. About 2.4% of open PO lines have several sub-lines, each with its own confirmed
/// date (checked on MPLINE, 2026-11-09: PO 5308890 line 1 has three, confirmed 27 Nov, 7 Dec and 21 Dec), so
/// looking up PO and line alone could show the wrong sub-line's date. A value that is not exactly this form is
/// treated as "no PO line", never guessed: a missing sub-line is not assumed to be 0.
/// </summary>
public readonly partial record struct PoLineRef(string Po, int Line, int Sub)
{
    // MPLINE.IBPUNO is CHAR(7); IBPNLI and IBPNLS are DECIMAL(3). A PO is capitals and digits: most are 7 digits,
    // but open lines also carry letter-prefixed POs (B, D, H, J, K, P, T; MPLINE, 2026-11-10). Lower case is not
    // MOVEX's form and is refused rather than changed.
    [GeneratedRegex("^[A-Z0-9]{1,7}$")]
    private static partial Regex PoPattern();

    [GeneratedRegex("^[0-9]{1,3}$")]
    private static partial Regex PartPattern();

    public static bool TryParse(string? text, out PoLineRef reference)
    {
        reference = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var parts = text.Trim().Split('.');
        if (parts.Length != 3 || !PoPattern().IsMatch(parts[0]) ||
            !PartPattern().IsMatch(parts[1]) || !PartPattern().IsMatch(parts[2]))
            return false;

        reference = new PoLineRef(parts[0], int.Parse(parts[1]), int.Parse(parts[2]));
        return true;
    }

    /// <summary>The MSP form, e.g. <c>5305842.1.0</c>.</summary>
    public override string ToString() => $"{Po}.{Line}.{Sub}";
}
