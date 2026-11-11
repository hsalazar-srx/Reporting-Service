using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>The DailyCount table: one row per day, division, buyer and bucket, written at each sync for the dashboard trend.</summary>
public sealed class WorkbenchDailyCountStoreTests : IDisposable
{
    private static readonly DateOnly Mon = new(2026, 11, 9);
    private static readonly DateOnly Tue = new(2026, 11, 10);
    private static readonly DateOnly Wed = new(2026, 11, 11);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-daily-{Guid.NewGuid():N}.db");
    private readonly WorkbenchStore _store;

    public WorkbenchDailyCountStoreTests()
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

    private static DailyCountRow Card(string buyer, string bucket, int count) => new(buyer, DailyCountRow.CardKind, bucket, count);
    private static DailyCountRow Open(string buyer, int count) => new(buyer, DailyCountRow.OpenKind, DailyCountRow.OpenBucket, count);

    private static int Total(IEnumerable<DailyTotal> totals, string kind, string bucket) =>
        totals.Single(t => t.Kind == kind && t.Bucket == bucket).Count;

    [Fact]
    public void Read_SumsTheBuyersOfEachDay_PerBucket()
    {
        _store.ReplaceDailyCounts(Tue, "D", [Open("B1", 5), Open("B2", 7), Card("B1", "NoPo", 2), Card("B2", "NoPo", 3)]);

        var totals = _store.ReadDailyCounts("D", Tue, Tue, null);

        Total(totals, DailyCountRow.OpenKind, DailyCountRow.OpenBucket).Should().Be(12);
        Total(totals, DailyCountRow.CardKind, "NoPo").Should().Be(5);
        totals.Should().OnlyContain(t => t.Day == Tue);
    }

    [Fact]
    public void Replace_ADaysCounts_ReplacesThemAndLeavesOtherDaysAndDivisionsAlone()
    {
        _store.ReplaceDailyCounts(Mon, "D", [Card("B1", "NoPo", 1)]);
        _store.ReplaceDailyCounts(Tue, "L", [Card("B1", "NoPo", 8)]);
        _store.ReplaceDailyCounts(Tue, "D", [Card("B1", "NoPo", 2), Card("B1", "Ng", 4)]);

        _store.ReplaceDailyCounts(Tue, "D", [Card("B1", "NoPo", 3)]);   // a later sync that day

        var d = _store.ReadDailyCounts("D", Mon, Tue, null);
        d.Where(t => t.Day == Tue).Should().ContainSingle().Which.Count.Should().Be(3);   // the old Ng row is gone
        d.Single(t => t.Day == Mon).Count.Should().Be(1);
        _store.ReadDailyCounts("L", Tue, Tue, null).Single().Count.Should().Be(8);
    }

    [Fact]
    public void Read_ForSomeBuyers_SumsOnlyThose_IgnoringCaseAndSpaces()
    {
        _store.ReplaceDailyCounts(Tue, "D", [Card("B1", "NoPo", 2), Card("B2", "NoPo", 3), Card("B3", "NoPo", 4)]);

        var totals = _store.ReadDailyCounts("D", Tue, Tue, [" b1 ", "B3"]);

        Total(totals, DailyCountRow.CardKind, "NoPo").Should().Be(6);
    }

    [Fact]
    public void Read_ForNoBuyers_IsEmpty()
    {
        _store.ReplaceDailyCounts(Tue, "D", [Card("B1", "NoPo", 2)]);

        _store.ReadDailyCounts("D", Tue, Tue, []).Should().BeEmpty();
    }

    [Fact]
    public void Read_ReturnsTheWindowInclusive_OldestDayFirst()
    {
        _store.ReplaceDailyCounts(Wed, "D", [Card("B1", "NoPo", 3)]);
        _store.ReplaceDailyCounts(Mon, "D", [Card("B1", "NoPo", 1)]);
        _store.ReplaceDailyCounts(Tue, "D", [Card("B1", "NoPo", 2)]);

        var totals = _store.ReadDailyCounts("D", Tue, Wed, null);

        totals.Select(t => t.Day).Should().Equal(Tue, Wed);
    }

    [Fact]
    public void HasLiveCounts_IsTrueOnlyOnceTheNgCardWasWritten()
    {
        _store.HasLiveDailyCounts(Tue, "D").Should().BeFalse();

        _store.ReplaceDailyCounts(Tue, "D", [Card("B1", "NoPo", 2)]);   // MOVEX was down: no NG
        _store.HasLiveDailyCounts(Tue, "D").Should().BeFalse();

        _store.ReplaceDailyCounts(Tue, "D", [Card("B1", "NoPo", 2), Card("B1", "Ng", 1)]);
        _store.HasLiveDailyCounts(Tue, "D").Should().BeTrue();
        _store.HasLiveDailyCounts(Wed, "D").Should().BeFalse();
        _store.HasLiveDailyCounts(Tue, "L").Should().BeFalse();
    }
}
