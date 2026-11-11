using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The daily figures behind the dashboard trend: written after each sync from the same card definitions as the
/// cards, kept per buyer so a buyer's trend is their own, and honest when MOVEX could not be read (a gap, not a zero).
/// </summary>
public sealed class DailyCountServiceTests : IDisposable
{
    private const string Division = "D";
    private static readonly DateTime Now = new(2026, 11, 10, 1, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 11, 10);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-dailycount-{Guid.NewGuid():N}.db");
    private readonly WorkbenchStore _store;
    private readonly FakeMovex _movex = new();
    private readonly MutableClock _clock = new(Now);

    public DailyCountServiceTests()
    {
        _store = new WorkbenchStore(_path);
        _store.EnsureSchema();
        _store.SeedCategories([("Expediting", null), ("Received", null)]);

        // BUYER1: ITEM1 has no PO and cannot arrive before its MO starts; ITEM2 is confirmed in time.
        // BUYER2: ITEM3 awaits the supplier's confirmation; ITEM4 is confirmed after the MO starts. Nothing has gone.
        _store.ApplySnapshot(Division, "MSP-20261110.xlsx", Today.ToDateTime(new TimeOnly(5, 50)), Today,
        [
            Line("ITEM1", "BUYER1", null, l => l with { BuyStatus = Cards.NoPoBuyStatus }),
            Line("ITEM2", "BUYER1", "5308890.1.1"), Line("ITEM3", "BUYER2", "5308891.1.0"), Line("ITEM4", "BUYER2", "5308892.1.0"),
        ], Now, Now.AddMinutes(1));

        _movex.Holds("5308890.1.1", "35", 20261127);
        _movex.Holds("5308891.1.0", "20", 0);
        _movex.Holds("5308892.1.0", "35", 20261207);
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private sealed class FakeMovex : ILivePoLineSource
    {
        private readonly Dictionary<PoLineRef, LivePoLine> _data = new();
        public int Reads { get; private set; }
        public bool Down { get; set; }

        public Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(
            string? company, IReadOnlyCollection<PoLineRef> requested, bool refresh = false, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (Down) throw new TimeoutException("MOVEX did not answer.");
            IReadOnlyDictionary<PoLineRef, LivePoLine> found = requested.Where(_data.ContainsKey).Distinct().ToDictionary(r => r, r => _data[r]);
            return Task.FromResult(found);
        }

        public void Holds(string poLine, string status, int confirmed)
        {
            PoLineRef.TryParse(poLine, out var reference).Should().BeTrue();
            _data[reference] = new LivePoLine(reference, status, status, confirmed, 20261103);
        }
    }

    /// <summary>A clock a test can move; UTC is its local zone, so local and UTC times agree.</summary>
    private sealed class MutableClock(DateTime utc) : TimeProvider
    {
        public DateTime Utc { get; set; } = utc;
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(Utc, DateTimeKind.Utc));
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static MspOutputLine Line(string item, string buyer, string? poLine = null, Func<MspOutputLine, MspOutputLine>? change = null)
    {
        var line = WorkbenchStoreTests.Component("9118010", item, poLine) with { Buyer = buyer, PoLine = poLine, BuyStatus = "OK" };
        return change is null ? line : change(line);
    }

    private DailyCountService Service()
    {
        var rows = new WorkbenchRowsService(_store, _movex, new OkNgPolicy(OkNgPolicyTests.Rules()), "100",
            NullLogger<WorkbenchRowsService>.Instance, _clock);
        return new DailyCountService(_store, new WorkbenchSummaryService(rows), _clock, NullLogger<DailyCountService>.Instance);
    }

    private static SupplyChainCaller Manager => new(@"SRXGLOBAL\amanager", SupplyChainRole.Manager, []);
    private static SupplyChainCaller BuyerOf(params string[] codes) => new(@"SRXGLOBAL\abuyer", SupplyChainRole.Buyer, codes);

    private static int CardTotal(IEnumerable<DailyTotal> totals, string bucket) =>
        totals.Single(t => t.Kind == DailyCountRow.CardKind && t.Bucket == bucket).Count;

    // ---- writing ------------------------------------------------------------------------------

    [Fact]
    public async Task Write_StoresEachCardAndTheOpenLines_ForTheDay()
    {
        var outcome = await Service().WriteAsync(Division, force: true);

        outcome.Written.Should().BeTrue();
        outcome.LiveAvailable.Should().BeTrue();
        var totals = _store.ReadDailyCounts(Division, Today, Today, null);
        totals.Single(t => t.Kind == DailyCountRow.OpenKind).Count.Should().Be(4);
        CardTotal(totals, "NoPo").Should().Be(1);
        CardTotal(totals, "OverdueToOrder").Should().Be(1);
        CardTotal(totals, "Ng").Should().Be(3);
        CardTotal(totals, "AwaitingConfirmation").Should().Be(1);
        CardTotal(totals, "NotUpdated").Should().Be(4);
    }

    [Fact]
    public async Task Write_KeepsEachBuyersOwnFigures()
    {
        await Service().WriteAsync(Division, force: true);

        var buyer2 = _store.ReadDailyCounts(Division, Today, Today, ["BUYER2"]);

        CardTotal(buyer2, "Ng").Should().Be(2);
        CardTotal(buyer2, "AwaitingConfirmation").Should().Be(1);
        CardTotal(buyer2, "NoPo").Should().Be(0);
    }

    [Fact]
    public async Task Write_Again_ReplacesTheDaysRows()
    {
        await Service().WriteAsync(Division, force: true);
        await Service().WriteAsync(Division, force: true);

        _store.ReadDailyCounts(Division, Today, Today, null).Single(t => t.Kind == DailyCountRow.OpenKind).Count.Should().Be(4);
    }

    [Fact]
    public async Task Write_WhenMovexIsDown_LeavesOutTheCardsThatNeedIt_RatherThanWritingZero()
    {
        _movex.Down = true;

        var outcome = await Service().WriteAsync(Division, force: true);

        outcome.Written.Should().BeTrue();
        outcome.LiveAvailable.Should().BeFalse();
        var totals = _store.ReadDailyCounts(Division, Today, Today, null);
        totals.Should().NotContain(t => t.Bucket == "Ng" || t.Bucket == "AwaitingConfirmation");
        CardTotal(totals, "NoPo").Should().Be(1);
    }

    [Fact]
    public async Task Write_NotForced_DoesNothing_WhenTheDayAlreadyHasLiveFigures()
    {
        await Service().WriteAsync(Division, force: true);
        var reads = _movex.Reads;

        var outcome = await Service().WriteAsync(Division, force: false);

        outcome.Written.Should().BeFalse();
        _movex.Reads.Should().Be(reads);   // MOVEX was not asked again
    }

    [Fact]
    public async Task Write_NotForced_TriesAgain_WhenTheDaysFiguresLackedMovex()
    {
        _movex.Down = true;
        await Service().WriteAsync(Division, force: true);
        _movex.Down = false;

        var outcome = await Service().WriteAsync(Division, force: false);

        outcome.Written.Should().BeTrue();
        CardTotal(_store.ReadDailyCounts(Division, Today, Today, null), "Ng").Should().Be(3);
    }

    // ---- after a sync -------------------------------------------------------------------------

    private static SyncRunResult Result(string result, string file = "MSP-20261110.xlsx", string division = Division) =>
        new(division, file, result, null);

    [Fact]
    public async Task AfterSync_AFileJustApplied_WritesTheDay_EvenIfTheDayHadFigures()
    {
        await Service().WriteAsync(Division, force: true);
        _store.ApplySnapshot(Division, "MSP-20261110b.xlsx", Now.AddHours(2), Today,
            [Line("ITEM1", "BUYER1", null, l => l with { BuyStatus = Cards.NoPoBuyStatus })], Now.AddHours(2), Now.AddHours(2));   // later file, one line

        await Service().AfterSyncAsync([Result(SyncRunResult.Applied)]);

        _store.ReadDailyCounts(Division, Today, Today, null).Single(t => t.Kind == DailyCountRow.OpenKind).Count.Should().Be(1);
    }

    [Fact]
    public async Task AfterSync_AFileAlreadyApplied_WritesOnlyIfTheDayHasNoLiveFigures()
    {
        var service = Service();

        await service.AfterSyncAsync([Result(SyncRunResult.Skipped)]);      // first check of the day: nothing yet
        var reads = _movex.Reads;
        await service.AfterSyncAsync([Result(SyncRunResult.Skipped)]);      // a later check: figures exist

        _store.HasLiveDailyCounts(Today, Division).Should().BeTrue();
        _movex.Reads.Should().Be(reads);
    }

    [Theory]
    [InlineData(SyncRunResult.Failed, "MSP-20261110.xlsx")]
    [InlineData(SyncRunResult.Skipped, "")]      // no MSP file was found at all
    public async Task AfterSync_WithoutAGoodFile_WritesNothing(string result, string file)
    {
        await Service().AfterSyncAsync([Result(result, file)]);

        _store.ReadDailyCounts(Division, Today, Today, null).Should().BeEmpty();
    }

    // ---- the trend ----------------------------------------------------------------------------

    [Fact]
    public async Task Trend_ListsEachDayWrittenInTheWindow_OldestFirst_WithTheOpenLines()
    {
        _clock.Utc = Now.AddDays(-2);
        await Service().WriteAsync(Division, force: true);
        _clock.Utc = Now;
        await Service().WriteAsync(Division, force: true);

        var trend = Service().GetTrend(Manager, Division, weeks: 8);

        trend.Select(d => d.Day).Should().Equal(Today.AddDays(-2), Today);
        trend[1].OpenLines.Should().Be(4);
        trend[1].Cards[Card.Ng].Should().Be(3);
    }

    [Fact]
    public async Task Trend_ADayWrittenWithoutMovex_HasNullForTheCardsThatNeedIt()
    {
        _movex.Down = true;
        await Service().WriteAsync(Division, force: true);

        var day = Service().GetTrend(Manager, Division, weeks: 8).Single();

        day.Cards[Card.Ng].Should().BeNull();
        day.Cards[Card.AwaitingConfirmation].Should().BeNull();
        day.Cards[Card.NoPo].Should().Be(1);
    }

    [Fact]
    public async Task Trend_ABuyer_SeesTheirOwnLinesOnly()
    {
        await Service().WriteAsync(Division, force: true);

        var day = Service().GetTrend(BuyerOf("BUYER2"), Division, weeks: 8).Single();

        day.OpenLines.Should().Be(2);
        day.Cards[Card.Ng].Should().Be(2);
        day.Cards[Card.NoPo].Should().Be(0);
    }

    [Fact]
    public async Task Trend_ABuyerWithNoCodes_SeesNothing()
    {
        await Service().WriteAsync(Division, force: true);

        Service().GetTrend(BuyerOf(), Division, weeks: 8).Should().BeEmpty();
    }

    [Fact]
    public async Task Trend_LeavesOutDaysBeforeTheWindow()
    {
        _clock.Utc = Now.AddDays(-60);
        await Service().WriteAsync(Division, force: true);
        _clock.Utc = Now;
        await Service().WriteAsync(Division, force: true);

        Service().GetTrend(Manager, Division, weeks: 8).Select(d => d.Day).Should().Equal(Today);       // 56 days back
        Service().GetTrend(Manager, Division, weeks: 12).Should().HaveCount(2);
    }

    [Fact]
    public void Trend_AnotherDivision_IsEmpty() =>
        Service().GetTrend(Manager, "L", weeks: 8).Should().BeEmpty();
}
