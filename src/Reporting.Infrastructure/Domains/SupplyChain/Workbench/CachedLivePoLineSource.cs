using System.Collections.Concurrent;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// A short memory in front of the live MPLINE read. Filtering the list by OK/NG or opening the summary needs
/// the live fields of every matching line; remembering what MOVEX said for a minute means a few clicks in a
/// row cost one read, while an ETA a supplier has just re-confirmed shows within that minute.
///
/// Only MOVEX answers are kept, never the buyers' entries, so a saved Category or note shows immediately.
/// A line MOVEX does not hold is remembered too, so it is not asked for again on every click. A failed read
/// is passed on and nothing is remembered from it. Expired entries are dropped whenever MOVEX is read, so
/// the memory holds at most one window's worth of lines.
/// </summary>
public sealed class CachedLivePoLineSource : ILivePoLineSource
{
    private readonly ILivePoLineSource _inner;
    private readonly TimeSpan _window;
    private readonly Func<DateTime> _utcNow;
    private readonly ConcurrentDictionary<(string Company, PoLineRef Ref), Remembered> _entries = new();

    /// <param name="window">How long an answer is kept. Zero turns the cache off; a negative window is rejected.</param>
    public CachedLivePoLineSource(ILivePoLineSource inner, TimeSpan window, Func<DateTime>? utcNow = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(window, TimeSpan.Zero);
        _inner = inner;
        _window = window;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Lines currently remembered, including ones MOVEX did not hold. For tests and diagnostics.</summary>
    public int CachedCount => _entries.Count;

    /// <param name="refresh">
    /// Skips what is remembered for the requested lines and reads MOVEX again, then remembers the new answer, so a
    /// person who asks for the latest also freshens the next person's view. Other lines are untouched. If MOVEX
    /// cannot be read the call throws and what was remembered stays.
    /// </param>
    public async Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(
        string? company, IReadOnlyCollection<PoLineRef> requested, bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        var found = new Dictionary<PoLineRef, LivePoLine>();
        if (requested.Count == 0) return found;

        var companyKey = company ?? string.Empty;
        var now = _utcNow();
        var missing = new List<PoLineRef>();

        foreach (var reference in requested.Distinct())
        {
            if (!refresh && _entries.TryGetValue((companyKey, reference), out var kept) && now - kept.FetchedUtc < _window)
            {
                if (kept.Line is not null) found[reference] = kept.Line;
            }
            else
            {
                missing.Add(reference);
            }
        }

        if (missing.Count == 0) return found;

        // Throws if MOVEX cannot be reached; nothing has been stored yet, so nothing wrong is remembered.
        var fetched = await _inner.GetAsync(company, missing, refresh, cancellationToken).ConfigureAwait(false);

        if (_window > TimeSpan.Zero)
        {
            var stamp = _utcNow();
            DropExpired(stamp);
            foreach (var reference in missing)
                _entries[(companyKey, reference)] = new Remembered(fetched.GetValueOrDefault(reference), stamp);
        }

        foreach (var reference in missing)
            if (fetched.TryGetValue(reference, out var line))
                found[reference] = line;

        return found;
    }

    private void DropExpired(DateTime now)
    {
        foreach (var (key, kept) in _entries)
            if (now - kept.FetchedUtc >= _window)
                _entries.TryRemove(key, out _);
    }

    /// <param name="Line">What MOVEX held, or null if it held nothing for this line.</param>
    private sealed record Remembered(LivePoLine? Line, DateTime FetchedUtc);
}
