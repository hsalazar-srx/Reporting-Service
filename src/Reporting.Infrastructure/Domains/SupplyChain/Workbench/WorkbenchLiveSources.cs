using System.Collections.Concurrent;
using System.Data;
using System.Data.Odbc;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Reporting.Infrastructure.Pipeline;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>Reads a division's planned buys and the open-MO demand for them from MOVEX. Throws if MOVEX cannot be read.</summary>
public interface IPlannedBuySource
{
    Task<PlannedBuySnapshot> GetAsync(string? company, string division, DateOnly releaseBefore, bool refresh = false,
        CancellationToken cancellationToken = default);
}

/// <summary>Reads a division's open PO lines with their supplier-report action. Throws if MOVEX cannot be read.</summary>
public interface IPoActionSource
{
    Task<IReadOnlyList<PoAction>> GetAsync(string? company, string division, bool refresh = false,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A short memory per key (company + division) in front of a whole-division read, like
/// <see cref="CachedLivePoLineSource"/>: paging, filtering and saving a note within the window cost one DB2 read.
/// Refresh reads again and keeps the new answer. A failed read is passed on and nothing is remembered from it.
///
/// Asks that arrive while a read for the same key is running share it, so when the window ends and several people
/// open a list at once, MOVEX is read once, not once each. The shared read is not cancelled when one asker leaves
/// (it is bounded by the DB2 timeout and fills the memory for the others). A refresh starts its own read; a read that
/// started earlier and finishes later never overwrites a newer answer.
/// </summary>
public sealed class LiveDivisionCache<T>
{
    private sealed record Kept(T Value, DateTime FetchedUtc, long Sequence);

    private readonly TimeSpan _window;
    private readonly Func<DateTime> _utcNow;
    private readonly ConcurrentDictionary<string, Kept> _entries = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<Kept>>> _reading = new();
    private long _sequence;

    /// <param name="window">How long an answer is kept. Zero turns the memory off; a negative window is refused.</param>
    public LiveDivisionCache(TimeSpan window, Func<DateTime>? utcNow = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(window, TimeSpan.Zero);
        _window = window;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public async Task<T> GetAsync(string key, bool refresh, Func<CancellationToken, Task<T>> load,
        CancellationToken cancellationToken = default)
    {
        if (!refresh && _entries.TryGetValue(key, out var kept) && _utcNow() - kept.FetchedUtc < _window)
            return kept.Value;

        Lazy<Task<Kept>> read;
        if (refresh)
        {
            read = NewRead(key, load);
            _reading[key] = read;   // later asks join the refresh, not an older read
        }
        else
        {
            read = _reading.GetOrAdd(key, k => NewRead(k, load));
        }

        return (await read.Value.WaitAsync(cancellationToken).ConfigureAwait(false)).Value;
    }

    private Lazy<Task<Kept>> NewRead(string key, Func<CancellationToken, Task<T>> load)
    {
        var sequence = Interlocked.Increment(ref _sequence);
        Lazy<Task<Kept>>? self = null;
        self = new Lazy<Task<Kept>>(async () =>
        {
            try
            {
                var kept = new Kept(await load(CancellationToken.None).ConfigureAwait(false), _utcNow(), sequence);
                if (_window > TimeSpan.Zero)
                    _entries.AddOrUpdate(key, kept, (_, current) => current.Sequence > sequence ? current : kept);
                return kept;
            }
            finally
            {
                _reading.TryRemove(KeyValuePair.Create(key, self!));
            }
        });
        return self;
    }
}

/// <summary>
/// DB2 rows to records, by column position in the order <see cref="PlannedBuyQueries"/> and <see cref="PoActionQueries"/>
/// select them. Blank text is null; zero dates are null.
/// </summary>
public static class WorkbenchLiveMapping
{
    public static PlannedBuy Buy(IDataRecord r) => new(
        Facility: Text(r, 0) ?? string.Empty, Warehouse: Text(r, 1) ?? string.Empty, Item: Text(r, 2) ?? string.Empty,
        PlanOrder: Whole(r, 3) ?? 0, PlanSub: (int)(Whole(r, 4) ?? 0), PlanSub2: (int)(Whole(r, 5) ?? 0),
        ActionMessage: Text(r, 6), ShortageQty: Amount(r, 7), PlanDate: Day(r, 8), ReleaseDate: Day(r, 9),
        PlanQty: Amount(r, 10), Status: Text(r, 11), WarningMessage: Text(r, 12), Supplier: Text(r, 13),
        SupplierName: Text(r, 14), OurReference: Text(r, 15), Currency: Text(r, 16), ItemName: Text(r, 17),
        PurchasePrice: Amount(r, 18), GoodsReceivingMethod: Text(r, 19), AlternatePlanDate: Day(r, 20),
        CostPrice: Amount(r, 21), ExternalInstruction: Text(r, 22), Mpn: Text(r, 23), Text: Text(r, 24),
        Division: Text(r, 25) ?? string.Empty, Buyer: Text(r, 26));

    public static PlannedBuyDemand Demand(IDataRecord r) =>
        new(Text(r, 0) ?? string.Empty, Text(r, 1) ?? string.Empty, Text(r, 2), Text(r, 3), Text(r, 4));

    public static PoAction PoAction(IDataRecord r) => new(
        Ref: new PoLineRef(Text(r, 0) ?? string.Empty, (int)(Whole(r, 1) ?? 0), (int)(Whole(r, 2) ?? 0)),
        Warehouse: Text(r, 3) ?? string.Empty, Item: Text(r, 4) ?? string.Empty, ItemDescription: Text(r, 5),
        OrderQty: Amount(r, 6), ReceivedQty: Amount(r, 7), Status: Text(r, 8), OrderSent: Day(r, 9),
        RequestedDate: Day(r, 10), ConfirmedDate: Day(r, 11), NewRequiredDate: Day(r, 12), DevConfirmDate: Day(r, 13),
        Buyer: Text(r, 14), Supplier: Text(r, 15), Facility: Text(r, 16) ?? string.Empty,
        WorkingDays: Whole(r, 17) is { } days ? (int)days : null, ActionCode: Text(r, 18) ?? PoActionCode.NoteNoAction,
        ReportAm: Text(r, 19), MrpActionMessage: Text(r, 20), SupplierName: Text(r, 21),
        Entered: Moment(r, 22, 23));

    /// <summary>A YYYYMMDD date and an HHMMSS time as one moment; null when either is not a real date or time.</summary>
    private static DateTime? Moment(IDataRecord r, int date, int time) =>
        Day(r, date) is { } day && Whole(r, time) is { } hhmmss &&
        TimeOnly.TryParseExact(hhmmss.ToString("D6", CultureInfo.InvariantCulture), "HHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var at)
            ? day.ToDateTime(at)
            : null;

    private static string? Text(IDataRecord r, int i)
    {
        if (r.IsDBNull(i)) return null;
        var text = Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    private static decimal? Amount(IDataRecord r, int i) =>
        r.IsDBNull(i) ? null : Convert.ToDecimal(r.GetValue(i), CultureInfo.InvariantCulture);

    private static long? Whole(IDataRecord r, int i) =>
        r.IsDBNull(i) ? null : Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);

    private static DateOnly? Day(IDataRecord r, int i) => Whole(r, i) is { } value ? Db2Values.Day(value) : null;
}

/// <summary>
/// Runs a read-only query on DB2 with the same retry and circuit breaker as the other live reads
/// (<see cref="LivePoLineSource"/>, ADR-007). Parameters are bound positionally, never placed in the SQL text.
/// </summary>
public sealed class Db2LiveReader
{
    private readonly string _connectionString;
    private readonly int _commandTimeoutSeconds;
    private readonly ResiliencePipeline _resilience;

    public Db2LiveReader(string connectionString, int commandTimeoutSeconds)
    {
        _connectionString = connectionString;
        _commandTimeoutSeconds = commandTimeoutSeconds;
        _resilience = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions
            {
                MaxRetryAttempts = 3,
                Delay = TimeSpan.FromSeconds(1),
                BackoffType = DelayBackoffType.Exponential,
                ShouldHandle = new PredicateBuilder().Handle<OdbcException>().Handle<TimeoutException>(),
            })
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                FailureRatio = 0.5,
                MinimumThroughput = 5,
                SamplingDuration = TimeSpan.FromSeconds(30),
                BreakDuration = TimeSpan.FromSeconds(30),
            })
            .Build();
    }

    /// <summary>Every row of each query, read on one connection; a retry starts the whole read again.</summary>
    public async Task<IReadOnlyList<IReadOnlyList<T>>> ReadAsync<T>(
        IReadOnlyList<(Db2Query Query, Func<IDataRecord, T> Map)> queries, CancellationToken cancellationToken)
    {
        var results = new List<IReadOnlyList<T>>();
        await _resilience.ExecuteAsync(async ct =>
        {
            results.Clear();
            using var connection = new OdbcConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);

            foreach (var (query, map) in queries)
            {
                await using var command = new OdbcCommand(query.Sql, connection) { CommandTimeout = _commandTimeoutSeconds };
                foreach (var value in query.Parameters)
                {
                    if (value is int number) command.Parameters.Add("?", OdbcType.Int).Value = number;
                    else command.Parameters.Add("?", OdbcType.VarChar).Value = value;
                }

                var rows = new List<T>();
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    rows.Add(map(reader));
                results.Add(rows);
            }
        }, cancellationToken).ConfigureAwait(false);
        return results;
    }
}

