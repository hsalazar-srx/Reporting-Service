using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Filling the Dashboard trend for the days before the daily figures were kept, from the daily MSP files already in
/// the Output folder. It only ever adds: a day that has figures is never read, let alone changed, and today is left to
/// the sync. A dry run (the default of the endpoint) shows what would be written and writes nothing.
/// </summary>
public sealed class DailyCountBackfillTests : IDisposable
{
    private const string Division = "D";
    private static readonly DateOnly Today = new(2026, 11, 16);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-backfill-{Guid.NewGuid():N}.db");
    private readonly WorkbenchStore _store;
    private readonly List<MspOutputCandidate> _files = [];
    private readonly Dictionary<string, Func<MspOutputFile>> _contents = [];
    private readonly List<string> _reads = [];
    private readonly WorkbenchSyncOptions _options = new()
    {
        OutputFolder = @"\\SRXAPP03\MSPOutput$", Company = "100", Divisions = [Division],
    };

    public DailyCountBackfillTests()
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

    private DailyCountBackfill Backfill() => new(_options, _store, new OkNgPolicy(OkNgPolicyTests.Rules()),
        (_, division, company) => _files.Where(f => MspOutputFileName.TryParse(f.Path, out var n) && n!.Division == division && n.Company == company),
        path => { _reads.Add(Path.GetFileName(path)); return _contents[path](); },
        new FixedClock(Today.ToDateTime(new TimeOnly(8, 0))), NullLogger<DailyCountBackfill>.Instance);

    // ---- a fake output folder ------------------------------------------------------------------

    /// <summary>MSP's file name: the range reaches <paramref name="monthsAhead"/> months past the run date (12 is today's daily run).</summary>
    private static string NameFor(DateOnly runDate, string division = Division, string company = "100", string prefix = "MSP", string customer = "",
        int monthsAhead = 12) =>
        $"{prefix}{runDate.AddMonths(monthsAhead):yyyyMMdd}{runDate.AddYears(-2):yyyyMMdd}{division}{company}{customer}.xlsx";

    private string Add(DateOnly writeDate, Func<MspOutputFile> content, string? name = null, TimeOnly? at = null)
    {
        var file = name ?? NameFor(writeDate);
        var path = $@"\\SRXAPP03\MSPOutput$\{file}";
        _files.Add(new MspOutputCandidate(path, writeDate.ToDateTime(at ?? new TimeOnly(5, 52))));
        _contents[path] = content;
        return file;
    }

    private string AddDay(DateOnly writeDate, params MspOutputLine[] lines) => Add(writeDate, () => new MspOutputFile([], lines));

    private static MspOutputLine Line(string item, string buyer = "BUYER1", string buyStatus = "OK", string? status = "35") => new()
    {
        RowNumber = 3, IsMoHeader = false, MoOrder = "9118010", Occurrence = 1, Item = item, Buyer = buyer,
        BuyStatus = buyStatus, Status = status, MoStartDate = new DateOnly(2026, 11, 30),
        PlannedDate = new DateOnly(2026, 12, 20),
    };

    private static MspOutputLine NoPo(string item, string buyer = "BUYER1") =>
        Line(item, buyer, Cards.NoPoBuyStatus, status: null);

    private IReadOnlyList<DailyTotal> Figures(DateOnly day) => _store.ReadDailyCounts(Division, day, day, null);

    private static int Total(IEnumerable<DailyTotal> totals, string kind, string bucket) =>
        totals.SingleOrDefault(t => t.Kind == kind && t.Bucket == bucket)?.Count ?? -1;

    // ---- what it writes ------------------------------------------------------------------------

    [Fact]
    public void Run_WritesOneDayPerFile_UnderTheFilesWriteDate()
    {
        AddDay(new DateOnly(2026, 11, 9), Line("A"), Line("B"));
        AddDay(new DateOnly(2026, 11, 10), Line("A"), NoPo("B"), NoPo("C"));

        var report = Backfill().Run(Division, weeks: 26, dryRun: false, maxFiles: 20);

        report.Days.Should().OnlyContain(d => d.Outcome == BackfillDay.Written);
        report.Days.Select(d => d.Day).Should().Equal(new DateOnly(2026, 11, 10), new DateOnly(2026, 11, 9));
        Total(Figures(new DateOnly(2026, 11, 9)), DailyCountRow.OpenKind, DailyCountRow.OpenBucket).Should().Be(2);
        var tenth = Figures(new DateOnly(2026, 11, 10));
        Total(tenth, DailyCountRow.OpenKind, DailyCountRow.OpenBucket).Should().Be(3);
        Total(tenth, DailyCountRow.CardKind, "NoPo").Should().Be(2);
    }

