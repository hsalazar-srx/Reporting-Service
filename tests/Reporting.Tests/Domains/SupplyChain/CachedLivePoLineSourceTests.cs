using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// The short cache in front of the live MPLINE read: repeated clicks on a card or filter within a minute
/// should cost one MOVEX query, not one each, without the numbers going stale for long.
/// </summary>
public sealed class CachedLivePoLineSourceTests
{
    private static readonly PoLineRef A = new("5308787", 1, 0);
    private static readonly PoLineRef B = new("5308890", 1, 0);
    private static readonly PoLineRef C = new("5308890", 1, 1);
    private static readonly PoLineRef Missing = new("9999999", 1, 0);

    private static LivePoLine Row(PoLineRef reference, int confirmed = 20261127) =>
        new(reference, "35", "35", confirmed, 20261103);

    /// <summary>Stands in for MOVEX: answers from a fixed set, and records every request it receives.</summary>
    private sealed class FakeSource : ILivePoLineSource
    {
        public Dictionary<PoLineRef, LivePoLine> Data { get; } = new()
        {
            [A] = Row(A), [B] = Row(B), [C] = Row(C, 20261207),
        };
        public List<(string? Company, PoLineRef[] Asked)> Calls { get; } = [];
        public bool Fail { get; set; }

        public Task<IReadOnlyDictionary<PoLineRef, LivePoLine>> GetAsync(
            string? company, IReadOnlyCollection<PoLineRef> requested, bool refresh = false,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((company, requested.ToArray()));
            if (Fail) throw new TimeoutException("MOVEX did not answer.");

            IReadOnlyDictionary<PoLineRef, LivePoLine> found = requested
                .Where(Data.ContainsKey).Distinct().ToDictionary(r => r, r => Data[r]);
            return Task.FromResult(found);
        }
    }

    private readonly FakeSource _movex = new();
    private DateTime _now = new(2026, 11, 10, 9, 0, 0, DateTimeKind.Utc);

    private CachedLivePoLineSource Cache(int seconds = 60) =>
        new(_movex, TimeSpan.FromSeconds(seconds), () => _now);

    [Fact]
    public async Task AskingAgainWithinTheWindow_DoesNotReachMovexAgain()
    {
        var cache = Cache();

        var first = await cache.GetAsync("100", [A, B]);
        _now = _now.AddSeconds(59);
        var second = await cache.GetAsync("100", [A, B]);

        _movex.Calls.Should().HaveCount(1);
        second.Keys.Should().BeEquivalentTo(first.Keys);
        second[A].ConfirmedDate.Should().Be(20261127);
    }

    [Fact]
    public async Task AskingAfterTheWindow_ReadsMovexAgain_AndSeesTheNewValue()
    {
        var cache = Cache();
        await cache.GetAsync("100", [A]);

        _movex.Data[A] = Row(A, confirmed: 20261201);   // the supplier re-confirmed
        _now = _now.AddSeconds(61);
        var later = await cache.GetAsync("100", [A]);

        _movex.Calls.Should().HaveCount(2);
        later[A].ConfirmedDate.Should().Be(20261201);
    }

    // ---- refresh: a person asking for the latest, not what was remembered ----------------------

    [Fact]
    public async Task Refresh_ReadsMovexEvenWithinTheWindow_AndSeesTheNewValue()
    {
        var cache = Cache();
        await cache.GetAsync("100", [A]);

        _movex.Data[A] = Row(A, confirmed: 20261201);   // the supplier re-confirmed a moment ago
        _now = _now.AddSeconds(5);
        var fresh = await cache.GetAsync("100", [A], refresh: true);

        _movex.Calls.Should().HaveCount(2);
        fresh[A].ConfirmedDate.Should().Be(20261201);
    }

    [Fact]
    public async Task Refresh_UpdatesWhatIsRemembered_SoTheNextPlainReadSeesItWithoutMovex()
    {
        var cache = Cache();
        await cache.GetAsync("100", [A]);
        _movex.Data[A] = Row(A, confirmed: 20261201);
        await cache.GetAsync("100", [A], refresh: true);

        var next = await cache.GetAsync("100", [A]);

        _movex.Calls.Should().HaveCount(2);
        next[A].ConfirmedDate.Should().Be(20261201);
    }

    [Fact]
    public async Task Refresh_AsksOnlyForTheRequestedLines()
    {
        var cache = Cache();
        await cache.GetAsync("100", [A, B]);

        await cache.GetAsync("100", [A], refresh: true);

        _movex.Calls.Last().Asked.Should().Equal(A);
    }

