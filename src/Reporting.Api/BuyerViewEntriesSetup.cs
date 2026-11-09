using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Startup wiring for the Supply Chain buyer view entry API (PATCH entry, GET categories).
/// Active only when <c>BuyerViewSync:DatabasePath</c> is set: without it nothing is registered and the
/// endpoints answer 503 BUYER_VIEW_NOT_CONFIGURED. The daily sync has its own switch
/// (<c>BuyerViewSync:Enabled</c>); the entry API does not depend on it.
/// </summary>
public static class BuyerViewEntriesSetup
{
    /// <summary>
    /// Registers the store, the rules and the entry service. Refuses a configuration without an OK category
    /// at startup, rather than letting every line quietly read NG later.
    /// </summary>
    public static IServiceCollection AddBuyerViewEntries(this IServiceCollection services, IConfiguration configuration)
    {
        var databasePath = configuration[$"{BuyerViewSyncOptions.SectionName}:DatabasePath"];
        if (string.IsNullOrWhiteSpace(databasePath)) return services;

        var rules = (configuration.GetSection(SupplyChainRules.SectionName).Get<SupplyChainRules>()
                     ?? new SupplyChainRules()).Validated();
        var store = new BuyerViewStore(databasePath);

        services.AddSingleton(rules);
        services.AddSingleton(store);
        services.AddSingleton(new LineEntryService(store, rules));
        return services;
    }

    /// <summary>
    /// Creates the tables and loads the default Category menu into an empty one. Safe on every start.
    /// A database that cannot be opened is logged, not fatal: the rest of the service still works.
    /// </summary>
    public static void InitialiseBuyerViewEntries(this IServiceProvider services)
    {
        var store = services.GetService<BuyerViewStore>();
        if (store is null) return;

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("BuyerViewEntries");
        try
        {
            store.EnsureSchema();
            store.SeedCategories(CategoryMenu.Default);
            logger.LogInformation("Buyer view entry API ready ({Categories} categories on the menu)",
                store.GetCategories().Count);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Buyer view database could not be prepared; entry endpoints will fail until it can");
        }
    }
}