    [Fact]
    public void Run_LeavesNgAndNotUpdatedOutOfTheDay_SoTheTrendShowsAGapNotAZero()
    {
        AddDay(new DateOnly(2026, 11, 10), Line("A"));

        Backfill().Run(Division, 26, dryRun: false, 20);

        var day = Figures(new DateOnly(2026, 11, 10));
        Total(day, DailyCountRow.CardKind, "Ng").Should().Be(-1);
        Total(day, DailyCountRow.CardKind, "NotUpdated").Should().Be(-1);
        _store.HasLiveDailyCounts(new DateOnly(2026, 11, 10), Division).Should().BeFalse();
    }

    [Fact]
    public void Run_Again_ReadsNothingAndChangesNothing()
    {
        AddDay(new DateOnly(2026, 11, 9), Line("A"));
        AddDay(new DateOnly(2026, 11, 10), Line("A"), Line("B"));
        Backfill().Run(Division, 26, dryRun: false, 20);
        _reads.Clear();

        var second = Backfill().Run(Division, 26, dryRun: false, 20);

        second.Days.Should().BeEmpty();
        second.AlreadyHadFigures.Should().Be(2);
        second.Remaining.Should().Be(0);
        _reads.Should().BeEmpty();
    }

    // ---- what it never touches -----------------------------------------------------------------

    [Fact]
    public void Run_NeverReadsOrChangesADayThatAlreadyHasFigures()
    {
        var tenth = new DateOnly(2026, 11, 10);
        _store.ReplaceDailyCounts(tenth, Division,
        [
            new DailyCountRow("BUYER1", DailyCountRow.OpenKind, DailyCountRow.OpenBucket, 99),
            new DailyCountRow("BUYER1", DailyCountRow.CardKind, "Ng", 7),
        ]);
        var file = AddDay(tenth, Line("A"));
        AddDay(new DateOnly(2026, 11, 9), Line("A"));

        var report = Backfill().Run(Division, 26, dryRun: false, 20);

        report.AlreadyHadFigures.Should().Be(1);
        report.Days.Select(d => d.Day).Should().Equal(new DateOnly(2026, 11, 9));
        _reads.Should().NotContain(file);
        var kept = Figures(tenth);
        Total(kept, DailyCountRow.OpenKind, DailyCountRow.OpenBucket).Should().Be(99);
        Total(kept, DailyCountRow.CardKind, "Ng").Should().Be(7);
    }

    [Fact]
    public void Run_LeavesTodayToTheSync()
    {
        var file = AddDay(Today, Line("A"));

        var report = Backfill().Run(Division, 26, dryRun: false, 20);

        report.Days.Should().BeEmpty();
        report.To.Should().Be(Today.AddDays(-1));
        _reads.Should().NotContain(file);
        Figures(Today).Should().BeEmpty();
    }

    [Fact]
    public void Run_GoesBackOnlyAsManyWeeksAsAsked()
    {
        var inside = Today.AddDays(-14);
        AddDay(inside, Line("A"));
        AddDay(inside.AddDays(-1), Line("A"));

        var report = Backfill().Run(Division, weeks: 2, dryRun: false, 20);

        report.From.Should().Be(inside);
        report.Days.Select(d => d.Day).Should().Equal(inside);
    }

    // ---- which file stands for a day ------------------------------------------------------------

