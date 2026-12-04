using Reporting.Infrastructure.Domains.SupplyChain.Workbench;
using Reporting.Infrastructure.Pipeline;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Startup wiring for the Supply Chain Workbench API (PATCH entry, GET categories, GET rows, GET summary, GET trend).
/// Active only when <c>WorkbenchSync:DatabasePath</c> is set: without it nothing is registered and the
/// endpoints answer 503 WORKBENCH_NOT_CONFIGURED. The daily sync has its own switch
/// (<c>WorkbenchSync:Enabled</c>); the entry API does not depend on it.
/// </summary>
public static class WorkbenchEntriesSetup
{
    /// <summary>
    /// Registers the store, the rules and the entry service. Refuses a configuration without an OK category
    /// at startup, rather than letting every line quietly read NG later.
    /// </summary>
    public static IServiceCollection AddWorkbenchEntries(this IServiceCollection services, IConfiguration configuration)
    {
        var databasePath = configuration[$"{WorkbenchSyncOptions.SectionName}:DatabasePath"];
        if (string.IsNullOrWhiteSpace(databasePath)) return services;

        var rules = (configuration.GetSection(SupplyChainRules.SectionName).Get<SupplyChainRules>()
                     ?? new SupplyChainRules()).Validated();
        var store = new WorkbenchStore(databasePath);

        services.AddSingleton(rules);
        services.AddSingleton(store);
        services.AddSingleton(new LineEntryService(store, rules));
        services.AddSingleton(new FeedbackService(store));
        AddRows(services, configuration, store, rules);
        return services;
    }

    /// <summary>
    /// The rows list: stored lines joined with what MOVEX says now. The MOVEX read goes through a short cache
    /// shared by everyone. Without a DB2 connection the read answers "not configured" and the rows come back
    /// marked unavailable; bad schemas or live-read settings are refused at startup.
    /// </summary>
    private static void AddRows(
        IServiceCollection services, IConfiguration configuration, WorkbenchStore store, SupplyChainRules rules)
    {
        var live = (configuration.GetSection(WorkbenchLiveReadOptions.SectionName).Get<WorkbenchLiveReadOptions>()
                    ?? new WorkbenchLiveReadOptions()).Validated();
        var connectionString = configuration["DataSources:Db2:ConnectionString"];
        var schemas = configuration.GetSection("DataSources:Db2:CompanySchemas").Get<Dictionary<string, string>>() ?? [];
        var company = configuration[$"{WorkbenchSyncOptions.SectionName}:Company"] ?? "100";

        // Built here so a bad schema fails at startup, not on the first request.
        var companySchemas = string.IsNullOrWhiteSpace(connectionString) || schemas.Count == 0
            ? null
            : new CompanySchemas(schemas, configuration["DataSources:Db2:DefaultCompany"] ?? company);

        services.AddSingleton(live);
        services.AddSingleton<ILivePoLineSource>(sp =>
        {
            ILivePoLineSource inner = companySchemas is null
                ? new UnconfiguredLivePoLineSource()
                : new LivePoLineSource(connectionString!, companySchemas, live.CommandTimeoutSeconds,
                    sp.GetRequiredService<ILogger<LivePoLineSource>>());
            return new CachedLivePoLineSource(inner, TimeSpan.FromSeconds(live.CacheSeconds));
        });
        services.AddSingleton(sp => new WorkbenchRowsService(store, sp.GetRequiredService<ILivePoLineSource>(),
            new OkNgPolicy(rules), company, sp.GetRequiredService<ILogger<WorkbenchRowsService>>(),
            poActions: sp.GetRequiredService<PoActionsService>()));
        services.AddSingleton(sp => new WorkbenchSummaryService(sp.GetRequiredService<WorkbenchRowsService>()));
        services.AddSingleton(sp => new DailyCountService(store, sp.GetRequiredService<WorkbenchSummaryService>(),
            TimeProvider.System, sp.GetRequiredService<ILogger<DailyCountService>>()));

        AddLiveRowTypes(services, configuration, store, live, connectionString, companySchemas, company);
    }

    /// <summary>
    /// The live row types: PPW planned buys and open PO actions, read from MOVEX per division and kept for the live
    /// read's cache window. Without DB2 they answer "MOVEX unavailable". A bad PlannedBuys section is refused here.
    /// </summary>
    private static void AddLiveRowTypes(IServiceCollection services, IConfiguration configuration, WorkbenchStore store,
        WorkbenchLiveReadOptions live, string? connectionString, CompanySchemas? companySchemas, string company)
    {
        var plannedBuys = (configuration.GetSection(PlannedBuysOptions.SectionName).Get<PlannedBuysOptions>()
                           ?? new PlannedBuysOptions()).Validated();
        services.AddSingleton(plannedBuys);

        var window = TimeSpan.FromSeconds(live.CacheSeconds);
        var reader = companySchemas is null ? null : new Db2LiveReader(connectionString!, live.CommandTimeoutSeconds);
        var unconfigured = new UnconfiguredWorkbenchLiveSource();

        services.AddSingleton<IPlannedBuySource>(sp => reader is null
            ? unconfigured
            : new Db2PlannedBuySource(reader, companySchemas!, new LiveDivisionCache<PlannedBuySnapshot>(window),
                sp.GetRequiredService<ILogger<Db2PlannedBuySource>>()));
        services.AddSingleton<IPoActionSource>(sp => reader is null
            ? unconfigured
            : new Db2PoActionSource(reader, companySchemas!, new LiveDivisionCache<IReadOnlyList<PoAction>>(window),
                sp.GetRequiredService<ILogger<Db2PoActionSource>>()));

        services.AddSingleton(sp => new PlannedBuysService(store, sp.GetRequiredService<IPlannedBuySource>(), plannedBuys,
            company, sp.GetRequiredService<ILogger<PlannedBuysService>>()));
        services.AddSingleton(sp => new PoActionsService(store, sp.GetRequiredService<IPoActionSource>(), company,
            sp.GetRequiredService<ILogger<PoActionsService>>()));
    }

    /// <summary>
    /// Creates the tables and loads the default Category menu into an empty one. Safe on every start.
    /// A database that cannot be opened is logged, not fatal: the rest of the service still works.
    /// </summary>
    public static void InitialiseWorkbenchEntries(this IServiceProvider services)
    {
        var store = services.GetService<WorkbenchStore>();
        if (store is null) return;

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("WorkbenchEntries");
        try
        {
            store.EnsureSchema();
            store.SeedCategories(CategoryMenu.Default);
            // Notes written on the Open PO actions tab follow their PO line onto the MSP line that names it (two tabs,
            // 2026-12-04). Each sync carries them too; this covers the lines already linked on the day of the upgrade.
            var carried = store.CarryPoNotesToMspLines(DateTime.UtcNow);
            logger.LogInformation("Workbench entry API ready ({Categories} categories on the menu, {Carried} PO notes carried to MSP lines)",
                store.GetCategories().Count, carried);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Workbench database could not be prepared; entry endpoints will fail until it can");
        }
    }
}
