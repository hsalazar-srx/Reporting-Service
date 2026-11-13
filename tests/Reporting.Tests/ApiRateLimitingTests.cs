using System.Threading.RateLimiting;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Reporting.Api;

namespace Reporting.Tests;

/// <summary>
/// The request budget. The portal is Reporting-Service's only caller, so one budget for everything meant one person's
/// Excel download (a request per 100 lines) used up the minute for every other user. The Workbench now has a budget
/// per signed-in person; everything else keeps the single general one.
/// </summary>
public sealed class ApiRateLimitingTests
{
    private const string Workbench = "/api/v1/supplychain/workbench/rows";
    private const string Other = "/api/v1/reports/run";

    private static ApiRateLimitSettings Settings(int general = 3, int workbench = 5) =>
        new(general, TimeSpan.FromMinutes(1), QueueLimit: 0, workbench);

    private static HttpContext Request(string path, string? user = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (user is not null) context.Request.Headers["X-SC-User"] = user;
        return context;
    }

    private static PartitionedRateLimiter<HttpContext> Limiter(ApiRateLimitSettings settings) =>
        PartitionedRateLimiter.Create<HttpContext, string>(context => ApiRateLimiting.PartitionFor(context, settings));

    /// <summary>How many of <paramref name="attempts"/> requests were let through.</summary>
    private static int Allowed(PartitionedRateLimiter<HttpContext> limiter, Func<HttpContext> request, int attempts) =>
        Enumerable.Range(0, attempts).Count(_ => limiter.AttemptAcquire(request()).IsAcquired);

    [Fact]
    public void Workbench_APersonGetsTheWorkbenchBudget_ThenIsRefused()
    {
        var limiter = Limiter(Settings(workbench: 5));

        Allowed(limiter, () => Request(Workbench, @"SRXGLOBAL\ana"), attempts: 9).Should().Be(5);
    }

    [Fact]
    public void Workbench_OnePersonUsingTheirBudgetDoesNotTakeAnyoneElses()
    {
        var limiter = Limiter(Settings(workbench: 5));

        Allowed(limiter, () => Request(Workbench, @"SRXGLOBAL\ana"), attempts: 9).Should().Be(5);

        Allowed(limiter, () => Request(Workbench, @"SRXGLOBAL\ben"), attempts: 9).Should().Be(5);
    }

    [Fact]
    public void Workbench_ANameInADifferentCaseIsTheSamePerson()
    {
        var limiter = Limiter(Settings(workbench: 5));

        limiter.AttemptAcquire(Request(Workbench, @"SRXGLOBAL\Ana")).IsAcquired.Should().BeTrue();

        Allowed(limiter, () => Request(Workbench, @"srxglobal\ANA "), attempts: 9).Should().Be(4);
    }

    [Fact]
    public void Workbench_WithoutAName_ShareOneBudgetRatherThanEachGettingTheirOwn()
    {
        var limiter = Limiter(Settings(workbench: 5));

        Allowed(limiter, () => Request(Workbench), attempts: 9).Should().Be(5);
        Allowed(limiter, () => Request(Workbench, "  "), attempts: 3).Should().Be(0);
    }

    [Fact]
    public void Workbench_TheWorkbenchBudgetIsNotTheGeneralOne()
    {
        var limiter = Limiter(Settings(general: 3, workbench: 5));

        Allowed(limiter, () => Request(Workbench, @"SRXGLOBAL\ana"), attempts: 9);

        Allowed(limiter, () => Request(Other), attempts: 9).Should().Be(3);   // the reports still have all of theirs
    }

    [Fact]
    public void Everything_Else_StillSharesOneGeneralBudget_WhoeverAsks()
    {
        var limiter = Limiter(Settings(general: 3));

        limiter.AttemptAcquire(Request(Other, @"SRXGLOBAL\ana")).IsAcquired.Should().BeTrue();
        limiter.AttemptAcquire(Request(Other, @"SRXGLOBAL\ben")).IsAcquired.Should().BeTrue();
        limiter.AttemptAcquire(Request(Other)).IsAcquired.Should().BeTrue();

        limiter.AttemptAcquire(Request(Other, @"SRXGLOBAL\cat")).IsAcquired.Should().BeFalse();
    }

    [Fact]
    public void Workbench_TheMatchDoesNotCareAboutTheCaseOfThePath()
    {
        var limiter = Limiter(Settings(general: 3, workbench: 5));

        Allowed(limiter, () => Request("/API/V1/SupplyChain/Workbench/summary", @"SRXGLOBAL\ana"), attempts: 9).Should().Be(5);
    }

    [Fact]
    public void ARefusal_SaysHowManySecondsToWait()
    {
        using var limiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = 1, Window = TimeSpan.FromSeconds(60), QueueLimit = 0,
        });
        limiter.AttemptAcquire().Dispose();

        var refused = limiter.AttemptAcquire();

        refused.IsAcquired.Should().BeFalse();
        int.Parse(ApiRateLimiting.RetryAfterSeconds(refused)!).Should().BeInRange(1, 60);
    }

    [Fact]
    public void ARequestLetThrough_HasNothingToWaitFor()
    {
        using var limiter = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
        {
            PermitLimit = 1, Window = TimeSpan.FromSeconds(60), QueueLimit = 0,
        });

        ApiRateLimiting.RetryAfterSeconds(limiter.AttemptAcquire()).Should().BeNull();
    }

    [Fact]
    public void Settings_AreReadFromConfiguration_WithTheWorkbenchBudgetAFewTimesTheGeneralOne()
    {
        var empty = ApiRateLimitSettings.From(new ConfigurationBuilder().Build());
        empty.Should().Be(new ApiRateLimitSettings(60, TimeSpan.FromSeconds(60), 0, 300));

        var configured = ApiRateLimitSettings.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimiting:PermitLimit"] = "120",
            ["RateLimiting:WindowSeconds"] = "30",
            ["RateLimiting:QueueLimit"] = "2",
            ["RateLimiting:WorkbenchPermitLimit"] = "500",
        }).Build());
        configured.Should().Be(new ApiRateLimitSettings(120, TimeSpan.FromSeconds(30), 2, 500));
    }
}
