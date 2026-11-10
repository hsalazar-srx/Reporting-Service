using System.Globalization;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

public enum OkNg
{
    Ok,
    Ng,
}

/// <summary>
/// How a line's ETA and OK/NG are worked out. An interface so a division can have its own policy
/// later (JB, division L) by registering another implementation.
/// </summary>
public interface IOkNgPolicy
{
    /// <summary>The ETA of a PO line as the rules see it, or null when it is to be shown empty.</summary>
    DateOnly? EtaFor(string? poLineStatus, int confirmedDate);

    OkNg Evaluate(string? category, DateOnly? eta, DateOnly? moStart);

    /// <summary>
    /// Whether a PO line is at a status where the supplier has not yet confirmed a date: the statuses that carry no
    /// ETA (20). The same list as <see cref="EtaFor"/>, so "no ETA yet" and "awaiting confirmation" cannot drift.
    /// </summary>
    bool IsAwaitingConfirmation(string? poLineStatus);
}

/// <summary>
/// Kar Mei's rule, recorded by purchasing on 2026-11-05 from her formula
/// <c>=IF(OR(Z="Received", AND(X&lt;&gt;0, X&lt;=A)), "OK", "NG")</c>
/// (A = MO Start Date, X = ETA, Z = the line's Category).
///
/// OK when the category is the OK category ("Received"), or the ETA is set and on or before the MO
/// start date. No ETA means NG. Computed on every read, never stored.
///
/// The ETA is the PO line's confirmed delivery date, <c>MPLINE.IBCODT</c> (PPS250 "Confrmd dely dt",
/// verified 2026-11-05). It is empty at the configured statuses (20), when MOVEX holds 0 or an
/// invalid date, and when the line has no PO.
///
/// Assumption, not yet checked: no status other than 20 needs special handling. The legacy MSP uses
/// the confirmed date for status 35 and above and the requested date for status 20 only
/// (<c>dbmovex.php:1211-1251</c>); statuses in between are not covered by purchasing's answer.
/// </summary>
public sealed class OkNgPolicy(SupplyChainRules rules) : IOkNgPolicy
{
    private readonly string _okCategory = rules.Validated().OkCategory.Trim();
    private readonly HashSet<string> _noEtaStatuses =
        rules.NoEtaStatuses.Select(s => s.Trim()).ToHashSet(StringComparer.Ordinal);

    public bool IsAwaitingConfirmation(string? poLineStatus) =>
        !string.IsNullOrWhiteSpace(poLineStatus) && _noEtaStatuses.Contains(poLineStatus.Trim());

    public DateOnly? EtaFor(string? poLineStatus, int confirmedDate)
    {
        if (string.IsNullOrWhiteSpace(poLineStatus)) return null;
        if (IsAwaitingConfirmation(poLineStatus)) return null;
        if (confirmedDate <= 0) return null;

        return DateOnly.TryParseExact(
            confirmedDate.ToString("D8", CultureInfo.InvariantCulture), "yyyyMMdd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }

    public OkNg Evaluate(string? category, DateOnly? eta, DateOnly? moStart)
    {
        if (string.Equals(category?.Trim(), _okCategory, StringComparison.OrdinalIgnoreCase))
            return OkNg.Ok;

        // A missing MO start leaves nothing to compare the ETA with.
        return eta is not null && moStart is not null && eta <= moStart ? OkNg.Ok : OkNg.Ng;
    }
}
