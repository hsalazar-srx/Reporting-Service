using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The SQL behind the two live row types. Running it needs DB2; the logic was checked read-only against MOVEX:
/// planned buys and their customer tracing on 2026-11-18 (MSP/context/DBSRV-discovery/07 and 12), open PO actions
/// line for line against the DBSRV view on 2026-11-19 (14). These tests pin the clauses that carry that logic, and
/// that every value is a bound parameter in placeholder order.
/// </summary>
public sealed class WorkbenchLiveQueriesTests
{
    private static readonly DateOnly Cutoff = new(2028, 11, 19);

    private static void ParametersMatchPlaceholders(Db2Query query) =>
        query.Sql.Count(c => c == '?').Should().Be(query.Parameters.Count);

    // ---- planned buys ---------------------------------------------------------------------------

    [Fact]
    public void Buys_AreStargilesPpwFilters_ForOneDivision_UpToTheCutoff()
    {
        var query = PlannedBuyQueries.Buys("MVXCDTA", "COMCDTA100", 100, "D", Cutoff);

        query.Sql.Should().Contain("FROM MVXCDTA.MPOPLP P");
        query.Sql.Should().Contain("P.POPSTS >= '00' AND P.POPSTS <= '60'");
        query.Sql.Should().Contain("P.POACTP <= 'B7'");
        query.Sql.Should().Contain("C.CFDIVI = ?");
        query.Sql.Should().Contain("P.PORELD < ?");
        query.Sql.Should().Contain("COMCDTA100.ZPOPEXTN");
        query.Parameters.Should().Equal(100, "D", 20281119);
        ParametersMatchPlaceholders(query);
    }

    [Fact]
    public void Buys_JoinMrpsAlternateDate_AsStargileDoes()
    {
        var sql = PlannedBuyQueries.Buys("MVXCDTA", "COMCDTA100", 100, "D", Cutoff).Sql;

        sql.Should().Contain("O.MOORCA = '250'");
        sql.Should().Contain("TRIM(O.MORIDN) = TRIM(CHAR(P.POPLPN))");
        sql.Should().Contain("O.MORIDL = P.POPLPS");
    }

    [Fact]
    public void Demand_NamesTheMosCustomer_AsMspDoes_WithoutMspsDateRange()
    {
        var query = PlannedBuyQueries.Demand("MVXCDTA", 100, "D", Cutoff);

        query.Sql.Should().Contain("H.VHWHST <= '60' AND H.VHWHHS <= '70'");          // MSPMailer.php:67
        query.Sql.Should().Contain("W.VMWMST < '99'");                                // dbmovex.php:485
        query.Sql.Should().Contain("CO.OAORNO = H.VHRORN");                           // customer order
        query.Sql.Should().Contain("PH.VHMFNO = H.VHRORN");                           // or a parent MO
        query.Sql.Should().Contain("CASE WHEN TRIM(H.VHRORN) = '' THEN M.MMITGR END"); // else the item group
        query.Sql.Should().Contain("G.CTSTCO = 'ITGR'");
        query.Sql.Should().NotContain("VHSTDT");                                      // no MO start-date limit
        query.Parameters.Should().Equal(100, "D", 20281119, 100, "D");
        ParametersMatchPlaceholders(query);
    }

    // ---- open PO actions ------------------------------------------------------------------------

    [Fact]
    public void OpenPoActions_SelectTheSupplierReportsOpenLines()
    {
        var query = PoActionQueries.Open("MVXCDTA", 100, "D");

        // The report's range is 20-74; 15 is added so a released PO not yet sent is not invisible (2026-12-03).
        query.Sql.Should().Contain("L.IBPUSL >= '15' AND L.IBPUSL <= '74'");
        query.Sql.Should().Contain("L.IBORQA - L.IBRVQA > 0");
        query.Sql.Should().Contain("H.IAFACI <> 'P'");
        query.Sql.Should().Contain("H.IAORTY NOT IN ('040', 'H40')");
        query.Sql.Should().Contain("C.CFDIVI = ?");
        query.Parameters.Should().Equal(100, "D");
        ParametersMatchPlaceholders(query);
    }

    [Fact]
    public void OpenPoActions_ALineNotYetSent_GetsNoActionOfTheReport()
    {
        // Status 15 (released, not printed or sent) has no rule in the report: without this branch it would be
        // "Please confirm order", asking the supplier to confirm a PO they have not received.
        var sql = PoActionQueries.Open("MVXCDTA", 100, "D").Sql;

        var notSent = System.Text.RegularExpressions.Regex.Match(sql, $@"WHEN IBPUSL < '20'\s+THEN '{PoActionCode.NotSent}'");
        notSent.Success.Should().BeTrue();
        notSent.Index.Should().BeLessThan(sql.IndexOf($"'{PoActionCode.Cancel}'", StringComparison.Ordinal));
    }

