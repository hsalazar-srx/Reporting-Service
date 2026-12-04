using System.Globalization;
using System.Text.RegularExpressions;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>SQL text and its positional parameters, in placeholder order.</summary>
public sealed record Db2Query(string Sql, IReadOnlyList<object> Parameters);

/// <summary>Conversions shared by the live DB2 reads.</summary>
public static partial class Db2Values
{
    [GeneratedRegex("^[A-Za-z0-9_]+$")]
    private static partial Regex SafeIdentifier();

    /// <summary>A YYYYMMDD number as a date; 0 or anything that is not a date is null.</summary>
    public static DateOnly? Day(long yyyymmdd) =>
        yyyymmdd > 0 && DateOnly.TryParseExact(yyyymmdd.ToString("D8", CultureInfo.InvariantCulture), "yyyyMMdd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    /// <summary>A date as MOVEX stores it, YYYYMMDD.</summary>
    public static int Number(DateOnly day) => day.Year * 10000 + day.Month * 100 + day.Day;

    /// <summary>A schema name goes into the SQL text, so only a plain identifier is accepted.</summary>
    public static string Schema(string schema, string parameterName = "schema") =>
        !string.IsNullOrEmpty(schema) && SafeIdentifier().IsMatch(schema)
            ? schema
            : throw new ArgumentException($"DB2 schema '{schema}' is not a plain identifier.", parameterName);
}

/// <summary>
/// The planned-buy reads. Both are read-only.
///  - <see cref="Buys"/>: Stargile's PPW query (<c>MSP/context/DBSRV-discovery/07-ppw-all-buyers.sql</c>, validated against
///    Kar Mei's export 2026-10-27) for one division, without its buyer list (the Workbench scopes by role), and with
///    the release date as a bound cutoff instead of CURRENT DATE + 14 DAYS.
///  - <see cref="Demand"/>: the open MOs that use those items, with the customer MSP would name
///    (<c>12-ppw-long-window-checks.sql</c> query 3, run 2026-11-18). Which customers get the long window is decided
///    in C# (<see cref="PlannedBuyRules"/>), so the customer list never reaches the SQL.
/// </summary>
public static class PlannedBuyQueries
{
    /// <summary>Stargile's own tables (ZPOPEXTN) live in COMCDTA plus the company (verified 2026-10-21: COMCDTA100).</summary>
    public static string ExtensionSchemaFor(string company) => "COMCDTA" + company.Trim();

    /// <summary>Same filters for both reads, so the demand is read for exactly the buys returned.</summary>
    private const string BuyFilter = """
        P.POCONO = ?
          AND C.CFDIVI = ?
          AND P.POPSTS >= '00' AND P.POPSTS <= '60'
          AND P.POACTP <= 'B7'
          AND P.PORELD < ?
        """;

    /// <summary>The planned buys of a division due for release before <paramref name="releaseBefore"/>.</summary>
    public static Db2Query Buys(string schema, string extensionSchema, int company, string division, DateOnly releaseBefore)
    {
        var s = Db2Values.Schema(schema);
        var x = Db2Values.Schema(extensionSchema, nameof(extensionSchema));
        var sql = $"""
            SELECT TRIM(P.POFACI), TRIM(P.POWHLO), TRIM(P.POITNO), P.POPLPN, P.POPLPS, P.POPLP2,
                   TRIM(P.POACTP), P.PORPLQ, P.POPLDT, P.PORELD, P.POPPQT, TRIM(P.POPSTS), TRIM(P.POMSG1),
                   TRIM(P.POSUNO), TRIM(S.IDSUNM), TRIM(P.POOURR), TRIM(P.POCUCD), TRIM(P.POPITD), P.POPUPR,
                   TRIM(P.POGRMT), COALESCE(O.MONNDT, 0), F.M9UCOS, TRIM(M.MMETRF), TRIM(E.PEZMANPN), TRIM(E.PETX30),
                   TRIM(C.CFDIVI), TRIM(P.POBUYE)
              FROM {s}.MPOPLP P
             INNER JOIN {s}.MITFAC F ON F.M9CONO = P.POCONO AND F.M9FACI = P.POFACI AND F.M9ITNO = P.POITNO
             INNER JOIN {s}.MITMAS M ON M.MMCONO = P.POCONO AND M.MMITNO = P.POITNO
             INNER JOIN {s}.CFACIL C ON C.CFCONO = P.POCONO AND C.CFFACI = P.POFACI
              LEFT JOIN {s}.CIDMAS S ON S.IDCONO = P.POCONO AND S.IDSUNO = P.POSUNO
              LEFT JOIN {s}.MITPLO O ON O.MOCONO = P.POCONO AND O.MOWHLO = P.POWHLO AND O.MOITNO = P.POITNO
                                    AND O.MOORCA = '250'
                                    AND TRIM(O.MORIDN) = TRIM(CHAR(P.POPLPN))
                                    AND O.MORIDL = P.POPLPS
                                    AND O.MORIDI = 0
              LEFT JOIN {x}.ZPOPEXTN E ON E.PECONO = P.POCONO AND E.PEPLPN = P.POPLPN
                                     AND E.PEPLPS = P.POPLPS AND E.PEPLP2 = P.POPLP2
             WHERE {BuyFilter}
            """;
        return new Db2Query(sql, [company, division, Db2Values.Number(releaseBefore)]);
    }