    [Fact]
    public void Run_TakesTheEarliestDailyFileOfTheDay_AndIgnoresOtherDivisionsCompaniesCustomersAndReports()
    {
        var day = new DateOnly(2026, 11, 10);
        var early = Add(day, () => new MspOutputFile([], [Line("A"), Line("B")]), at: new TimeOnly(5, 52));
        Add(day, () => new MspOutputFile([], [Line("A"), Line("B"), Line("C"), Line("D")]),
            name: NameFor(day.AddDays(1)), at: new TimeOnly(11, 30));               // a later re-run, other dates
        Add(day, () => throw new InvalidOperationException("customer run must not be read"),
            name: NameFor(day, customer: "LAB3 PTY LTD"), at: new TimeOnly(4, 0));
        Add(day, () => throw new InvalidOperationException("division L must not be read"),
            name: NameFor(day, division: "L"), at: new TimeOnly(3, 0));
        Add(day, () => throw new InvalidOperationException("company 300 must not be read"),
            name: NameFor(day, company: "300"), at: new TimeOnly(3, 0));
        Add(day, () => throw new InvalidOperationException("a production plan is not an MSP report"),
            name: NameFor(day, prefix: "PRD"), at: new TimeOnly(3, 0));

        var report = Backfill().Run(Division, 26, dryRun: false, 20);

        report.Days.Should().ContainSingle().Which.File.Should().Be(early);
        _reads.Should().Equal(early);
        Total(Figures(day), DailyCountRow.OpenKind, DailyCountRow.OpenBucket).Should().Be(2);
    }

    // ---- the range each day's file was run with -------------------------------------------------
    // MSP's end date (ToDateMonths in its mailer config) decides how many months of MO starts a file holds: 6 until
    // early Nov 2026, 12 since. The days are all backfilled, none dropped, but each is recorded with its range so
    // the Dashboard can show where it changed instead of letting the step read as backlog growth.

