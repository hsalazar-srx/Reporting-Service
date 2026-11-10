using System.Data.Odbc;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Reporting.Infrastructure.Pipeline;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>Reads PO lines from MOVEX as they stand now.</summary>
public interface ILivePoLineSource
{
    /// <summary>
    /// The requested lines MOVEX holds, keyed by PO.line.sub. A line MOVEX does not hold is left out.
    /// Throws if MOVEX cannot be reached; the caller decides how to degrade.
    /// </summary>
    /// <param name="refresh">
    /// True when a person asked for the latest: any remembered answer is skipped and MOVEX is read again. A source
    /// that remembers nothing reads MOVEX every time and ignores it.
    /// </param>
    Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(
        string? company, IReadOnlyCollection<PoLineRef> requested, bool refresh = false,
        CancellationToken cancellationToken = default);
}

/// <summary>SQL text and its positional parameters, in placeholder order.</summary>
public sealed record LivePoLineQuery(string Sql, IReadOnlyList<object> Parameters);

/// <summary>
/// Live read of <c>MPLINE</c> for the PO lines on a page of Workbench rows. Read-only.
///
/// Columns verified against QSYS2.SYSCOLUMNS and a read of PO 5308787 line 1, 2026-11-09: IBPUNO CHAR(7),
/// IBPNLI / IBPNLS DECIMAL(3), IBPUSL / IBPUST CHAR(2), IBCODT / IBDWDT DECIMAL(8) as YYYYMMDD.
///
/// One query per batch of POs fetches every line of those POs; only the requested PO.line.sub rows are kept.
/// Parameters are bound positionally (ODBC), never placed in the SQL text. Retry and circuit breaker follow
/// <see cref="Db2DirectFetcher"/> (ADR-007).
///
/// Uses skill: integration/movex-db2-data-source v1.0
/// </summary>
public sealed class LivePoLineSource : ILivePoLineSource
{
    /// <summary>POs per query. A page holds a few hundred rows at most; this bounds the IN list.</summary>
    public const int DefaultBatchSize = 500;

    /// <summary>MPLINE.IBPUNO is CHAR(7).</summary>
    private const int PoWidth = 7;

    private static readonly Regex SafeIdentifier = new("^[A-Za-z0-9_]+$", RegexOptions.Compiled);

    private readonly string _connectionString;
    private readonly CompanySchemas _schemas;
    private readonly int _commandTimeoutSeconds;
    private readonly ILogger<LivePoLineSource> _logger;
    private readonly ResiliencePipeline _resilience;

    public LivePoLineSource(string connectionString, CompanySchemas schemas, int commandTimeoutSeconds,
        ILogger<LivePoLineSource> logger)
    {
        _connectionString = connectionString;
        _schemas = schemas;
        _commandTimeoutSeconds = commandTimeoutSeconds;
        _logger = logger;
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

    public async Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(
        string? company, IReadOnlyCollection<PoLineRef> requested, bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        if (requested.Count == 0) return new Dictionary<PoLineRef, LivePoLine>();

        var (companyCode, schema) = _schemas.Resolve(company);
        var rows = new List<LivePoLine>();

        await _resilience.ExecuteAsync(async ct =>
        {
            rows.Clear();   // a retry starts the whole read again
            using var connection = new OdbcConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);

            foreach (var pos in Batches(requested, DefaultBatchSize))
            {
                var query = BuildQuery(schema, int.Parse(companyCode, CultureInfo.InvariantCulture), pos);
                await using var command = new OdbcCommand(query.Sql, connection) { CommandTimeout = _commandTimeoutSeconds };
                foreach (var value in query.Parameters)
                {
                    if (value is int number) command.Parameters.Add("?", OdbcType.Int).Value = number;
                    else command.Parameters.Add("?", OdbcType.VarChar).Value = value;
                }

                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    rows.Add(new LivePoLine(
                        new PoLineRef(Text(reader, 0), Number(reader, 1), Number(reader, 2)),
                        StatusLow: Text(reader, 3), StatusHigh: Text(reader, 4),
                        ConfirmedDate: Number(reader, 5), RequestedDate: Number(reader, 6)));
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        var found = Match(requested, rows);
        _logger.LogDebug("[LivePoLineSource] {Found} of {Asked} PO lines found (company {Company})",
            found.Count, requested.Distinct().Count(), companyCode);
        return found;
    }

    /// <summary>
    /// Every line of the given POs. Schema and company are validated; PO numbers are bound, not inlined.
    /// MOVEX stores a PO shorter than 7 characters right-justified (" J11305"), so such a PO is asked for in that
    /// form as well as as given.
    /// </summary>
    public static LivePoLineQuery BuildQuery(string schema, int company, IReadOnlyCollection<string> pos)
    {
        if (!SafeIdentifier.IsMatch(schema))
            throw new ArgumentException($"DB2 schema '{schema}' is not a plain identifier.", nameof(schema));
        if (pos.Count == 0)
            throw new ArgumentException("At least one PO is needed.", nameof(pos));

        var values = pos.SelectMany(po => po.Length < PoWidth ? new[] { po.PadLeft(PoWidth), po } : [po])
            .Distinct(StringComparer.Ordinal).ToList();
        var placeholders = string.Join(", ", Enumerable.Repeat("?", values.Count));
        var sql = $"""
            SELECT TRIM(IBPUNO) AS PO, IBPNLI AS LINE, IBPNLS AS SUBLINE,
                   TRIM(IBPUSL) AS STATUS_LOW, TRIM(IBPUST) AS STATUS_HIGH,
                   IBCODT AS CONFIRMED_DATE, IBDWDT AS REQUESTED_DATE
              FROM {schema}.MPLINE
             WHERE IBCONO = ?
               AND IBPUNO IN ({placeholders})
            """;

        var parameters = new List<object>(values.Count + 1) { company };
        parameters.AddRange(values);
        return new LivePoLineQuery(sql, parameters);
    }

    /// <summary>The distinct POs of the requested lines, in first-seen order, in groups of at most <paramref name="batchSize"/>.</summary>
    public static IEnumerable<IReadOnlyList<string>> Batches(IEnumerable<PoLineRef> requested, int batchSize) =>
        requested.Select(r => r.Po).Distinct(StringComparer.Ordinal).Chunk(batchSize).Select(c => (IReadOnlyList<string>)c);

    /// <summary>Keeps only the requested PO.line.sub rows (a PO's other lines and sub-lines come back too).</summary>
    public static IReadOnlyDictionary<PoLineRef, LivePoLine> Match(
        IEnumerable<PoLineRef> requested, IEnumerable<LivePoLine> rows)
    {
        var wanted = requested.ToHashSet();
        var found = new Dictionary<PoLineRef, LivePoLine>();
        foreach (var row in rows)
            if (wanted.Contains(row.Ref))
                found[row.Ref] = row;
        return found;
    }

    private static string Text(System.Data.Common.DbDataReader reader, int i) =>
        reader.IsDBNull(i) ? string.Empty : reader.GetValue(i).ToString()?.Trim() ?? string.Empty;

    private static int Number(System.Data.Common.DbDataReader reader, int i) =>
        reader.IsDBNull(i) ? 0 : Convert.ToInt32(reader.GetValue(i), CultureInfo.InvariantCulture);
}
