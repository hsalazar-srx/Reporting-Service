using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Each trend day says how many months of MO starts its MSP file held (6 until early Nov 2026, 12 since), so the
/// Dashboard can show where the range changed instead of letting the step read as backlog growth. A day the sync
/// wrote gets it from the file the sync applied; a backfilled day has it stored with its figures; a day whose file
/// name does not say is unknown, never guessed.
/// </summary>
public sealed class TrendRangeTests : IDisposable
{
    private const string Division = "D";
    private static readonly DateOnly Today = new(2026, 11, 17);
    private static readonly SupplyChainCaller Manager = new("system", SupplyChainRole.Manager, []);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-range-{Guid.NewGuid():N}.db");
    private readonly WorkbenchStore _store;

    public TrendRangeTests()
    {
        _store = new WorkbenchStore(_path);
        _store.EnsureSchema();
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private sealed class FixedClock(DateTime local) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(local, DateTimeKind.Utc));
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class NoMovex : ILivePoLineSource
    {
        public Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(string? company, IReadOnlyCollection<PoLineRef> requested,
            bool refresh = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<PoLineRef, LivePoLine>>(new Dictionary<PoLineRef, LivePoLine>());
    }

    private DailyCountService Service()
    {
        var rows = new WorkbenchRowsService(_store, new NoMovex(), new OkNgPolicy(OkNgPolicyTests.Rules()), "100",
            NullLogger<WorkbenchRowsService>.Instance, new FixedClock(Today.ToDateTime(new TimeOnly(8, 0))));
        return new DailyCountService(_store, new WorkbenchSummaryService(rows), new FixedClock(Today.ToDateTime(new TimeOnly(8, 0))),
            NullLogger<DailyCountService>.Instance);
    }

    private static DailyCountRow[] Figures(int open = 3) =>
        [new DailyCountRow("BUYER1", DailyCountRow.OpenKind, DailyCountRow.OpenBucket, open)];

    /// <summary>A sync that applied <paramref name="file"/> on <paramref name="day"/>.</summary>
    private void Sync(DateOnly day, string file, TimeOnly? at = null) =>
        _store.ApplySnapshot(Division, file, day.ToDateTime(at ?? new TimeOnly(5, 57)), day,
            [WorkbenchStoreTests.Component("9118010", "ITEM1")], DateTime.UtcNow, DateTime.UtcNow);

    private static string NameFor(DateOnly runDate, int monthsAhead) =>
        $"MSP{runDate.AddMonths(monthsAhead):yyyyMMdd}{runDate.AddYears(-2):yyyyMMdd}D100.xlsx";

    // ---- a day the sync wrote ------------------------------------------------------------------

    [Fact]
    public void ASyncedDay_TakesItsRangeFromTheFileTheSyncApplied()
    {
        var day = new DateOnly(2026, 11, 10);
        Sync(day, NameFor(day, 12));
        _store.ReplaceDailyCounts(day, Division, Figures());

        Service().GetTrend(Manager, Division, 4).Should().ContainSingle().Which.RangeMonths.Should().Be(12);
    }

    [Fact]
    public void ASyncedDay_UsesTheLatestFileAppliedThatDay()
    {
        var day = new DateOnly(2026, 11, 4);
        Sync(day, NameFor(day, 6), new TimeOnly(18, 19));
        Sync(day, NameFor(day, 12), new TimeOnly(19, 43));
        _store.ReplaceDailyCounts(day, Division, Figures());

        Service().GetTrend(Manager, Division, 4).Single().RangeMonths.Should().Be(12);
    }

    [Fact]
    public void ASyncedDay_WhoseFileNameDoesNotSayHowFarAhead_IsUnknown()
    {
        var day = new DateOnly(2026, 11, 10);
        Sync(day, "MSP-20261110.xlsx");
        _store.ReplaceDailyCounts(day, Division, Figures());

        Service().GetTrend(Manager, Division, 4).Single().RangeMonths.Should().BeNull();
    }

    [Fact]
    public void AFailedOrSkippedSync_DoesNotGiveARange()
    {
        var day = new DateOnly(2026, 11, 10);
        _store.RecordRun(new SyncRunResult(Division, NameFor(day, 12), SyncRunResult.Failed, "Refused"),
            day.ToDateTime(new TimeOnly(5, 57)), day, DateTime.UtcNow, DateTime.UtcNow);
        _store.ReplaceDailyCounts(day, Division, Figures());

        Service().GetTrend(Manager, Division, 4).Single().RangeMonths.Should().BeNull();
    }

    // ---- a backfilled day ----------------------------------------------------------------------

    [Fact]
    public void ABackfilledDay_HasTheRangeStoredWithItsFigures()
    {
        var day = new DateOnly(2026, 11, 2);

        _store.AddDailyCountsIfAbsent(day, Division, Figures(), rangeMonths: 6).Should().BeTrue();

        Service().GetTrend(Manager, Division, 4).Single().RangeMonths.Should().Be(6);
    }

    [Fact]
    public void ABackfilledDay_WithAnUnknownRange_IsUnknown()
    {
        var day = new DateOnly(2026, 11, 2);

        _store.AddDailyCountsIfAbsent(day, Division, Figures(), rangeMonths: null);

        Service().GetTrend(Manager, Division, 4).Single().RangeMonths.Should().BeNull();
    }

    [Fact]
    public void ADayThatAlreadyHasFigures_KeepsItsRange_WhenABackfillIsRefused()
    {
        var day = new DateOnly(2026, 11, 2);
        _store.AddDailyCountsIfAbsent(day, Division, Figures(), rangeMonths: 6);

        _store.AddDailyCountsIfAbsent(day, Division, Figures(99), rangeMonths: 12).Should().BeFalse();

        Service().GetTrend(Manager, Division, 4).Single().RangeMonths.Should().Be(6);
    }

    [Fact]
    public void WhenTheSyncRewritesABackfilledDay_TheSyncsFileDecidesTheRange()
    {
        var day = new DateOnly(2026, 11, 10);
        _store.AddDailyCountsIfAbsent(day, Division, Figures(), rangeMonths: 6);
        Sync(day, NameFor(day, 12));

        _store.ReplaceDailyCounts(day, Division, Figures(5));

        Service().GetTrend(Manager, Division, 4).Single().RangeMonths.Should().Be(12);
    }

    // ---- reading -------------------------------------------------------------------------------

    [Fact]
    public void Trend_GivesEachDayItsOwnRange_SoAChangeCanBeSeen()
    {
        foreach (var offset in new[] { 5, 4 })   // two days under the old range, then two under the new
            _store.AddDailyCountsIfAbsent(Today.AddDays(-offset), Division, Figures(), rangeMonths: 6);
        foreach (var offset in new[] { 3, 2 })
            _store.AddDailyCountsIfAbsent(Today.AddDays(-offset), Division, Figures(), rangeMonths: 12);

        var days = Service().GetTrend(Manager, Division, 4);

        days.Select(d => d.RangeMonths).Should().Equal(6, 6, 12, 12);
        days.Select(d => d.Day).Should().BeInAscendingOrder();
    }

    [Fact]
    public void ReadDailyScopes_OnlyAnswersForTheDivisionAndWindowAsked()
    {
        var day = new DateOnly(2026, 11, 2);
        _store.AddDailyCountsIfAbsent(day, Division, Figures(), rangeMonths: 6);
        _store.AddDailyCountsIfAbsent(day, "L", Figures(), rangeMonths: 12);

        _store.ReadDailyScopes(Division, day, day).Should().BeEquivalentTo(new Dictionary<DateOnly, int?> { [day] = 6 });
        _store.ReadDailyScopes(Division, day.AddDays(1), day.AddDays(5)).Should().BeEmpty();
    }
}
