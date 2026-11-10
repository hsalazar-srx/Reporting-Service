using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The Dashboard's figures: a count per card and a backlog per buyer, scoped to the caller, from the same card
/// definitions the list uses. Today is fixed at 10 Nov 2026.
/// </summary>
public sealed class WorkbenchSummaryServiceTests : IDisposable
{
    private const string Division = "D";
    private static readonly DateTime Now = new(2026, 11, 10, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 11, 10);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-summary-{Guid.NewGuid():N}.db");
    private readonly WorkbenchStore _store;
    private readonly FakeMovex _movex = new();

    public WorkbenchSummaryServiceTests()
    {
        _store = new WorkbenchStore(_path);
        _store.EnsureSchema();
        _store.SeedCategories([("Expediting", null), ("Received", null)]);

        // BUYER1: ITEM1 has no PO and its order-by day has passed; ITEM2 is confirmed in time and was updated today.
        // BUYER2: ITEM3 awaits the supplier's confirmation; ITEM4 is confirmed after the MO starts; ITEM5 has gone.
        Apply(Today, Line("ITEM1", "BUYER1", null, l => l with { BuyStatus = Cards.NoPoBuyStatus }),
            Line("ITEM2", "BUYER1", "5308890.1.1"), Line("ITEM3", "BUYER2", "5308891.1.0"),
            Line("ITEM4", "BUYER2", "5308892.1.0"), Line("ITEM5", "BUYER2"));
        Apply(Today.AddDays(1), Line("ITEM1", "BUYER1", null, l => l with { BuyStatus = Cards.NoPoBuyStatus }),
            Line("ITEM2", "BUYER1", "5308890.1.1"), Line("ITEM3", "BUYER2", "5308891.1.0"),
            Line("ITEM4", "BUYER2", "5308892.1.0"));   // ITEM5 dropped out of the MSP output

        _movex.Holds("5308890.1.1", status: "35", confirmed: 20261127);   // before the MO starts on 30 Nov
        _movex.Holds("5308891.1.0", status: "20", confirmed: 0);
        _movex.Holds("5308892.1.0", status: "35", confirmed: 20261207);   // after the MO starts

        new LineEntryService(_store, OkNgPolicyTests.Rules(), () => Now)
            .Update(Manager, Division, "9118010|ITEM2|1", new EntryUpdate(Category: "Expediting"))
            .Status.Should().Be(EntryUpdateStatus.Saved);
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private sealed class FakeMovex : ILivePoLineSource
    {
        public Dictionary<PoLineRef, LivePoLine> Data { get; } = new();
        public List<bool> Refreshes { get; } = [];
        public bool Down { get; set; }

        public Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(
            string? company, IReadOnlyCollection<PoLineRef> requested, bool refresh = false,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Refreshes.Add(refresh);
            if (Down) throw new TimeoutException("MOVEX did not answer.");
            IReadOnlyDictionary<PoLineRef, LivePoLine> found = requested
                .Where(Data.ContainsKey).Distinct().ToDictionary(r => r, r => Data[r]);
            return Task.FromResult(found);
        }

        public void Holds(string poLine, string status, int confirmed)
        {
            PoLineRef.TryParse(poLine, out var reference).Should().BeTrue();
            Data[reference] = new LivePoLine(reference, status, status, confirmed, 20261103);
        }
    }

    /// <summary>A clock fixed at a time, with UTC as its local zone so local and UTC times agree.</summary>
    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private WorkbenchSummaryService Summary() => new(new WorkbenchRowsService(
        _store, _movex, new OkNgPolicy(OkNgPolicyTests.Rules()), "100", NullLogger<WorkbenchRowsService>.Instance,
        new FixedClock(Now)));

    private static MspOutputLine Line(string item, string buyer, string? poLine = null, Func<MspOutputLine, MspOutputLine>? change = null)
    {
        var line = WorkbenchStoreTests.Component("9118010", item, poLine) with { Buyer = buyer, PoLine = poLine, LeadTimeDays = 53, BuyStatus = "Open PO" };
        return change is null ? line : change(line);
    }

    private void Apply(DateOnly day, params MspOutputLine[] lines) =>
        _store.ApplySnapshot(Division, $"MSP-{day:yyyyMMdd}.xlsx", day.ToDateTime(new TimeOnly(5, 50)), day, lines,
            day.ToDateTime(new TimeOnly(5, 51)), day.ToDateTime(new TimeOnly(5, 52)));

    private static SupplyChainCaller Manager => new(@"SRXGLOBAL\amanager", SupplyChainRole.Manager, []);
    private static SupplyChainCaller Planner => new(@"SRXGLOBAL\aplanner", SupplyChainRole.Planner, []);
    private static SupplyChainCaller BuyerOf(params string[] codes) => new(@"SRXGLOBAL\abuyer", SupplyChainRole.Buyer, codes);

    // ---- the cards ----------------------------------------------------------------------------

    [Fact]
    public async Task ACardsCount_IsTheNumberOfLinesThatCardShows()
    {
        var result = await Summary().GetAsync(Manager, Division);

        result.OpenLines.Should().Be(4);
        result.Cards[Card.NoPo].Should().Be(1);
        result.Cards[Card.OverdueToOrder].Should().Be(1);
        result.Cards[Card.Ng].Should().Be(3);                  // ITEM1 (no ETA), ITEM3 (awaiting), ITEM4 (late)
        result.Cards[Card.AwaitingConfirmation].Should().Be(1);
        result.Cards[Card.NotUpdated].Should().Be(3);          // all but ITEM2, updated today
        result.Cards[Card.Gone].Should().Be(1);
        result.LiveAvailable.Should().BeTrue();
    }

    [Fact]
    public async Task EveryCardsCount_MatchesTheListWhenThatCardIsChosen()
    {
        var rows = new WorkbenchRowsService(_store, _movex, new OkNgPolicy(OkNgPolicyTests.Rules()), "100",
            NullLogger<WorkbenchRowsService>.Instance, new FixedClock(Now));
        var summary = await new WorkbenchSummaryService(rows).GetAsync(Manager, Division);

        foreach (var card in Enum.GetValues<Card>())
        {
            var list = await rows.GetRowsAsync(Manager, new LineQuery(Division, null, PageSize: 100), null, card: card);
            list.Total.Should().Be(summary.Cards[card]!.Value, $"the {card} card and its list must agree");
        }
    }

    // ---- backlog per buyer -------------------------------------------------------------------

    [Fact]
    public async Task TheBacklog_HasOneRowPerBuyer_WorstFirst()
    {
        var result = await Summary().GetAsync(Manager, Division);

        result.Backlog.Select(b => b.Buyer).Should().Equal("BUYER1", "BUYER2");   // BUYER1 has the No PO and overdue line
        var b1 = result.Backlog[0];
        (b1.OpenLines, b1.NoPo, b1.OverdueToOrder, b1.Ng, b1.AwaitingConfirmation, b1.NotUpdated)
            .Should().Be((2, 1, 1, 1, 0, 1));
        var b2 = result.Backlog[1];
        (b2.OpenLines, b2.NoPo, b2.OverdueToOrder, b2.Ng, b2.AwaitingConfirmation, b2.NotUpdated)
            .Should().Be((2, 0, 0, 2, 1, 2));
    }

    [Fact]
    public async Task TheBacklog_GroupsABuyerCodeWrittenInDifferentCases_AsOne()
    {
        Apply(Today.AddDays(2), Line("ITEM1", "buyer1 ", null, l => l with { BuyStatus = Cards.NoPoBuyStatus }),
            Line("ITEM2", "BUYER1", "5308890.1.1"));

        var result = await Summary().GetAsync(Manager, Division);

        result.Backlog.Should().ContainSingle().Which.Buyer.Should().Be("BUYER1");
    }

    // ---- who sees what -----------------------------------------------------------------------

    [Fact]
    public async Task APlanner_SeesEveryBuyer()
    {
        var result = await Summary().GetAsync(Planner, Division);

        result.OpenLines.Should().Be(4);
        result.Backlog.Should().HaveCount(2);
    }

    [Fact]
    public async Task ABuyer_SeesFiguresForTheirOwnLinesOnly()
    {
        var result = await Summary().GetAsync(BuyerOf("BUYER1"), Division);

        result.OpenLines.Should().Be(2);
        result.Cards[Card.NoPo].Should().Be(1);
        result.Cards[Card.Gone].Should().Be(0);            // the gone line is BUYER2's
        result.Backlog.Should().ContainSingle().Which.Buyer.Should().Be("BUYER1");
    }

    [Fact]
    public async Task ABuyerWithNoCodes_SeesNothing()
    {
        var result = await Summary().GetAsync(BuyerOf(), Division);

        result.OpenLines.Should().Be(0);
        result.Cards.Values.Should().OnlyContain(n => n == 0);
        result.Backlog.Should().BeEmpty();
    }

    [Fact]
    public async Task AnotherDivisionsLines_AreNotCounted()
    {
        var result = await Summary().GetAsync(Manager, "L");

        result.OpenLines.Should().Be(0);
        result.Backlog.Should().BeEmpty();
    }

    // ---- MOVEX --------------------------------------------------------------------------------

    [Fact]
    public async Task WhenMovexIsDown_TheCardsThatNeedItAreUnknown_NotZero()
    {
        _movex.Down = true;

        var result = await Summary().GetAsync(Manager, Division);

        result.LiveAvailable.Should().BeFalse();
        result.Cards[Card.Ng].Should().BeNull();
        result.Cards[Card.AwaitingConfirmation].Should().BeNull();
        result.Cards[Card.NoPo].Should().Be(1);            // these do not depend on MOVEX
        result.Cards[Card.NotUpdated].Should().Be(3);
        result.Backlog[0].Ng.Should().BeNull();
        result.Backlog[0].AwaitingConfirmation.Should().BeNull();
        result.Backlog[0].NoPo.Should().Be(1);
    }

    [Fact]
    public async Task ARefresh_IsPassedToMovex()
    {
        await Summary().GetAsync(Manager, Division);
        await Summary().GetAsync(Manager, Division, refresh: true);

        _movex.Refreshes.Should().Equal(false, true);
    }

    [Fact]
    public async Task ACancelledRequest_IsNotSwallowed()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = async () => await Summary().GetAsync(Manager, Division, cancellationToken: cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
