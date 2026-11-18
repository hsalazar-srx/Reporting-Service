using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Api.Controllers;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// POST workbench/backfill: an operator's call (API key), never proxied by SM-Portal. It defaults to a dry run so
/// nothing is written by accident, says what it did day by day, and refuses what makes no sense.
/// </summary>
public sealed class WorkbenchBackfillControllerTests
{
    private static readonly BackfillReport Report = new("D", new DateOnly(2026, 5, 18), new DateOnly(2026, 11, 15), DryRun: true,
        [new BackfillDay(new DateOnly(2026, 11, 13), "MSP2027111320241113D100.xlsx", BackfillDay.WouldWrite, 4200, 12, null, RangeMonths: 12)],
        AlreadyHadFigures: 1, Remaining: 80);

    private readonly List<(string Division, int Weeks, bool DryRun, int MaxFiles)> _calls = [];
    private Func<BackfillReport> _outcome = () => Report;

    private WorkbenchController Controller(bool configured = true)
    {
        var sync = new WorkbenchSyncService(new WorkbenchSyncOptions(), () => [], TimeProvider.System,
            NullLogger<WorkbenchSyncService>.Instance);
        var backfill = configured
            ? new DailyCountBackfillService((division, weeks, dryRun, maxFiles) =>
            {
                _calls.Add((division, weeks, dryRun, maxFiles));
                return _outcome();
            })
            : null;
        return new WorkbenchController(sync, NullLogger<WorkbenchController>.Instance, backfill)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { TraceIdentifier = "trace-1" } },
        };
    }

    private static ObjectResult Result(IActionResult result, int status)
    {
        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(status);
        return objectResult;
    }

    private static string Code(ObjectResult result) => result.Value.Should().BeOfType<ErrorResponse>().Subject.Code;

    [Fact]
    public async Task Backfill_WithNothingAsked_IsADryRunOfTheDefaults()
    {
        var result = await Controller().Backfill();

        Result(result, 200);
        _calls.Should().Equal(("D", DailyCountBackfill.DefaultWeeks, true, DailyCountBackfill.DefaultMaxFiles));
    }

    [Fact]
    public async Task Backfill_PassesWhatWasAsked_AndReturnsWhatItDid()
    {
        var result = Result(await Controller().Backfill(division: "L", weeks: 8, dryRun: false, maxFiles: 5), 200);

        _calls.Should().Equal(("L", 8, false, 5));
        var body = result.Value!;
        Prop(body, "division").Should().Be("D");
        Prop(body, "dryRun").Should().Be(true);
        Prop(body, "alreadyHadFigures").Should().Be(1);
        Prop(body, "remaining").Should().Be(80);
        var days = ((System.Collections.IEnumerable)Prop(body, "days")!).Cast<object>().ToList();
        days.Should().ContainSingle();
        Prop(days[0], "outcome").Should().Be(BackfillDay.WouldWrite);
        Prop(days[0], "openLines").Should().Be(4200);
        Prop(days[0], "rangeMonths").Should().Be(12);
    }

    [Fact]
    public async Task Backfill_NotConfigured_Is503()
    {
        var result = await Controller(configured: false).Backfill();

        Code(Result(result, 503)).Should().Be("WORKBENCH_NOT_CONFIGURED");
    }

    [Theory]
    [InlineData(typeof(ArgumentOutOfRangeException))]
    [InlineData(typeof(ArgumentException))]
    public async Task Backfill_ARequestThatMakesNoSense_Is400WithTheReason(Type exception)
    {
        var controller = Controller();
        _outcome = () => throw (Exception)Activator.CreateInstance(exception, "Weeks must be 1 to 52.")!;

        var result = Result(await controller.Backfill(weeks: 99), 400);

        Code(result).Should().Be("INVALID_REQUEST");
        result.Value.Should().BeOfType<ErrorResponse>().Which.Message.Should().Contain("Weeks must be 1 to 52.");
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    public async Task Backfill_AnUnreadableOutputFolder_Is503_NotAServerError(Type exception)
    {
        var controller = Controller();
        _outcome = () => throw (Exception)Activator.CreateInstance(exception, "The network path was not found.")!;

        var result = Result(await controller.Backfill(), 503);

        Code(result).Should().Be("MSP_OUTPUT_UNREACHABLE");
    }

    [Fact]
    public async Task Backfill_WhileAnotherIsRunning_Is409_AndDoesNotStartASecond()
    {
        var entered = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var service = new DailyCountBackfillService((_, _, _, _) =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return Report;
        });
        var sync = new WorkbenchSyncService(new WorkbenchSyncOptions(), () => [], TimeProvider.System,
            NullLogger<WorkbenchSyncService>.Instance);
        WorkbenchController Make() => new(sync, NullLogger<WorkbenchController>.Instance, service)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var first = Task.Run(() => Make().Backfill());
        entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        var second = await Make().Backfill();
        release.Set();

        Code(Result(second, 409)).Should().Be("BACKFILL_RUNNING");
        Result(await first, 200);
    }

    private static object? Prop(object value, string name) =>
        value.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)?.GetValue(value);
}
