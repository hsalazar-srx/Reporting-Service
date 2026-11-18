using System.Reflection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.OpenApi.Models;
using Reporting.Api;
using Reporting.Api.Middleware;
using Reporting.Core.Catalog;
using Reporting.Core.Pipeline;
using Reporting.Infrastructure.Catalog;
using Reporting.Infrastructure.Domains.CostManagement;
using Reporting.Infrastructure.Domains.Finance;
using Reporting.Infrastructure.Domains.InventoryManagement;
using Reporting.Infrastructure.Domains.SupplyChain;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;
using Reporting.Infrastructure.ExchangeRate;
using Reporting.Infrastructure.Pipeline;
using Reporting.Infrastructure.Renderers;
using ExcelRenderer = Reporting.Infrastructure.Renderers.ExcelRenderer;
using PdfRenderer = Reporting.Infrastructure.Renderers.PdfRenderer;
using Serilog;

// Bootstrap logger — captures startup failures before Serilog is configured from appsettings
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // ── Server secrets file (Production) ─────────────────────────────────────────
    // Secrets are stored in a protected JSON file OUTSIDE the deployment folder.
    // Path is configurable via REPORTING_SECRETS_PATH env var (set in web.config).
    // Default: C:\ProgramData\Scanfil\Reporting\secrets.json
    //
    // Security: NTFS ACLs grant Read to "IIS AppPool\ReportingAPI" only.
    // The file is never in the deployment folder — survives app redeployments.
    //
    // Upgrade path: Replace this block with AddAzureKeyVault() when KV is provisioned (ADR-006).
    //
    // Setup: Run scripts\Setup-ServerSecrets.ps1 on SRXWEBAPP1 to create the file and ACLs.
    var secretsFilePath = builder.Configuration["REPORTING_SECRETS_PATH"]
        ?? @"C:\ProgramData\Scanfil\Reporting\secrets.json";

    if (File.Exists(secretsFilePath))
    {
        builder.Configuration.AddJsonFile(secretsFilePath, optional: false, reloadOnChange: false);
        Log.Information("Loaded secrets from protected file: {Path}", secretsFilePath);
    }
    else if (!builder.Environment.IsDevelopment())
    {
        Log.Warning(
            "Secrets file not found at {Path}. " +
            "API keys and connection strings may be missing. " +
            "Run scripts\\Setup-ServerSecrets.ps1 on this server.",
            secretsFilePath);
    }

    // ── Logging ──────────────────────────────────────────────────────────────────
    // Reads from "Serilog" config section; enriches with CorrelationId for request tracing
    builder.Host.UseSerilog((context, services, configuration) =>
        configuration
            .ReadFrom.Configuration(context.Configuration)
            .ReadFrom.Services(services)
            .Enrich.WithCorrelationId());

    // ── API Key options ───────────────────────────────────────────────────────────
    // Bound from "ApiKeys" section; actual values from User Secrets (dev) / Azure Key Vault (prod)
    builder.Services.Configure<ApiKeyOptions>(
        builder.Configuration.GetSection("ApiKeys"));

    // ── Report catalog ────────────────────────────────────────────────────────────
    // Singleton with background reload and last-known-good fallback (Gap 6 mitigation)
    builder.Services.AddSingleton<JsonReportCatalogProvider>(sp =>
    {
        var logger = sp.GetRequiredService<ILogger<JsonReportCatalogProvider>>();
        var env = sp.GetRequiredService<IHostEnvironment>();

        var catalogRelativePath = builder.Configuration["Catalog:Path"]
            ?? "config/report-catalog.json";

        var catalogPath = Path.IsPathRooted(catalogRelativePath)
            ? catalogRelativePath
            : Path.GetFullPath(catalogRelativePath, env.ContentRootPath);

        var reloadInterval = TimeSpan.FromSeconds(
            builder.Configuration.GetValue<int>("Catalog:ReloadIntervalSeconds", 300));

        return new JsonReportCatalogProvider(catalogPath, reloadInterval, logger);
    });
    builder.Services.AddSingleton<IReportCatalogProvider>(
        sp => sp.GetRequiredService<JsonReportCatalogProvider>());

    // ── Exchange Rate Sync ────────────────────────────────────────────────────────
    // Fetches daily SPOT rates from RBA and writes to mvxcdta.CCURRA.
    // Provides GET /api/v1/exchange-rates/{currency}/{date} via ExchangeRateController.
    builder.Services.Configure<ExchangeRateSyncOptions>(
        builder.Configuration.GetSection(ExchangeRateSyncOptions.SectionName));
    builder.Services.Configure<Db2ExchangeRateOptions>(
        builder.Configuration.GetSection(Db2ExchangeRateOptions.SectionName));

    builder.Services.AddSingleton<RbaApiClient>();
    builder.Services.AddTransient<Db2ExchangeRateWriter>();
    builder.Services.AddScoped<Db2ExchangeRateReader>();

    builder.Services.AddSingleton<ExchangeRateSyncService>(sp =>
        new ExchangeRateSyncService(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ExchangeRateSyncOptions>>(),
            sp.GetRequiredService<RbaApiClient>(),
            () => sp.GetRequiredService<Db2ExchangeRateWriter>(),
            sp.GetRequiredService<ILogger<ExchangeRateSyncService>>()));

    // ── Supply Chain Workbench sync ──────────────────────────────────────────────
    // Reads the legacy MSP's daily output files (SRXAPP03, read-only) into the Workbench's
    // SQLite file — the only thing this service writes. Off unless WorkbenchSync:Enabled=true.
    var workbenchOptions = builder.Configuration.GetSection(WorkbenchSyncOptions.SectionName)
        .Get<WorkbenchSyncOptions>() ?? new WorkbenchSyncOptions();
    builder.Services.AddSingleton(workbenchOptions);
    builder.Services.AddSingleton(sp => new WorkbenchSyncService(
        workbenchOptions,
        () =>
        {
            // SRXAPP03 is in the untrusted CORP domain: connect as its read-only account for the run.
            using var share = NetworkShareConnection.Open(
                workbenchOptions.OutputFolder, workbenchOptions.ShareUser, workbenchOptions.SharePassword);
            return new WorkbenchSync(
                workbenchOptions,
                new WorkbenchStore(workbenchOptions.DatabasePath),
                WorkbenchSync.ListFolder,
                MspOutputReader.Read,
                TimeProvider.System,
                sp.GetRequiredService<ILogger<WorkbenchSync>>()).Run();
        },
        TimeProvider.System,
        sp.GetRequiredService<ILogger<WorkbenchSyncService>>(),
        // After each sync, the day's figures for the Dashboard trend (registered when DatabasePath is set).
        sp.GetService<DailyCountService>() is { } dailyCounts ? dailyCounts.AfterSyncAsync : null));

    // The entry API (PATCH entry, GET categories) over the same SQLite file. Active when DatabasePath is set.
    builder.Services.AddWorkbenchEntries(builder.Configuration);

    // Trend backfill (POST workbench/backfill): needs the database and the MSP Output folder. Connects to the
    // share per call, as the sync does. Not registered without both, and the endpoint then answers 503.
    if (!string.IsNullOrWhiteSpace(workbenchOptions.DatabasePath) && !string.IsNullOrWhiteSpace(workbenchOptions.OutputFolder))
    {
        builder.Services.AddSingleton(sp => new DailyCountBackfillService((division, weeks, dryRun, maxFiles) =>
        {
            using var share = NetworkShareConnection.Open(
                workbenchOptions.OutputFolder, workbenchOptions.ShareUser, workbenchOptions.SharePassword);
            return new DailyCountBackfill(
                workbenchOptions,
                sp.GetRequiredService<WorkbenchStore>(),
                new OkNgPolicy(sp.GetRequiredService<SupplyChainRules>()),
                WorkbenchSync.ListFolder,
                MspOutputReader.Read,
                TimeProvider.System,
                sp.GetRequiredService<ILogger<DailyCountBackfill>>()).Run(division, weeks, dryRun, maxFiles);
        }));
    }

    // ── Report pipeline ───────────────────────────────────────────────────────────
    // Data fetchers — one per report ID
    var db2ConnStr = builder.Configuration["DataSources:Db2:ConnectionString"] ?? string.Empty;
    var db2Schema = builder.Configuration["DataSources:Db2:Schema"] ?? "mvxcdta";
    var db2Timeout = builder.Configuration.GetValue<int>("DataSources:Db2:DefaultTimeoutSeconds", 300);

    builder.Services.AddSingleton<IDataFetcher>(sp =>
        new AverageCostFetcher(db2ConnStr, db2Schema, db2Timeout,
            sp.GetRequiredService<ILogger<AverageCostFetcher>>()));
    builder.Services.AddSingleton<IDataFetcher>(sp =>
        new WacHistoryFetcher(db2ConnStr, db2Schema, db2Timeout,
            sp.GetRequiredService<ILogger<WacHistoryFetcher>>()));
    builder.Services.AddSingleton<IDataFetcher>(sp =>
        new CostVarianceFetcher(db2ConnStr, db2Schema, db2Timeout,
            sp.GetRequiredService<ILogger<CostVarianceFetcher>>()));

    // Inventory List resolves its schema per company (CONO 100 = MVXCDTA, 300 = MVXC300);
    // the default company is per environment — 100 in appsettings.json (Production and UAT: report
    // users need live data), 300 in Development.
    var db2CompanySchemas = builder.Configuration.GetSection("DataSources:Db2:CompanySchemas")
        .Get<Dictionary<string, string>>() ?? [];
    var db2DefaultCompany = builder.Configuration["DataSources:Db2:DefaultCompany"] ?? "100";

    builder.Services.AddSingleton<IDataFetcher>(sp =>
        new ItemListFetcher(db2ConnStr, db2CompanySchemas, db2DefaultCompany, db2Timeout,
            sp.GetRequiredService<ILogger<ItemListFetcher>>()));

    // Inventory Valuation: where CCURRA rates are read from comes from config; the rates themselves
    // (spot and book) are always read from CCURRA at run time.
    var valuationOptions = builder.Configuration.GetSection(InventoryValuationOptions.SectionName)
        .Get<InventoryValuationOptions>() ?? new InventoryValuationOptions();
    builder.Services.AddSingleton<IDataFetcher>(sp =>
        new InventoryValuationFetcher(db2ConnStr, db2CompanySchemas, db2DefaultCompany, valuationOptions,
            db2Timeout, sp.GetRequiredService<ILogger<InventoryValuationFetcher>>()));

    // POs issued by buyer (Supply Chain): per-company schema, like the reports above.
    builder.Services.AddSingleton<IDataFetcher>(sp =>
        new PoIssuedByBuyerFetcher(db2ConnStr, db2CompanySchemas, db2DefaultCompany, db2Timeout,
            sp.GetRequiredService<ILogger<PoIssuedByBuyerFetcher>>()));

    // Transformers
    builder.Services.AddSingleton<ITransformer, CostManagementTransformer>();

    // Renderers
    builder.Services.AddSingleton<IRenderer, JsonRenderer>();
    builder.Services.AddSingleton<IRenderer, ExcelRenderer>();
    builder.Services.AddSingleton<IRenderer, PdfRenderer>();

    // Pipeline orchestrator
    builder.Services.AddSingleton<IParameterValidator, ParameterValidator>();
    builder.Services.AddSingleton<ReportPipelineService>();

    // ── MVC controllers ───────────────────────────────────────────────────────────
    builder.Services.AddControllers();
    builder.Services.AddEndpointsApiExplorer();

    // ── Swagger / OpenAPI — WR-4 ──────────────────────────────────────────────────
    // Disabled in production via Swagger:EnableUI=false in appsettings.json
    builder.Services.AddSwaggerGen(options =>
    {
        options.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "Scanfil APAC Reporting Service API",
            Version = "v1",
            Description = "REST API for report catalog browsing and report execution. " +
                          "Replaces Crystal Reports across 6 manufacturing reporting domains."
        });

        options.AddSecurityDefinition("ApiKey", new OpenApiSecurityScheme
        {
            Name = "X-API-Key",
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Header,
            Description = "Primary API key. Required on all endpoints except /api/v1/health."
        });

        options.AddSecurityRequirement(new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = "ApiKey"
                    }
                },
                Array.Empty<string>()
            }
        });

        var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
        var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
        if (File.Exists(xmlPath))
            options.IncludeXmlComments(xmlPath);
    });

    // ── Rate limiting — Gap 1 mitigation ─────────────────────────────────────────
    // Fixed window. One general budget (60/min) for everything except the Workbench, which is counted per signed-in
    // person (300/min each) so one person's download cannot use up everyone's. See ApiRateLimiting. The Health
    // controller is exempt via [DisableRateLimiting].
    builder.Services.AddRateLimiter(options =>
        ApiRateLimiting.Configure(options, ApiRateLimitSettings.From(builder.Configuration)));

    // ── Build ─────────────────────────────────────────────────────────────────────
    var app = builder.Build();

    // ── Startup: load catalog (fail fast if missing or invalid at startup) ────────
    var catalogProvider = app.Services.GetRequiredService<JsonReportCatalogProvider>();
    await catalogProvider.LoadAsync();

    Log.Information("Report catalog loaded. Starting SRX Reporting Service");

    // ── Startup: start exchange rate sync (background, non-blocking on failure) ──
    // NOTE (B6): IIS app pool idleTimeout MUST be set to 0 on SRXWEBAPP1 app pool,
    // otherwise the pool will be recycled before the 23:00 UTC timer fires.
    // Command: appcmd set apppool /apppool.name:"ReportingAPI" /processModel.idleTimeout:00:00:00
    var exchangeRateSync = app.Services.GetRequiredService<ExchangeRateSyncService>();
    try
    {
        await exchangeRateSync.StartAsync();
        Log.Information("Exchange rate sync service started");
    }
    catch (Exception ex)
    {
        // Non-fatal: log and continue — reporting API still works without exchange rates
        Log.Warning(ex, "Exchange rate sync startup failed — service will retry on next scheduled run");
    }

    // ── Startup: create the Workbench sync so its timer starts (it logs whether it is enabled).
    // No sync runs at startup: the timer waits for its window, or the scheduled task calls POST sync.
    app.Services.GetRequiredService<WorkbenchSyncService>();
    app.Services.InitialiseWorkbenchEntries();

    // ── Middleware pipeline ───────────────────────────────────────────────────────
    app.UseSerilogRequestLogging();

    if (app.Configuration.GetValue<bool>("Swagger:EnableUI"))
    {
        app.UseSwagger();
        app.UseSwaggerUI(c =>
            c.SwaggerEndpoint("/swagger/v1/swagger.json", "Scanfil APAC Reporting Service v1"));
    }

    app.UseHttpsRedirection();
    app.UseRateLimiter();
    app.UseMiddleware<ApiKeyMiddleware>();

    app.MapControllers().RequireRateLimiting("api");

    await app.RunAsync();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "SRX Reporting Service terminated unexpectedly");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

return 0;
