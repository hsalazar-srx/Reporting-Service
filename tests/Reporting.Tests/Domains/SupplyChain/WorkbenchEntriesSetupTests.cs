using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reporting.Api.Controllers;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>Startup wiring for the Workbench entry API (Program.cs calls these two methods).</summary>
public sealed class WorkbenchEntriesSetupTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"workbench-setup-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        foreach (var file in new[] { _db, _db + "-wal", _db + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkbenchEntries(config);
        return services.BuildServiceProvider();
    }

    private Dictionary<string, string?> Configured() => new()
    {
        ["WorkbenchSync:DatabasePath"] = _db,
        ["SupplyChainRules:OkCategory"] = "Received",
        ["SupplyChainRules:NoEtaStatuses:0"] = "20",
        ["SupplyChainRules:ManagerOnlyBuyerCodes:0"] = "PRGMGRD01",
    };

    private static WorkbenchEntriesController CreateController(IServiceProvider services)
    {
        // The way MVC builds a controller: constructor arguments come from the container.
        var controller = ActivatorUtilities.CreateInstance<WorkbenchEntriesController>(services);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    [Fact]
    public void WithADatabasePath_TheControllerGetsTheStoreAndService_AndTheMenuIsSeeded()
    {
        using var services = Build(Configured());
        services.InitialiseWorkbenchEntries();

        var result = CreateController(services).Categories();

        var menu = result.Should().BeAssignableTo<ObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<CategoryDto>>().Subject;
        menu.Should().HaveCount(CategoryMenu.Default.Count);
        menu.Select(c => c.Name).Should().Contain("Received");
    }

    [Fact]
    public void Initialising_TwiceKeepsOneCopyOfTheMenu_AndAManagersRetiredEntry()
    {
        using var services = Build(Configured());
        services.InitialiseWorkbenchEntries();
        services.GetRequiredService<WorkbenchStore>().RetireCategory("Expediting");

        services.InitialiseWorkbenchEntries();   // a restart

        var store = services.GetRequiredService<WorkbenchStore>();
        store.GetCategories(includeRetired: true).Should().HaveCount(CategoryMenu.Default.Count);
        store.GetCategories().Select(c => c.Name).Should().NotContain("Expediting");
    }

    [Fact]
    public void WithoutADatabasePath_NothingIsRegistered_AndTheEndpointsAnswer503()
    {
        using var services = Build(new Dictionary<string, string?> { ["WorkbenchSync:DatabasePath"] = "" });
        services.InitialiseWorkbenchEntries();   // must not throw

        services.GetService<WorkbenchStore>().Should().BeNull();
        var result = CreateController(services).Categories();
        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
    }

    [Fact]
    public async Task TheLiveRowTypes_AreRegistered_AndWithoutDb2AnswerMovexUnavailable()
    {
        var settings = Configured();
        settings["PlannedBuys:WindowDays:D"] = "14";
        using var services = Build(settings);
        services.InitialiseWorkbenchEntries();

        services.GetRequiredService<PlannedBuysOptions>().WindowDaysFor("D").Should().Be(14);
        var controller = ActivatorUtilities.CreateInstance<WorkbenchLiveRowsController>(services);
        var http = new DefaultHttpContext();
        http.Request.Headers[SupplyChainCaller.UserHeader] = @"SRXGLOBAL\amanager";
        http.Request.Headers[SupplyChainCaller.RoleHeader] = "manager";
        controller.ControllerContext = new ControllerContext { HttpContext = http };

        var buys = await controller.PlannedBuys(new PlannedBuysRequest { Division = "D" });
        var actions = await controller.PoActions(new PoActionsRequest { Division = "D" });

        buys.Should().BeAssignableTo<ObjectResult>().Which.Value.Should().BeOfType<PlannedBuysResponse>()
            .Which.LiveAvailable.Should().BeFalse();
        actions.Should().BeAssignableTo<ObjectResult>().Which.Value.Should().BeOfType<PoActionsResponse>()
            .Which.LiveAvailable.Should().BeFalse();
    }

    [Fact]
    public void ABadPlannedBuysSection_IsRefusedAtStartup()
    {
        var settings = Configured();
        settings["PlannedBuys:WindowDays:D"] = "0";

        var act = () => Build(settings);

        act.Should().Throw<InvalidOperationException>().WithMessage("*PlannedBuys*");
    }

    [Fact]
    public void RulesAreBoundFromConfiguration()
    {
        using var services = Build(Configured());

        var rules = services.GetRequiredService<SupplyChainRules>();

        rules.OkCategory.Should().Be("Received");
        rules.NoEtaStatuses.Should().Equal("20");
        rules.ManagerOnlyBuyerCodes.Should().Equal("PRGMGRD01");
    }

    // ---- the rows endpoint's live MOVEX read ------------------------------------------------

    private Dictionary<string, string?> WithMovex()
    {
        var settings = Configured();
        settings["DataSources:Db2:ConnectionString"] = "DSN=none";
        settings["DataSources:Db2:CompanySchemas:100"] = "MVXCDTA";
        settings["DataSources:Db2:DefaultCompany"] = "100";
        return settings;
    }

    [Fact]
    public void WithADatabasePath_TheRowsServiceIsRegistered_ReadingMovexThroughTheCache()
    {
        using var services = Build(WithMovex());

        services.GetRequiredService<WorkbenchRowsService>().Should().NotBeNull();
        services.GetRequiredService<ILivePoLineSource>().Should().BeOfType<CachedLivePoLineSource>();
        services.GetRequiredService<ILivePoLineSource>().Should().BeSameAs(services.GetRequiredService<ILivePoLineSource>());
    }

    [Fact]
    public async Task TheRowsEndpoint_IsServed_NotAnswered503()
    {
        using var services = Build(WithMovex());
        services.InitialiseWorkbenchEntries();
        var controller = CreateController(services);
        controller.Request.Headers[SupplyChainCaller.UserHeader] = @"SRXGLOBAL\amanager";
        controller.Request.Headers[SupplyChainCaller.RoleHeader] = "manager";

        var result = await controller.Rows(new RowsRequest { Division = "D" });

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task TheSummaryEndpoint_IsServed_NotAnswered503()
    {
        using var services = Build(WithMovex());
        services.InitialiseWorkbenchEntries();
        var controller = CreateController(services);
        controller.Request.Headers[SupplyChainCaller.UserHeader] = @"SRXGLOBAL\amanager";
        controller.Request.Headers[SupplyChainCaller.RoleHeader] = "manager";

        var result = await controller.Summary(new SummaryRequest { Division = "D" });

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task TheTrendEndpoint_IsServed_AndTheDailyCountServiceIsRegistered()
    {
        using var services = Build(WithMovex());
        services.InitialiseWorkbenchEntries();
        services.GetRequiredService<DailyCountService>().Should().NotBeNull();
        var controller = CreateController(services);
        controller.Request.Headers[SupplyChainCaller.UserHeader] = @"SRXGLOBAL\amanager";
        controller.Request.Headers[SupplyChainCaller.RoleHeader] = "manager";

        var result = await controller.Trend(new TrendRequest { Division = "D" });

        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
    }

    [Fact]
    public void LiveReadSettings_HaveDefaults_AndAreBoundFromConfiguration()
    {
        using var defaults = Build(WithMovex());
        defaults.GetRequiredService<WorkbenchLiveReadOptions>().Should()
            .BeEquivalentTo(new WorkbenchLiveReadOptions { CacheSeconds = 60, CommandTimeoutSeconds = 30 });

        var settings = WithMovex();
        settings["WorkbenchLiveRead:CacheSeconds"] = "20";
        settings["WorkbenchLiveRead:CommandTimeoutSeconds"] = "15";
        using var configured = Build(settings);
        var options = configured.GetRequiredService<WorkbenchLiveReadOptions>();
        (options.CacheSeconds, options.CommandTimeoutSeconds).Should().Be((20, 15));
    }

    [Theory]
    [InlineData("WorkbenchLiveRead:CacheSeconds", "-1")]
    [InlineData("WorkbenchLiveRead:CommandTimeoutSeconds", "0")]   // 0 would mean "wait forever"
    public void LiveReadSettingsOutOfRange_AreRefusedAtStartup(string key, string value)
    {
        var settings = WithMovex();
        settings[key] = value;

        var act = () => Build(settings);

        act.Should().Throw<InvalidOperationException>().WithMessage($"*{key.Split(':')[1]}*");
    }

    [Fact]
    public async Task WithoutADb2Connection_TheRowsStillWork_AndMovexIsReportedUnavailable()
    {
        using var services = Build(Configured());   // no DataSources:Db2 at all
        services.InitialiseWorkbenchEntries();

        var act = async () => await services.GetRequiredService<ILivePoLineSource>()
            .GetAsync("100", [new PoLineRef("5308890", 1, 1)]);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*DataSources:Db2*");
        services.GetRequiredService<WorkbenchRowsService>().Should().NotBeNull();
    }

    [Fact]
    public void ADatabasePathWithoutRules_IsRefusedAtStartup()
    {
        var settings = new Dictionary<string, string?> { ["WorkbenchSync:DatabasePath"] = _db };

        var act = () => Build(settings);

        act.Should().Throw<InvalidOperationException>().WithMessage("*OkCategory*");
    }

    [Fact]
    public void ADatabaseThatCannotBeOpened_IsLoggedNotFatal()
    {
        var settings = Configured();
        settings["WorkbenchSync:DatabasePath"] = Path.Combine(Path.GetTempPath(), $"no-such-folder-{Guid.NewGuid():N}", "x.db");
        using var services = Build(settings);

        var act = () => services.InitialiseWorkbenchEntries();

        act.Should().NotThrow();
    }
}