    /// <summary>
    /// For each warehouse + item among those buys: the customers of the open MOs that use it, as MSP names them —
    /// the customer order's customer (following a parent MO one level), else the item group of the MO's product,
    /// with the text MSP prints. One row per distinct combination.
    /// </summary>
    public static Db2Query Demand(string schema, int company, string division, DateOnly releaseBefore)
    {
        var s = Db2Values.Schema(schema);
        var sql = $"""
            WITH BUYS AS (
                SELECT DISTINCT P.POWHLO, P.POITNO
                  FROM {s}.MPOPLP P
                 INNER JOIN {s}.CFACIL C ON C.CFCONO = P.POCONO AND C.CFFACI = P.POFACI
                 WHERE {BuyFilter}
            ),
            MO AS (
                SELECT H.VHCONO, H.VHFACI, H.VHPRNO, H.VHMFNO, H.VHWHLO,
                       COALESCE(CO.OACUNO, CO2.OACUNO) AS CUNO,
                       CASE WHEN TRIM(H.VHRORN) = '' THEN M.MMITGR END AS ITGR
                  FROM {s}.MWOHED H
                 INNER JOIN {s}.MITMAS M ON M.MMCONO = H.VHCONO AND M.MMITNO = H.VHITNO
                  LEFT JOIN {s}.OOHEAD CO ON CO.OACONO = H.VHCONO AND CO.OAORNO = H.VHRORN AND TRIM(H.VHRORN) <> ''
                  LEFT JOIN {s}.MWOHED PH ON PH.VHCONO = H.VHCONO AND PH.VHMFNO = H.VHRORN
                                         AND CO.OAORNO IS NULL AND TRIM(H.VHRORN) <> ''
                  LEFT JOIN {s}.OOHEAD CO2 ON CO2.OACONO = PH.VHCONO AND CO2.OAORNO = PH.VHRORN
                 WHERE H.VHCONO = ?
                   AND H.VHDIVI = ?
                   AND H.VHWHST <= '60' AND H.VHWHHS <= '70'
            )
            SELECT DISTINCT TRIM(MO.VHWHLO), TRIM(W.VMMTNO), TRIM(MO.CUNO), TRIM(MO.ITGR),
                   TRIM(COALESCE(K.OKCUNM, G.CTTX40))
              FROM MO
             INNER JOIN {s}.MWOMAT W ON W.VMCONO = MO.VHCONO AND W.VMFACI = MO.VHFACI
                                    AND W.VMPRNO = MO.VHPRNO AND W.VMMFNO = MO.VHMFNO AND W.VMWMST < '99'
             INNER JOIN BUYS B ON B.POWHLO = MO.VHWHLO AND B.POITNO = W.VMMTNO
              LEFT JOIN {s}.OCUSMA K ON K.OKCONO = MO.VHCONO AND K.OKCUNO = MO.CUNO
              LEFT JOIN {s}.CSYTAB G ON G.CTCONO = MO.VHCONO AND G.CTSTCO = 'ITGR' AND G.CTSTKY = MO.ITGR
            """;
        return new Db2Query(sql,
            [company, division, Db2Values.Number(releaseBefore), company, division]);
    }
}

/// <summary>
/// The open PO actions: a port of the DBSRV view behind the weekly supplier action report
/// (<c>dbo.EmailSuppliersDatasource</c>, <c>06-find-email-recipient.rpt.txt:16-74</c>) and its <c>dbo.WorkingDays</c>,
/// matched on all 5,518 PO lines on 2026-11-19 (<c>14-opo-action-port.sql</c> query 2). Differences kept on purpose:
/// MRP category 251 in the join, no supplier e-mail filter, a division filter, a fixed code per rule
/// (<see cref="PoActionCode"/>) instead of the report's words, and the supplier's name as an extra last column. The view's two GETDATE() branches can never fire
/// (a date at midnight against the current time) and are left out with the same result.
///
/// Added 2026-12-03, outside the report: status 15 lines (released, not yet sent), with their own code
/// <see cref="PoActionCode.NotSent"/> ahead of every rule, so a released PO is not invisible until B2B sends it; and
/// the PO's entry date and time (<c>MPHEAD.IARGDT</c>, <c>IARGTM</c>, vault MPHEAD note) after the supplier's name, to
/// find POs raised since the MSP file. Lines at 20-74 get the same action as before.
/// </summary>
public static class PoActionQueries
{
    public static Db2Query Open(string schema, int company, string division)
    {
        var s = Db2Values.Schema(schema);
        var sql = $"""
            WITH LINES AS (
                SELECT L.IBCONO, L.IBPUNO, L.IBPNLI, L.IBPNLS, L.IBWHLO, L.IBITNO, L.IBPITD, L.IBORQA, L.IBRVQA, L.IBPUSL,
                       NULLIF(L.IBDWDT, 0) AS DWDT, NULLIF(L.IBCODT, 0) AS CODT, NULLIF(L.IBPDDT, 0) AS PDDT,
                       H.IAFACI, H.IASUNO, NULLIF(H.IALEDT, 0) AS LEDT, B.MBBUYE, S.IDSUNM AS SUNM,
                       H.IARGDT AS RGDT, H.IARGTM AS RGTM,
                       P.MOACTP AS AM, NULLIF(P.MONNDT, 0) AS ALT
                  FROM {s}.MPLINE L
                 INNER JOIN {s}.MPHEAD H ON H.IACONO = L.IBCONO AND H.IAPUNO = L.IBPUNO
                 INNER JOIN {s}.CFACIL C ON C.CFCONO = H.IACONO AND C.CFFACI = H.IAFACI
                 INNER JOIN {s}.CIDMAS S ON S.IDCONO = H.IACONO AND S.IDSUNO = H.IASUNO
                 INNER JOIN {s}.MITBAL B ON B.MBCONO = L.IBCONO AND B.MBWHLO = L.IBWHLO AND B.MBITNO = L.IBITNO
                  LEFT JOIN {s}.MITPLO P ON P.MOCONO = L.IBCONO AND P.MOWHLO = L.IBWHLO AND P.MOORCA = '251'
                                        AND TRIM(P.MORIDN) = TRIM(L.IBPUNO)
                                        AND P.MORIDL = L.IBPNLI * 1000 + L.IBPNLS
                 WHERE L.IBCONO = ?
                   AND C.CFDIVI = ?
                   AND L.IBPUSL >= '15' AND L.IBPUSL <= '74'
                   AND L.IBORQA - L.IBRVQA > 0
                   AND H.IAFACI <> 'P'
                   AND H.IAORTY NOT IN ('040', 'H40')
            ),
            WD AS (
                SELECT X.*,
                       (SELECT SUM(K.CDDDAY) FROM {s}.CSYCAL K
                         WHERE K.CDCONO = X.IBCONO AND K.CDDIVI = X.IAFACI
                           AND K.CDYMD8 BETWEEN CASE WHEN X.ALT < X.CODT THEN X.ALT ELSE X.CODT END
                                            AND CASE WHEN X.ALT < X.CODT THEN X.CODT ELSE X.ALT END) AS WORKDAYS
                  FROM LINES X
            )
            SELECT TRIM(IBPUNO), IBPNLI, IBPNLS, TRIM(IBWHLO), TRIM(IBITNO), TRIM(IBPITD), IBORQA, IBRVQA, TRIM(IBPUSL),
                   COALESCE(LEDT, 0), COALESCE(DWDT, 0), COALESCE(CODT, 0), COALESCE(ALT, 0),
                   CASE WHEN ALT IS NULL THEN 0 ELSE COALESCE(PDDT, 0) END,
                   TRIM(MBBUYE), TRIM(IASUNO), TRIM(IAFACI), WORKDAYS,
                   CASE WHEN IBPUSL < '20'                                 THEN '{PoActionCode.NotSent}'
                        WHEN AM = 'B7'                                     THEN '{PoActionCode.Cancel}'
                        WHEN CODT IS NULL AND IBPUSL <> '35'               THEN '{PoActionCode.Confirm}'
                        WHEN CODT IS NULL AND IBPUSL = '35'                THEN '{PoActionCode.NoAction}'
                        WHEN WORKDAYS > 4 AND CODT < ALT                   THEN '{PoActionCode.Defer}'
                        WHEN WORKDAYS > 0 AND CODT > ALT                   THEN '{PoActionCode.BringForward}'
                        WHEN ALT IS NULL AND DWDT = CODT AND IBPUSL = '35'  THEN '{PoActionCode.NoAction}'
                        ELSE '{PoActionCode.NoteNoAction}' END,
                   CASE WHEN IBPUSL < '20'                  THEN ''
                        WHEN AM = 'B7'                      THEN 'B7'
                        WHEN CODT IS NULL                   THEN ''
                        WHEN WORKDAYS > 4 AND CODT < DWDT   THEN 'B3'
                        WHEN WORKDAYS > 4 AND CODT > DWDT   THEN 'B1'
                        ELSE '' END,
                   TRIM(COALESCE(AM, '')),
                   TRIM(SUNM),
                   COALESCE(RGDT, 0), COALESCE(RGTM, 0)
              FROM WD
            """;
        return new Db2Query(sql, [company, division]);
    }
}
