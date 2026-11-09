using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reporting.Api.Controllers;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>Startup wiring for the buyer view entry API (Program.cs calls these two methods).</summary>
public sealed class BuyerViewEntriesSetupTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"buyerview-setup-{Guid.NewGuid():N}.db");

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
        services.AddBuyerViewEntries(config);
        return services.BuildServiceProvider();
    }

    private Dictionary<string, string?> Configured() => new()
    {
        ["BuyerViewSync:DatabasePath"] = _db,
        ["SupplyChainRules:OkCategory"] = "Received",
        ["SupplyChainRules:NoEtaStatuses:0"] = "20",
        ["SupplyChainRules:ManagerOnlyBuyerCodes:0"] = "PRGMGRD01",
    };

    private static BuyerViewEntriesController CreateController(IServiceProvider services)
    {
        // The way MVC builds a controller: constructor arguments come from the container.
        var controller = ActivatorUtilities.CreateInstance<BuyerViewEntriesController>(services);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        return controller;
    }

    [Fact]
    public void WithADatabasePath_TheControllerGetsTheStoreAndService_AndTheMenuIsSeeded()
    {
        using var services = Build(Configured());
        services.InitialiseBuyerViewEntries();

        var result = CreateController(services).Categories();

        var menu = result.Should().BeAssignableTo<ObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<CategoryDto>>().Subject;
        menu.Should().HaveCount(19);
        menu.Select(c => c.Name).Should().Contain("Received");
    }

    [Fact]
    public void Initialising_TwiceKeepsOneCopyOfTheMenu_AndAManagersRetiredEntry()
    {
        using var services = Build(Configured());
        services.InitialiseBuyerViewEntries();
        services.GetRequiredService<BuyerViewStore>().RetireCategory("Expediting");

        services.InitialiseBuyerViewEntries();   // a restart

        var store = services.GetRequiredService<BuyerViewStore>();
        store.GetCategories(includeRetired: true).Should().HaveCount(19);
        store.GetCategories().Select(c => c.Name).Should().NotContain("Expediting");
    }

    [Fact]
    public void WithoutADatabasePath_NothingIsRegistered_AndTheEndpointsAnswer503()
    {
        using var services = Build(new Dictionary<string, string?> { ["BuyerViewSync:DatabasePath"] = "" });
        services.InitialiseBuyerViewEntries();   // must not throw

        services.GetService<BuyerViewStore>().Should().BeNull();
        var result = CreateController(services).Categories();
        result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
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

    [Fact]
    public void ADatabasePathWithoutRules_IsRefusedAtStartup()
    {
        var settings = new Dictionary<string, string?> { ["BuyerViewSync:DatabasePath"] = _db };

        var act = () => Build(settings);

        act.Should().Throw<InvalidOperationException>().WithMessage("*OkCategory*");
    }

    [Fact]
    public void ADatabaseThatCannotBeOpened_IsLoggedNotFatal()
    {
        var settings = Configured();
        settings["BuyerViewSync:DatabasePath"] = Path.Combine(Path.GetTempPath(), $"no-such-folder-{Guid.NewGuid():N}", "x.db");
        using var services = Build(settings);

        var act = () => services.InitialiseBuyerViewEntries();

        act.Should().NotThrow();
    }
}
