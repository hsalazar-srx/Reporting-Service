using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Which MOVEX buyer codes a Windows account owns, so a buyer sees and edits only their own lines.
/// AD and MOVEX user names are usually the same (Hector, 2026-11-04), so the account name is the
/// buyer code unless an override lists the codes explicitly.
/// </summary>
public sealed class BuyerAccountTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"buyerview-acct-{Guid.NewGuid():N}.db");
    private readonly BuyerViewStore _store;

    public BuyerAccountTests()
    {
        _store = new BuyerViewStore(_path);
        _store.EnsureSchema();
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    [Theory]
    [InlineData(@"SRXGLOBAL\hsalazar", "HSALAZAR")]
    [InlineData("hsalazar@srxglobal.com", "HSALAZAR")]
    [InlineData("  ABuyer01 ", "ABUYER01")]
    public void NormaliseUser_StripsTheDomainAndUppercases(string user, string expected) =>
        BuyerViewStore.NormaliseUser(user).Should().Be(expected);

    [Fact]
    public void NoOverride_TheAccountNameIsTheBuyerCode() =>
        _store.BuyerCodesFor(@"SRXGLOBAL\abuyer01").Should().Equal("ABUYER01");

    [Fact]
    public void Override_ReplacesTheNameMatch_WithTheListedCodes()
    {
        _store.SetBuyerCodes(@"SRXGLOBAL\jsmith", ["YPKHOR10", "ypkhor11"]);

        // The account name (JSMITH) is no longer a code: otherwise an AD name could match someone else's MOVEX code.
        _store.BuyerCodesFor(@"SRXGLOBAL\JSMITH").Should().BeEquivalentTo("YPKHOR10", "YPKHOR11");
    }

    [Fact]
    public void SetBuyerCodes_ReplacesEarlierCodes()
    {
        _store.SetBuyerCodes("jsmith", ["A1", "A2"]);

        _store.SetBuyerCodes("jsmith", ["B1"]);

        _store.BuyerCodesFor("jsmith").Should().Equal("B1");
    }

    [Fact]
    public void SetBuyerCodes_EmptyList_RemovesTheOverride()
    {
        _store.SetBuyerCodes("jsmith", ["A1"]);

        _store.SetBuyerCodes("jsmith", []);

        _store.BuyerCodesFor("jsmith").Should().Equal("JSMITH");
    }

    [Fact]
    public void Overrides_AreKeptPerPerson()
    {
        _store.SetBuyerCodes("jsmith", ["A1"]);

        _store.BuyerCodesFor("other").Should().Equal("OTHER");
    }
}