    [Fact]
    public void Run_RecordsHowFarAheadEachDaysFileReached_AndLeavesAnUnclearOneUnknown()
    {
        var older = new DateOnly(2026, 11, 3);
        var odd = new DateOnly(2026, 11, 9);
        var current = new DateOnly(2026, 11, 10);
        Add(older, () => new MspOutputFile([], [Line("A")]), name: NameFor(older, monthsAhead: 6));
        Add(odd, () => new MspOutputFile([], [Line("A")]),
            name: $"MSP{odd.AddMonths(12).AddDays(20):yyyyMMdd}{odd.AddYears(-2):yyyyMMdd}D100.xlsx");   // 20 days off: not a whole range
        AddDay(current, Line("A"));
        var expected = new Dictionary<DateOnly, int?> { [older] = 6, [odd] = null, [current] = 12 };

        var report = Backfill().Run(Division, 26, dryRun: false, 20);

        report.Days.ToDictionary(d => d.Day, d => d.RangeMonths).Should().BeEquivalentTo(expected);
        _store.ReadDailyScopes(Division, older, current).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void DryRun_ReportsTheRangeToo_AndStoresNothing()
    {
        var day = new DateOnly(2026, 11, 3);
        Add(day, () => new MspOutputFile([], [Line("A")]), name: NameFor(day, monthsAhead: 6));

        var report = Backfill().Run(Division, 26, dryRun: true, 20);

        report.Days.Should().ContainSingle().Which.RangeMonths.Should().Be(6);
        _store.ReadDailyScopes(Division, day, day).Should().BeEmpty();
    }

    // ---- dry run, batches ----------------------------------------------------------------------

    [Fact]
    public void DryRun_ShowsWhatWouldBeWritten_AndWritesNothing()
    {
        AddDay(new DateOnly(2026, 11, 10), Line("A"), NoPo("B"));

        var report = Backfill().Run(Division, 26, dryRun: true, 20);

        report.DryRun.Should().BeTrue();
        var day = report.Days.Should().ContainSingle().Subject;
        day.Outcome.Should().Be(BackfillDay.WouldWrite);
        day.OpenLines.Should().Be(2);
        day.Buyers.Should().Be(1);
        Figures(new DateOnly(2026, 11, 10)).Should().BeEmpty();
    }

    [Fact]
    public void Run_DoesNewestFirst_AtMostMaxFilesAtATime_AndSaysHowManyAreLeft()
    {
        foreach (var offset in new[] { 1, 2, 3, 4, 5 })
            AddDay(Today.AddDays(-offset), Line("A"));

        var first = Backfill().Run(Division, 26, dryRun: false, maxFiles: 2);

        first.Days.Select(d => d.Day).Should().Equal(Today.AddDays(-1), Today.AddDays(-2));
        first.Remaining.Should().Be(3);

        var second = Backfill().Run(Division, 26, dryRun: false, maxFiles: 2);

        second.Days.Select(d => d.Day).Should().Equal(Today.AddDays(-3), Today.AddDays(-4));
        second.Remaining.Should().Be(1);
        second.AlreadyHadFigures.Should().Be(2);
    }

    // ---- a bad file ----------------------------------------------------------------------------

    [Fact]
    public void AFileThatCannotBeRead_IsReportedAndSkipped_TheOthersStillGoIn()
    {
        AddDay(new DateOnly(2026, 11, 10), Line("A"));
        Add(new DateOnly(2026, 11, 9), () => throw new MspOutputFormatException("Missing column 'Buy Status'."));
        Add(new DateOnly(2026, 11, 8), () => throw new IOException("The network path was not found."));
        AddDay(new DateOnly(2026, 11, 7), Line("A"));

        var report = Backfill().Run(Division, 26, dryRun: false, 20);

        report.Days.Select(d => d.Outcome).Should().Equal(
            BackfillDay.Written, BackfillDay.Failed, BackfillDay.Failed, BackfillDay.Written);
        report.Days.Where(d => d.Outcome == BackfillDay.Failed).Select(d => d.Message).Should()
            .Equal("Missing column 'Buy Status'.", "The network path was not found.");
        Figures(new DateOnly(2026, 11, 9)).Should().BeEmpty();
        Figures(new DateOnly(2026, 11, 8)).Should().BeEmpty();
    }

    [Fact]
    public void AFileWithNoComponentRows_IsNotWritten_ItWouldPassForADayWithNothingOpen()
    {
        AddDay(new DateOnly(2026, 11, 10));

        var report = Backfill().Run(Division, 26, dryRun: false, 20);

        report.Days.Should().ContainSingle().Which.Outcome.Should().Be(BackfillDay.Failed);
        Figures(new DateOnly(2026, 11, 10)).Should().BeEmpty();
    }

    [Fact]
    public void AnUnreachableFolder_IsNotHidden()
    {
        var backfill = new DailyCountBackfill(_options, _store, new OkNgPolicy(OkNgPolicyTests.Rules()),
            (_, _, _) => throw new IOException("The network path was not found."),
            _ => throw new InvalidOperationException(), new FixedClock(Today.ToDateTime(new TimeOnly(8, 0))),
            NullLogger<DailyCountBackfill>.Instance);

        var act = () => backfill.Run(Division, 26, dryRun: false, 20);

        act.Should().Throw<IOException>();
    }

    // ---- asking for something sensible ----------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(53)]
    public void Run_RefusesAnInvalidNumberOfWeeks(int weeks) =>
        FluentActions.Invoking(() => Backfill().Run(Division, weeks, dryRun: true, 20))
            .Should().Throw<ArgumentOutOfRangeException>();

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public void Run_RefusesAnInvalidBatchSize(int maxFiles) =>
        FluentActions.Invoking(() => Backfill().Run(Division, 26, dryRun: true, maxFiles))
            .Should().Throw<ArgumentOutOfRangeException>();

    [Fact]
    public void Run_RefusesADivisionThatIsNotSynced() =>
        FluentActions.Invoking(() => Backfill().Run("L", 26, dryRun: true, 20))
            .Should().Throw<ArgumentException>();

    // ---- the store ------------------------------------------------------------------------------

    [Fact]
    public void Store_AddsAnEmptyDay_ButNeverReplacesOneThatHasRows()
    {
        var day = new DateOnly(2026, 11, 10);
        var open = new DailyCountRow("BUYER1", DailyCountRow.OpenKind, DailyCountRow.OpenBucket, 5);

        _store.HasAnyDailyCounts(day, Division).Should().BeFalse();
        _store.AddDailyCountsIfAbsent(day, Division, [open]).Should().BeTrue();
        _store.HasAnyDailyCounts(day, Division).Should().BeTrue();

        _store.AddDailyCountsIfAbsent(day, Division, [open with { Count = 1 }]).Should().BeFalse();
        Total(Figures(day), DailyCountRow.OpenKind, DailyCountRow.OpenBucket).Should().Be(5);
    }

    [Fact]
    public void Store_ADayOfAnotherDivisionDoesNotCount()
    {
        var day = new DateOnly(2026, 11, 10);
        _store.ReplaceDailyCounts(day, "L", [new DailyCountRow("B", DailyCountRow.OpenKind, DailyCountRow.OpenBucket, 3)]);

        _store.HasAnyDailyCounts(day, Division).Should().BeFalse();
        _store.AddDailyCountsIfAbsent(day, Division, [new DailyCountRow("B", DailyCountRow.OpenKind, DailyCountRow.OpenBucket, 4)])
            .Should().BeTrue();
    }
}
