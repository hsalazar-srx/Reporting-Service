using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;

namespace Reporting.Tests.Domains.SupplyChain;

public sealed class MspOutputFileNameTests
{
    [Fact]
    public void TryParse_DailyMelbourneRun_ReadsEveryPart()
    {
        var ok = MspOutputFileName.TryParse("MSP2027050320241103D100.xlsx", out var name);

        ok.Should().BeTrue();
        name!.Prefix.Should().Be("MSP");
        name.ToDate.Should().Be(new DateOnly(2027, 5, 3));
        name.FromDate.Should().Be(new DateOnly(2024, 11, 3));
        name.Division.Should().Be("D");
        name.Company.Should().Be("100");
        name.Customer.Should().BeNull();
        name.IsDailyRun.Should().BeTrue();
    }

    [Fact]
    public void TryParse_FullPath_UsesOnlyTheFileName()
    {
        var ok = MspOutputFileName.TryParse(@"\\SRXAPP03\MSP-test\Output\MSP2027042120241021L100.xlsx", out var name);

        ok.Should().BeTrue();
        name!.Division.Should().Be("L");
    }

    [Fact]
    public void TryParse_CustomerRun_IsNotADailyRun()
    {
        var ok = MspOutputFileName.TryParse("MSP2027050320241103D100THERMO FISHER.xlsx", out var name);

        ok.Should().BeTrue();
        name!.Customer.Should().Be("THERMO FISHER");
        name.IsDailyRun.Should().BeFalse();
    }

    [Theory]
    [InlineData("PRD2027050320241103D100.xlsx", "PRD")]
    [InlineData("PRS2027050320241103D100.xlsx", "PRS")]
    public void TryParse_OtherMspReports_ReadsThePrefix(string file, string prefix)
    {
        MspOutputFileName.TryParse(file, out var name).Should().BeTrue();
        name!.Prefix.Should().Be(prefix);
    }

    // ---- how far ahead the run reaches ------------------------------------------------------------
    // The to date is run date + ToDateMonths from the legacy MailerConfig\*.conf (MSPMailer.php:75-83), so the file
    // name says how many months of MO starts the file holds: 6 until early Nov 2026, 12 since (verified on the live
    // MSPMelb.conf, 2026-11-18). Files with a different range are not comparable line for line.

    [Theory]
    [InlineData("MSP2027050220241102D100.xlsx", "2026-11-02", 6)]
    [InlineData("MSP2027110620241106D100.xlsx", "2026-11-06", 12)]
    [InlineData("MSP2028110620241106D100.xlsx", "2026-11-06", 24)]
    [InlineData("MSP2026103020240730D100.xlsx", "2026-07-30", 3)]
    public void MonthsAhead_IsTheWholeMonthsBetweenTheRunDateAndTheToDate(string file, string runDate, int expected)
    {
        MspOutputFileName.TryParse(file, out var name).Should().BeTrue();

        name!.MonthsAhead(DateOnly.Parse(runDate)).Should().Be(expected);
    }

    [Theory]
    [InlineData(-1)]   // a run that crossed midnight carries the day it started
    [InlineData(0)]
    [InlineData(1)]
    public void MonthsAhead_AllowsTheToDateToBeADayOff(int offsetDays)
    {
        var run = new DateOnly(2026, 11, 10);
        var file = $"MSP{run.AddMonths(12).AddDays(offsetDays):yyyyMMdd}{run.AddYears(-2):yyyyMMdd}D100.xlsx";
        MspOutputFileName.TryParse(file, out var name).Should().BeTrue();

        name!.MonthsAhead(run).Should().Be(12);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-2)]
    [InlineData(15)]
    public void MonthsAhead_IsUnknown_WhenTheToDateIsNotAWholeNumberOfMonthsAway(int offsetDays)
    {
        var run = new DateOnly(2026, 11, 10);
        var file = $"MSP{run.AddMonths(12).AddDays(offsetDays):yyyyMMdd}{run.AddYears(-2):yyyyMMdd}D100.xlsx";
        MspOutputFileName.TryParse(file, out var name).Should().BeTrue();

        name!.MonthsAhead(run).Should().BeNull();
    }

    [Theory]
    [InlineData("MSP2027030320240831D100.xlsx", "2026-08-31", 6)]    // PHP: 31 Aug + 6 months overflows to 3 Mar (Feb has 28 days)
    [InlineData("MSP2027033120240831D100.xlsx", "2026-08-31", 7)]    // 31 Aug + 7 months is 31 Mar
    public void MonthsAhead_FollowsPhpAtTheEndOfAMonth(string file, string runDate, int expected)
    {
        MspOutputFileName.TryParse(file, out var name).Should().BeTrue();

        name!.MonthsAhead(DateOnly.Parse(runDate)).Should().Be(expected);
    }

    [Fact]
    public void MonthsAhead_IsUnknown_ForAToDateBeforeTheRunDate()
    {
        MspOutputFileName.TryParse("MSP2026010120240101D100.xlsx", out var name).Should().BeTrue();

        name!.MonthsAhead(new DateOnly(2026, 11, 10)).Should().BeNull();
    }

    [Theory]
    [InlineData("PPW Horizontal - WW45_021126.xlsx")]  // the PPW mailer's files share the folder
    [InlineData("XYZ2027050320241103D100.xlsx")]       // unknown prefix
    [InlineData("MSP2027133220241103D100.xlsx")]       // not a date
    [InlineData("MSP2027050320241103D100.csv")]
    public void TryParse_NotAnMspOutputName_ReturnsFalse(string file)
    {
        MspOutputFileName.TryParse(file, out var name).Should().BeFalse();
        name.Should().BeNull();
    }
}
