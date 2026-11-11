using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>Outcome of asking the Workbench sync to run.</summary>
public enum WorkbenchSyncState { Disabled, InProgress, Completed, Failed }

/// <summary>What the last (or this) sync did, for the API and the log.</summary>
public sealed record WorkbenchSyncStatus(
    WorkbenchSyncState State,
    DateTime? LastRunUtc,
    IReadOnlyList<SyncRunResult> Results,
    string? Error);

/// <summary>
/// Runs <see cref="WorkbenchSync"/> on a timer and on demand.
///
/// Timer: every CheckIntervalMinutes, inside the WindowStart–WindowEnd window (server local
/// time), so each morning's MSP file is applied soon after it lands; checks after that are
/// skipped by the sync itself ("Already applied").
///
/// On demand: <see cref="RunNowAsync"/>, called by POST /api/v1/supplychain/workbench/sync from
/// a Windows scheduled task on SRXWEBAPP1. That is the safety net for the in-process timer, which
/// only runs while the IIS worker is alive (the exchange-rate sync's timer was silently dead for
/// four months in 2026 for that reason).
///
/// After a sync, an optional hook runs with its results (the daily figures for the trend). Its failure never
/// fails the sync.
///
/// Off unless WorkbenchSync:Enabled is true. Only one sync runs at a time.
/// Pattern: mirrors ExchangeRateSyncService (Timer + SemaphoreSlim + last status).
/// </summary>
public sealed class WorkbenchSyncService : IDisposable
{
    private readonly WorkbenchSyncOptions _options;
    private readonly Func<IReadOnlyList<SyncRunResult>> _runSync;
    private readonly Func<IReadOnlyList<SyncRunResult>, CancellationToken, Task>? _afterRun;
    private readonly TimeProvider _clock;
    private readonly ILogger<WorkbenchSyncService> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ITimer? _timer;

    public WorkbenchSyncStatus LastStatus { get; private set; }

    public bool Enabled => _options.Enabled;

    public WorkbenchSyncService(
        WorkbenchSyncOptions options,
        Func<IReadOnlyList<SyncRunResult>> runSync,
        TimeProvider clock,
        ILogger<WorkbenchSyncService> logger,
        Func<IReadOnlyList<SyncRunResult>, CancellationToken, Task>? afterRun = null)
    {
        _options = options;
        _runSync = runSync;
        _afterRun = afterRun;
        _clock = clock;
        _logger = logger;
        LastStatus = new WorkbenchSyncStatus(
            options.Enabled ? WorkbenchSyncState.Completed : WorkbenchSyncState.Disabled, null, [], null);

        if (!options.Enabled)
        {
            _logger.LogInformation("[WorkbenchSync] Disabled via configuration (WorkbenchSync:Enabled=false)");
            return;
        }

        var interval = TimeSpan.FromMinutes(options.CheckIntervalMinutes);
        _timer = clock.CreateTimer(_ => _ = RunIfDueAsync(), null, interval, interval);
        _logger.LogInformation(
            "[WorkbenchSync] Enabled: divisions {Divisions}, every {Minutes} min between {Start} and {End}, from {Folder}",
            string.Join(",", options.DivisionsToSync), options.CheckIntervalMinutes, options.WindowStart, options.WindowEnd,
            options.OutputFolder);
    }

    /// <summary>True when <paramref name="localTime"/> falls inside the sync window (inclusive).</summary>
    public static bool IsInWindow(TimeOnly localTime, string windowStart, string windowEnd) =>
        localTime >= TimeOnly.Parse(windowStart, CultureInfo.InvariantCulture)
        && localTime <= TimeOnly.Parse(windowEnd, CultureInfo.InvariantCulture);

    private async Task RunIfDueAsync()
    {
        if (!IsInWindow(TimeOnly.FromDateTime(_clock.GetLocalNow().DateTime), _options.WindowStart, _options.WindowEnd))
            return;
        await RunNowAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the sync now, unless it is disabled or already running. Never throws: a failure is
    /// returned (and kept in <see cref="LastStatus"/>) so the caller and the log both see it.
    /// </summary>
    public async Task<WorkbenchSyncStatus> RunNowAsync(CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return LastStatus with { State = WorkbenchSyncState.Disabled };

        if (!await _lock.WaitAsync(0, ct).ConfigureAwait(false))
            return LastStatus with { State = WorkbenchSyncState.InProgress };

        try
        {
            var startedUtc = _clock.GetUtcNow().UtcDateTime;
            try
            {
                var results = await Task.Run(_runSync, ct).ConfigureAwait(false);
                var state = results.Any(r => r.Result == SyncRunResult.Failed)
                    ? WorkbenchSyncState.Failed
                    : WorkbenchSyncState.Completed;
                LastStatus = new WorkbenchSyncStatus(state, startedUtc, results, null);
                await RunAfterRunAsync(results, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Store or folder unreachable: keep the service alive, report it, retry next check.
                _logger.LogError(ex, "[WorkbenchSync] Sync failed");
                LastStatus = new WorkbenchSyncStatus(WorkbenchSyncState.Failed, startedUtc, [], ex.Message);
            }
            return LastStatus;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// The optional work that follows a sync (the daily figures). It is secondary: if it throws, that is logged and
    /// the sync's own result stands.
    /// </summary>
    private async Task RunAfterRunAsync(IReadOnlyList<SyncRunResult> results, CancellationToken ct)
    {
        if (_afterRun is null) return;
        try
        {
            await _afterRun(results, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[WorkbenchSync] The work after the sync failed; the sync itself completed");
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _lock.Dispose();
    }
}
