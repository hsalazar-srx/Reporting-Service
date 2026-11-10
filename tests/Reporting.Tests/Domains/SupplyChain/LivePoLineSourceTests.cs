using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The live MPLINE read: SQL shape and parameter order, batching, and keeping only the requested
/// PO.line.sub rows. Executing the query needs DB2; it was checked read-only on 2026-11-09.
/// </summary>
public sealed class LivePoLineSourceTests
{
    private static PoLineRef Ref(string po, int line = 1, int sub = 0) => new(po, line, sub);

    // ---- query ----------------------------------------------------------------------------

    [Fact]
    public void BuildQuery_SelectsTheColumnsTheRulesNeed_FromTheCompanysSchema()
    {
        var query = LivePoLineSource.BuildQuery("MVXCDTA", 100, ["5308787", "5308890"]);

        query.Sql.Should().Contain("FROM MVXCDTA.MPLINE");
        query.Sql.Should().Contain("IBCONO = ?").And.Contain("IBPUNO IN (?, ?)");
        foreach (var column in new[] { "IBPUNO", "IBPNLI", "IBPNLS", "IBPUSL", "IBPUST", "IBCODT", "IBDWDT" })
            query.Sql.Should().Contain(column);
    }

    [Fact]
    public void BuildQuery_ParametersAreCompanyThenEachPo_InPlaceholderOrder()
    {
        var query = LivePoLineSource.BuildQuery("MVXCDTA", 100, ["5308787", "5308890"]);

        query.Parameters.Should().Equal(100, "5308787", "5308890");
        query.Sql.Count(c => c == '?').Should().Be(query.Parameters.Count);
    }

    // MOVEX stores a PO shorter than 7 characters right-justified in IBPUNO CHAR(7): " J11305", not "J11305 "
    // (checked read-only on MPLINE, 2026-11-10). Matching only the trimmed text finds none of them.
    [Fact]
    public void BuildQuery_AShortPo_IsAskedForAsMOVEXStoresIt_AndAsGiven()
    {
        var query = LivePoLineSource.BuildQuery("MVXCDTA", 100, ["J11305"]);

        query.Parameters.Should().BeEquivalentTo(new object[] { 100, " J11305", "J11305" });
        query.Sql.Should().Contain("IBPUNO IN (?, ?)");
        query.Sql.Count(c => c == '?').Should().Be(query.Parameters.Count);
    }

    [Fact]
    public void BuildQuery_AFullLengthPo_IsAskedForOnce()
    {
        var query = LivePoLineSource.BuildQuery("MVXCDTA", 100, ["J123456", "5308787"]);

        query.Parameters.Should().Equal(100, "J123456", "5308787");
    }

    [Fact]
    public void BuildQuery_ShortAndFullPosTogether_AskForEachFormExactlyOnce()
    {
        var query = LivePoLineSource.BuildQuery("MVXCDTA", 100, ["123456", "5308787"]);

        query.Parameters.Skip(1).Should().BeEquivalentTo(new object[] { " 123456", "123456", "5308787" });
        query.Sql.Count(c => c == '?').Should().Be(query.Parameters.Count);
    }

    [Fact]
    public void BuildQuery_NeverPutsValuesIntoTheSql()
    {
        var query = LivePoLineSource.BuildQuery("MVXCDTA", 100, ["5308787"]);

        query.Sql.Should().NotContain("5308787");
    }

    [Fact]
    public void BuildQuery_ASchemaThatIsNotAPlainIdentifier_IsRefused()
    {
        var act = () => LivePoLineSource.BuildQuery("MVXCDTA; DROP TABLE X", 100, ["5308787"]);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void BuildQuery_NoPos_IsRefused()
    {
        var act = () => LivePoLineSource.BuildQuery("MVXCDTA", 100, []);

        act.Should().Throw<ArgumentException>();
    }

    // ---- batching -------------------------------------------------------------------------

    [Fact]
    public void Batches_AreDistinctPos_InGroupsOfTheBatchSize()
    {
        var refs = Enumerable.Range(0, 1200).Select(i => Ref((5300000 + i).ToString()))
            .Concat([Ref("5300000", 2, 0), Ref("5300000", 1, 1)]);   // same PO again: still one PO

        var batches = LivePoLineSource.Batches(refs, batchSize: 500).ToList();

        batches.Select(b => b.Count).Should().Equal(500, 500, 200);
        batches.SelectMany(b => b).Should().OnlyHaveUniqueItems().And.HaveCount(1200);
    }

    [Fact]
    public void Batches_NoRefs_IsEmpty() =>
        LivePoLineSource.Batches([], batchSize: 500).Should().BeEmpty();

    // ---- matching -------------------------------------------------------------------------

    private static LivePoLine Row(string po, int line, int sub, string status, int confirmed, int requested = 20261201) =>
        new(new PoLineRef(po, line, sub), status, status, confirmed, requested);

    [Fact]
    public void Match_KeepsOnlyTheRequestedSubLines()
    {
        // PO 5308890 line 1 has three sub-lines with different confirmed dates; the line asked for is sub 1.
        var rows = new[]
        {
            Row("5308890", 1, 0, "35", 20261127),
            Row("5308890", 1, 1, "35", 20261207),
            Row("5308890", 1, 2, "35", 20261221),
            Row("5308890", 2, 0, "35", 20261105),
        };

        var found = LivePoLineSource.Match([Ref("5308890", 1, 1)], rows);

        found.Should().ContainSingle().Which.Value.ConfirmedDate.Should().Be(20261207);
    }

    [Fact]
    public void Match_ARequestedLineMOVEXDoesNotHold_IsLeftOut()
    {
        var found = LivePoLineSource.Match([Ref("5308787"), Ref("9999999")], [Row("5308787", 1, 0, "75", 20261110)]);

        found.Keys.Should().Equal(Ref("5308787"));
    }

    [Fact]
    public void Match_TheSameRefAskedTwice_IsReturnedOnce()
    {
        var found = LivePoLineSource.Match([Ref("5308787"), Ref("5308787")], [Row("5308787", 1, 0, "75", 20261110)]);

        found.Should().HaveCount(1);
    }

    // ---- the ETA a row gives under the rules ----------------------------------------------

    private static readonly OkNgPolicy Policy = new(OkNgPolicyTests.Rules());

    [Fact]
    public void Eta_IsTheConfirmedDate_ForAConfirmedLine() =>
        Row("5308787", 1, 0, "75", 20261110).Eta(Policy).Should().Be(new DateOnly(2026, 11, 10));

    [Fact]
    public void Eta_IsEmpty_ForALineNobodyHasConfirmed() =>
        Row("5309165", 1, 0, "20", 0, requested: 20261211).Eta(Policy).Should().BeNull();

    [Fact]
    public void Eta_NeverFallsBackToTheRequestedDate() =>
        Row("5309165", 1, 0, "51", 0, requested: 20261211).Eta(Policy).Should().BeNull();
}