    [Fact]
    public async Task Refresh_ALineMovexNoLongerHolds_IsGoneFromTheAnswer()
    {
        var cache = Cache();
        await cache.GetAsync("100", [A]);
        _movex.Data.Remove(A);

        var fresh = await cache.GetAsync("100", [A], refresh: true);
        var next = await cache.GetAsync("100", [A]);

        fresh.Should().BeEmpty();
        next.Should().BeEmpty();
        _movex.Calls.Should().HaveCount(2);
    }

    [Fact]
    public async Task Refresh_WhenMovexFails_ThrowsAndKeepsWhatWasRemembered()
    {
        var cache = Cache();
        await cache.GetAsync("100", [A]);
        _movex.Fail = true;

        var act = async () => await cache.GetAsync("100", [A], refresh: true);
        await act.Should().ThrowAsync<TimeoutException>();

        _movex.Fail = false;
        var next = await cache.GetAsync("100", [A]);
        next[A].ConfirmedDate.Should().Be(20261127);
        _movex.Calls.Should().HaveCount(2);   // the first read and the failed refresh; the last read came from memory
    }

    [Fact]
    public async Task Refresh_WithTheCacheOff_StillReadsMovex()
    {
        var cache = Cache(seconds: 0);

        var fresh = await cache.GetAsync("100", [A], refresh: true);

        fresh.Should().ContainKey(A);
        cache.CachedCount.Should().Be(0);
    }

    [Fact]
    public async Task OnlyTheLinesNotCachedYet_AreAskedOfMovex()
    {
        var cache = Cache();
        await cache.GetAsync("100", [A]);

        var both = await cache.GetAsync("100", [A, B]);

        _movex.Calls.Should().HaveCount(2);
        _movex.Calls[1].Asked.Should().Equal(B);
        both.Keys.Should().BeEquivalentTo([A, B]);
    }

    [Fact]
    public async Task ALineMovexDoesNotHold_IsRemembered_SoItIsNotAskedForEveryClick()
    {
        var cache = Cache();

        var first = await cache.GetAsync("100", [A, Missing]);
        var second = await cache.GetAsync("100", [A, Missing]);

        _movex.Calls.Should().HaveCount(1);
        first.Keys.Should().BeEquivalentTo([A]);
        second.Keys.Should().BeEquivalentTo([A]);
    }

    [Fact]
    public async Task EachCompany_HasItsOwnEntries()
    {
        var cache = Cache();
        await cache.GetAsync("100", [A]);

        await cache.GetAsync("300", [A]);

        _movex.Calls.Select(c => c.Company).Should().Equal("100", "300");
    }

    [Fact]
    public async Task WhenMovexFails_TheErrorReachesTheCaller_AndNothingIsRemembered()
    {
        var cache = Cache();
        _movex.Fail = true;

        var failed = async () => await cache.GetAsync("100", [A]);
        await failed.Should().ThrowAsync<TimeoutException>();

        _movex.Fail = false;
        var recovered = await cache.GetAsync("100", [A]);

        recovered.Keys.Should().BeEquivalentTo([A]);
        _movex.Calls.Should().HaveCount(2);
    }

    [Fact]
    public async Task EarlierAnswers_StillServeAfterMovexGoesDown_WhenNothingNewIsNeeded()
    {
        var cache = Cache();
        await cache.GetAsync("100", [A]);
        _movex.Fail = true;

        var again = await cache.GetAsync("100", [A]);

        again.Keys.Should().BeEquivalentTo([A]);
    }

    [Fact]
    public async Task AskingForNothing_DoesNotReachMovex()
    {
        var result = await Cache().GetAsync("100", []);

        result.Should().BeEmpty();
        _movex.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ZeroWindow_MeansNoCaching()
    {
        var cache = Cache(seconds: 0);

        await cache.GetAsync("100", [A]);
        await cache.GetAsync("100", [A]);

        _movex.Calls.Should().HaveCount(2);
    }

    [Fact]
    public void NegativeWindow_IsRejected()
    {
        var create = () => new CachedLivePoLineSource(_movex, TimeSpan.FromSeconds(-1));

        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ExpiredEntries_AreDroppedSoTheCacheDoesNotGrowForever()
    {
        var cache = Cache();
        await cache.GetAsync("100", [A, B, C]);
        cache.CachedCount.Should().Be(3);

        _now = _now.AddSeconds(120);
        await cache.GetAsync("100", [A]);

        cache.CachedCount.Should().Be(1);
    }

    [Fact]
    public async Task ManyCallersAtOnce_AllGetTheirAnswers()
    {
        var cache = Cache();

        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => cache.GetAsync("100", [A, B, C])));

        results.Should().OnlyContain(r => r.Count == 3);
    }
}