/// <summary>Planned buys from DB2, remembered per company, division and cutoff for the cache window.</summary>
public sealed class Db2PlannedBuySource(
    Db2LiveReader reader, CompanySchemas schemas, LiveDivisionCache<PlannedBuySnapshot> cache,
    ILogger<Db2PlannedBuySource> logger) : IPlannedBuySource
{
    public Task<PlannedBuySnapshot> GetAsync(string? company, string division, DateOnly releaseBefore,
        bool refresh = false, CancellationToken cancellationToken = default)
    {
        var (companyCode, schema) = schemas.Resolve(company);
        var key = $"{companyCode}|{division}|{Db2Values.Number(releaseBefore)}";
        return cache.GetAsync(key, refresh, async ct =>
        {
            var number = int.Parse(companyCode, CultureInfo.InvariantCulture);
            var buys = await reader.ReadAsync<object>(
            [
                (PlannedBuyQueries.Buys(schema, PlannedBuyQueries.ExtensionSchemaFor(companyCode), number, division, releaseBefore),
                    r => WorkbenchLiveMapping.Buy(r)),
                (PlannedBuyQueries.Demand(schema, number, division, releaseBefore), r => WorkbenchLiveMapping.Demand(r)),
            ], ct).ConfigureAwait(false);

            var snapshot = new PlannedBuySnapshot(buys[0].Cast<PlannedBuy>().ToList(), buys[1].Cast<PlannedBuyDemand>().ToList());
            logger.LogDebug("[PlannedBuys] {Buys} planned buys, {Demand} demand rows (company {Company}, division {Division})",
                snapshot.Buys.Count, snapshot.Demand.Count, companyCode, division);
            return snapshot;
        }, cancellationToken);
    }
}

