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

    // ---- several people at once: one MOVEX read, not one each ------------------------------------

    /// <summary>A read that waits until the test lets it finish, so callers can pile up behind it.</summary>
    private sealed class HeldRead
    {
        private readonly TaskCompletionSource<string> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Started { get; private set; }

        public Task<string> Load(CancellationToken _)
        {
            Started++;
            return _answer.Task;
        }

        public void Finish(string answer) => _answer.SetResult(answer);
        public void Fail(Exception e) => _answer.SetException(e);
    }

    [Fact]
    public async Task AsksThatArriveWhileARead_IsRunning_ShareIt()
    {
        var cache = Cache();
        var held = new HeldRead();

        var first = cache.GetAsync("100|D", false, held.Load);
        var second = cache.GetAsync("100|D", false, held.Load);
        var third = cache.GetAsync("100|D", false, held.Load);
        held.Finish("answer");

        (await Task.WhenAll(first, second, third)).Should().OnlyContain(a => a == "answer");
        held.Started.Should().Be(1);
    }

    [Fact]
    public async Task ASharedReadThatFails_FailsEveryoneWaiting_AndTheNextAskReadsAgain()
    {
        var cache = Cache();
        var held = new HeldRead();

        var first = cache.GetAsync("100|D", false, held.Load);
        var second = cache.GetAsync("100|D", false, held.Load);
        held.Fail(new TimeoutException("MOVEX did not answer."));

        await first.Invoking(t => t).Should().ThrowAsync<TimeoutException>();
        await second.Invoking(t => t).Should().ThrowAsync<TimeoutException>();
        (await cache.GetAsync("100|D", false, Load)).Should().Be("answer 1");
    }

    [Fact]
    public async Task OnePersonLeaving_DoesNotCancelTheReadForTheOthers()
    {
        var cache = Cache();
        var held = new HeldRead();
        using var leaving = new CancellationTokenSource();

        var leaver = cache.GetAsync("100|D", false, held.Load, leaving.Token);
        var stayer = cache.GetAsync("100|D", false, held.Load);
        leaving.Cancel();
        held.Finish("answer");

        await leaver.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        (await stayer).Should().Be("answer");
    }

    [Fact]
    public async Task ARefresh_DoesNotJoinARead_ThatStartedBeforeIt()
    {
        var cache = Cache();
        var held = new HeldRead();

        var older = cache.GetAsync("100|D", false, held.Load);
        var refreshed = await cache.GetAsync("100|D", refresh: true, Load);
        held.Finish("older answer");
        await older;

        refreshed.Should().Be("answer 1");
        (await cache.GetAsync("100|D", false, Load)).Should().Be("answer 1");   // the older read does not overwrite it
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
