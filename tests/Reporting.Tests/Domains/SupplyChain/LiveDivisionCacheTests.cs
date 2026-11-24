using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The short memory in front of the planned-buy and open-PO reads: a division's answer is kept for the window
/// (60 s by default, like the PO-line read), so paging, filtering and saving a note cost one DB2 read. Refresh reads
/// again; a failed read is passed on and nothing is remembered from it.
/// </summary>
public sealed class LiveDivisionCacheTests
{
    private DateTime _now = new(2026, 11, 24, 1, 0, 0, DateTimeKind.Utc);
    private int _reads;
    private bool _down;

    private Task<string> Load(CancellationToken _)
    {
        if (_down) throw new TimeoutException("MOVEX did not answer.");
        return Task.FromResult($"answer {++_reads}");
    }

    private LiveDivisionCache<string> Cache(int seconds = 60) => new(TimeSpan.FromSeconds(seconds), () => _now);

    [Fact]
    public async Task ASecondAskWithinTheWindow_IsAnsweredFromMemory()
    {
        var cache = Cache();

        (await cache.GetAsync("100|D", refresh: false, Load)).Should().Be("answer 1");
        _now = _now.AddSeconds(59);
        (await cache.GetAsync("100|D", refresh: false, Load)).Should().Be("answer 1");
        _reads.Should().Be(1);
    }

    [Fact]
    public async Task AfterTheWindow_MovexIsReadAgain()
    {
        var cache = Cache();
        await cache.GetAsync("100|D", false, Load);

        _now = _now.AddSeconds(60);

        (await cache.GetAsync("100|D", false, Load)).Should().Be("answer 2");
    }

    [Fact]
    public async Task Refresh_ReadsAgain_AndFreshensTheNextPersonsView()
    {
        var cache = Cache();
        await cache.GetAsync("100|D", false, Load);

        (await cache.GetAsync("100|D", refresh: true, Load)).Should().Be("answer 2");
        (await cache.GetAsync("100|D", false, Load)).Should().Be("answer 2");
    }

    [Fact]
    public async Task EachKey_IsRememberedSeparately()
    {
        var cache = Cache();

        await cache.GetAsync("100|D", false, Load);
        (await cache.GetAsync("100|L", false, Load)).Should().Be("answer 2");
    }

    [Fact]
    public async Task AFailedRead_IsPassedOn_AndWhatWasRememberedStays()
    {
        var cache = Cache();
        await cache.GetAsync("100|D", false, Load);
        _down = true;

        var refresh = () => cache.GetAsync("100|D", refresh: true, Load);
        await refresh.Should().ThrowAsync<TimeoutException>();

        (await cache.GetAsync("100|D", false, Load)).Should().Be("answer 1");
    }

    [Fact]
    public async Task AZeroWindow_RemembersNothing()
    {
        var cache = Cache(seconds: 0);

        await cache.GetAsync("100|D", false, Load);
        await cache.GetAsync("100|D", false, Load);

        _reads.Should().Be(2);
    }

    [Fact]
    public void ANegativeWindow_IsRefused()
    {
        var act = () => new LiveDivisionCache<string>(TimeSpan.FromSeconds(-1));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