/// <summary>Open PO actions from DB2, remembered per company and division for the cache window.</summary>
public sealed class Db2PoActionSource(
    Db2LiveReader reader, CompanySchemas schemas, LiveDivisionCache<IReadOnlyList<PoAction>> cache,
    ILogger<Db2PoActionSource> logger) : IPoActionSource
{
    public Task<IReadOnlyList<PoAction>> GetAsync(string? company, string division, bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        var (companyCode, schema) = schemas.Resolve(company);
        return cache.GetAsync($"{companyCode}|{division}", refresh, async ct =>
        {
            var number = int.Parse(companyCode, CultureInfo.InvariantCulture);
            var rows = await reader.ReadAsync<PoAction>(
                [(PoActionQueries.Open(schema, number, division), r => WorkbenchLiveMapping.PoAction(r))], ct).ConfigureAwait(false);
            logger.LogDebug("[PoActions] {Count} open PO line rows (company {Company}, division {Division})",
                rows[0].Count, companyCode, division);
            return rows[0];
        }, cancellationToken);
    }
}

/// <summary>Stands in when DB2 is not configured: the new row types then answer "MOVEX unavailable".</summary>
public sealed class UnconfiguredWorkbenchLiveSource : IPlannedBuySource, IPoActionSource
{
    private const string Message =
        "The MOVEX read is not configured: set DataSources:Db2:ConnectionString and DataSources:Db2:CompanySchemas.";

    public Task<PlannedBuySnapshot> GetAsync(string? company, string division, DateOnly releaseBefore, bool refresh = false,
        CancellationToken cancellationToken = default) => throw new InvalidOperationException(Message);

    Task<IReadOnlyList<PoAction>> IPoActionSource.GetAsync(string? company, string division, bool refresh,
        CancellationToken cancellationToken) => throw new InvalidOperationException(Message);
}
