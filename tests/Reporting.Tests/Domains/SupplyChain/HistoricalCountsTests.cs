using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The Dashboard figures worked out from one past day's MSP file, for the days before the daily figures were kept.
/// They must be the numbers the cards would have shown that day, so the same card definitions are used, and the
/// figures that cannot be known from the file (NG and Not updated need MOVEX and the edit history) are left out
/// rather than guessed.
/// </summary>
public sealed class HistoricalCountsTests : IDisposable
{
    private static readonly DateOnly MoStart = new(2026, 11, 30);
    private static readonly IOkNgPolicy Policy = new OkNgPolicy(OkNgPolicyTests.Rules());

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-historical-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private static MspOutputLine Component(
        string item, string? buyer = "BUYER1", string? buyStatus = "OK", string? status = "35",
        DateOnly? planned = null, DateOnly? moStart = null, string? poLine = null) => new()
    {
        RowNumber = 3, IsMoHeader = false, MoOrder = "9118010", Occurrence = 1, Item = item, Buyer = buyer,
        BuyStatus = buyStatus, Status = status, PlannedDate = planned, MoStartDate = moStart ?? MoStart, PoLine = poLine,
        Order = poLine?.Split('.')[0],
    };

    private static MspOutputLine NoPo(string item, string? buyer = "BUYER1", DateOnly? planned = null) =>
        Component(item, buyer, Cards.NoPoBuyStatus, status: null, planned: planned);

    private static MspOutputLine Header(string buyer = "BUYER1") => new()
    {
        RowNumber = 2, IsMoHeader = true, MoOrder = "9118010", Occurrence = 0, Item = "FG-9118010", Buyer = buyer,
        MoStartDate = MoStart, PlannedDate = MoStart.AddDays(10),
    };

    private static int Figure(IEnumerable<DailyCountRow> rows, string buyer, string kind, string bucket) =>
        rows.Single(r => r.Buyer == buyer && r.Kind == kind && r.Bucket == bucket).Count;

    private static int Open(IEnumerable<DailyCountRow> rows, string buyer) =>
        Figure(rows, buyer, DailyCountRow.OpenKind, DailyCountRow.OpenBucket);

    private static int CardFigure(IEnumerable<DailyCountRow> rows, string buyer, Card card) =>
        Figure(rows, buyer, DailyCountRow.CardKind, card.ToString());

    // ---- what is counted ----------------------------------------------------------------------

    [Fact]
    public void OpenLines_AreTheComponentRows_NotTheMoHeaders()
    {
        var rows = HistoricalCounts.FromLines([Header(), Component("A"), Component("B")], Policy);

        Open(rows, "BUYER1").Should().Be(2);
    }

    [Fact]
    public void NoPo_IsALineMspSaysHasNoPurchaseOrder_AnyCase()
    {
        var rows = HistoricalCounts.FromLines(
        [
            NoPo("A"), Component("B", buyStatus: "  NO PURCHASE ORDER "), Component("C", buyStatus: "Late Order"),
            Component("D", buyStatus: null),
        ], Policy);

        CardFigure(rows, "BUYER1", Card.NoPo).Should().Be(2);
    }

    [Fact]
    public void OverdueToOrder_IsANoPoLineThatWouldArriveAfterItsMoStarts()
    {
        var rows = HistoricalCounts.FromLines(
        [
            NoPo("late", planned: MoStart.AddDays(1)),
            NoPo("on-the-day", planned: MoStart),
            NoPo("early", planned: MoStart.AddDays(-5)),
            NoPo("no-planned-date", planned: null),
            Component("has-po-but-late", planned: MoStart.AddDays(20)),
        ], Policy);

        CardFigure(rows, "BUYER1", Card.OverdueToOrder).Should().Be(1);
    }

    [Fact]
    public void AwaitingConfirmation_IsAPoLineAtTheNoEtaStatus()
    {
        var rows = HistoricalCounts.FromLines(
        [
            Component("unconfirmed", status: "20", poLine: "5308891.1.0"),
            Component("confirmed", status: "35", poLine: "5308892.1.0"),
            Component("blank-status", status: null),
            NoPo("no-po"),
        ], Policy);

        CardFigure(rows, "BUYER1", Card.AwaitingConfirmation).Should().Be(1);
    }

    [Fact]
    public void ACardWithNoLinesIsZero_NotMissing()
    {
        var rows = HistoricalCounts.FromLines([Component("A")], Policy);

        CardFigure(rows, "BUYER1", Card.NoPo).Should().Be(0);
        CardFigure(rows, "BUYER1", Card.OverdueToOrder).Should().Be(0);
        CardFigure(rows, "BUYER1", Card.AwaitingConfirmation).Should().Be(0);
    }

    // ---- what is not guessed ------------------------------------------------------------------