    [Fact]
    public void OpenPoActions_ReturnTheSupplierName_ThenThePoEntryDateAndTime_LastSoNoOtherColumnMoves()
    {
        var sql = PoActionQueries.Open("MVXCDTA", 100, "D").Sql;

        sql.Should().Contain("S.IDSUNM AS SUNM");
        sql.Should().Contain("H.IARGDT").And.Contain("H.IARGTM");   // MPHEAD entry date and time (vault MPHEAD note)
        sql.TrimEnd().Should().MatchRegex(@"TRIM\(SUNM\),\s+COALESCE\(RGDT, 0\), COALESCE\(RGTM, 0\)\s+FROM WD$");
    }

    [Fact]
    public void OpenPoActions_FindTheMrpEntry_ByLineTimesAThousandPlusSubline()
    {
        var sql = PoActionQueries.Open("MVXCDTA", 100, "D").Sql;

        sql.Should().Contain("P.MOORCA = '251'");
        sql.Should().Contain("P.MORIDL = L.IBPNLI * 1000 + L.IBPNLS");
    }

    [Fact]
    public void OpenPoActions_CountReceivingDaysFromCdddayNotCdgday_BothEndsIncluded()
    {
        var sql = PoActionQueries.Open("MVXCDTA", 100, "D").Sql;

        sql.Should().Contain("SUM(K.CDDDAY)").And.NotContain("CDGDAY");
        sql.Should().Contain("K.CDDIVI = X.IAFACI");
        sql.Should().Contain("BETWEEN");
    }

    [Fact]
    public void OpenPoActions_ReturnTheFixedCodes_BranchByBranchInTheReportsOrder()
    {
        var sql = PoActionQueries.Open("MVXCDTA", 100, "D").Sql;

        // The view's CASE (06-find-email-recipient.rpt.txt:28-41), first match wins; its two GETDATE() branches
        // can never fire and are left out. Ahead of them, outside the report: status 15, not yet sent (2026-12-03).
        var branches = System.Text.RegularExpressions.Regex.Matches(sql, @"THEN '([A-Z_]+)'")
            .Select(m => m.Groups[1].Value).Where(PoActionCode.IsKnown).ToList();
        branches.Should().Equal(
            PoActionCode.NotSent,
            PoActionCode.Cancel, PoActionCode.Confirm, PoActionCode.NoAction, PoActionCode.Defer,
            PoActionCode.BringForward, PoActionCode.NoAction);
        sql.Should().Contain($"ELSE '{PoActionCode.NoteNoAction}'");
        sql.Should().Contain("WORKDAYS > 4 AND CODT < ALT");
        sql.Should().Contain("WORKDAYS > 0 AND CODT > ALT");
    }

    // ---- shared guards --------------------------------------------------------------------------

    [Theory]
    [InlineData("MVXCDTA; DROP TABLE X")]
    [InlineData("MVX CDTA")]
    [InlineData("")]
    public void ASchemaThatIsNotAPlainIdentifier_IsRefused(string schema)
    {
        var buys = () => PlannedBuyQueries.Buys(schema, "COMCDTA100", 100, "D", Cutoff);
        var extension = () => PlannedBuyQueries.Buys("MVXCDTA", schema, 100, "D", Cutoff);
        var demand = () => PlannedBuyQueries.Demand(schema, 100, "D", Cutoff);
        var actions = () => PoActionQueries.Open(schema, 100, "D");

        buys.Should().Throw<ArgumentException>();
        extension.Should().Throw<ArgumentException>();
        demand.Should().Throw<ArgumentException>();
        actions.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ExtensionSchema_IsStargilesCompanyLibrary()
    {
        PlannedBuyQueries.ExtensionSchemaFor("100").Should().Be("COMCDTA100");
        PlannedBuyQueries.ExtensionSchemaFor("300").Should().Be("COMCDTA300");
    }

    [Theory]
    [InlineData(20261119, 2026, 11, 19)]
    [InlineData(0, null, null, null)]
    [InlineData(20261340, null, null, null)]
    public void Day_ReadsYyyymmdd_AndZeroOrNonsenseAsNoDate(int value, int? year, int? month, int? day)
    {
        Db2Values.Day(value).Should().Be(year is null ? null : new DateOnly(year.Value, month!.Value, day!.Value));
    }
}