    [Fact]
    public void NgAndNotUpdated_AreLeftOut_BecauseTheFileCannotSayWhatTheyWere()
    {
        var rows = HistoricalCounts.FromLines([NoPo("A"), Component("B", status: "20")], Policy);

        rows.Where(r => r.Kind == DailyCountRow.CardKind).Select(r => r.Bucket).Should()
            .BeEquivalentTo(["NoPo", "OverdueToOrder", "AwaitingConfirmation"]);
    }

    // ---- buyers -------------------------------------------------------------------------------

    [Fact]
    public void OneBuyerIsOneRow_WhateverTheCaseOrPadding_AndNoBuyerIsItsOwnRow()
    {
        var rows = HistoricalCounts.FromLines(
        [
            Component("A", buyer: "buyer1"), Component("B", buyer: " BUYER1 "), Component("C", buyer: null),
            Component("D", buyer: "  "),
        ], Policy);

        rows.Select(r => r.Buyer).Distinct().Should().BeEquivalentTo(["BUYER1", WorkbenchSummaryService.BuyerOf(null)]);
        Open(rows, "BUYER1").Should().Be(2);
        Open(rows, WorkbenchSummaryService.BuyerOf(null)).Should().Be(2);
    }

    [Fact]
    public void AFileWithNoComponentRows_GivesNoFigures()
    {
        HistoricalCounts.FromLines([Header()], Policy).Should().BeEmpty();
        HistoricalCounts.FromLines([], Policy).Should().BeEmpty();
    }

    // ---- the same numbers the cards show ------------------------------------------------------

    /// <summary>
    /// The live summary and the history are two routes to one number, so they are checked against each other on
    /// the same lines: what the file says about each PO line is what MOVEX would hold on that morning.
    /// </summary>
    [Fact]
    public async Task ForTheSameLines_TheFiguresAreTheOnesTheLiveSummaryGives()
    {
        MspOutputLine[] lines =
        [
            Header("BUYER2"),
            NoPo("late-no-po", "BUYER1", MoStart.AddDays(30)),
            NoPo("early-no-po", "BUYER1", MoStart.AddDays(-3)),
            Component("awaiting", "BUYER2", status: "20", poLine: "5308891.1.0"),
            Component("confirmed", "BUYER2", status: "35", poLine: "5308892.1.0"),
            Component("lower-case-buyer", "buyer2", status: "35", poLine: "5308893.1.0"),
            Component("nobody", null, status: "20", poLine: "5308894.1.0"),
        ];
        var store = new WorkbenchStore(_path);
        store.EnsureSchema();
        store.SeedCategories([("Received", null)]);
        var day = new DateOnly(2026, 11, 10);
        store.ApplySnapshot("D", "MSP-20261110.xlsx", day.ToDateTime(new TimeOnly(5, 50)), day,
            lines.Select((l, i) => l with { RowNumber = 3 + i, Occurrence = 1, Item = l.Item + i, MoOrder = l.IsMoHeader ? l.MoOrder : $"MO{i}" }).ToList(),
            DateTime.UtcNow, DateTime.UtcNow);

        var live = new FakeMovex();
        foreach (var line in lines.Where(l => l.PoLine is not null))
            live.Holds(line.PoLine!, line.Status!);
        var summary = new WorkbenchSummaryService(new WorkbenchRowsService(store, live, Policy, "100",
            NullLogger<WorkbenchRowsService>.Instance));

        var expected = (await summary.GetAsync(new SupplyChainCaller("system", SupplyChainRole.Manager, []), "D", refresh: true)).Backlog;
        var history = HistoricalCounts.FromLines(lines, Policy);

        expected.Should().NotBeEmpty();
        foreach (var buyer in expected)
        {
            Open(history, buyer.Buyer).Should().Be(buyer.OpenLines, buyer.Buyer);
            CardFigure(history, buyer.Buyer, Card.NoPo).Should().Be(buyer.NoPo, buyer.Buyer);
            CardFigure(history, buyer.Buyer, Card.OverdueToOrder).Should().Be(buyer.OverdueToOrder, buyer.Buyer);
            CardFigure(history, buyer.Buyer, Card.AwaitingConfirmation).Should().Be(buyer.AwaitingConfirmation!.Value, buyer.Buyer);
        }
        history.Select(r => r.Buyer).Distinct().Should().BeEquivalentTo(expected.Select(b => b.Buyer));
    }

    private sealed class FakeMovex : ILivePoLineSource
    {
        private readonly Dictionary<PoLineRef, LivePoLine> _data = new();

        public Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(
            string? company, IReadOnlyCollection<PoLineRef> requested, bool refresh = false, CancellationToken cancellationToken = default)
        {
            IReadOnlyDictionary<PoLineRef, LivePoLine> found = requested.Where(_data.ContainsKey).Distinct().ToDictionary(r => r, r => _data[r]);
            return Task.FromResult(found);
        }

        public void Holds(string poLine, string status)
        {
            PoLineRef.TryParse(poLine, out var reference).Should().BeTrue();
            _data[reference] = new LivePoLine(reference, status, status, status == "20" ? 0 : 20261127, 20261103);
        }
    }
}
