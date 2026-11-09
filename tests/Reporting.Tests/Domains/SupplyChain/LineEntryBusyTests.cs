using Dapper;
using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.BuyerView;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// If another writer holds the store's write lock past the wait limit, a save reports "busy" so the
/// caller can answer 503 and the person just presses save again. It must not surface as a server error,
/// and it must not leave a half-written entry.
/// </summary>
public sealed class LineEntryBusyTests() : LineEntryTestBase(busyTimeoutSeconds: 1)
{
    [Fact]
    public void WhenTheStoreIsLockedPastTheWaitLimit_TheSaveIsBusy_AndWritesNothing()
    {
        using var holder = Connect();
        holder.Execute("BEGIN IMMEDIATE;");

        var result = Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Expediting"));

        result.Status.Should().Be(EntryUpdateStatus.Busy);
        result.Message.Should().Contain("try again");
        holder.Execute("ROLLBACK;");
        EntryCount().Should().Be(0);
        ChangeCount().Should().Be(0);
    }

    [Theory]
    [InlineData(0)]   // ADO.NET reads a timeout of 0 as "wait forever", which would freeze saves
    [InlineData(-1)]
    public void AWaitLimitBelowOneSecond_IsRefused(int seconds)
    {
        var act = () => new BuyerViewStore(Path.Combine(Path.GetTempPath(), "never-created.db"), seconds);

        act.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*busyTimeoutSeconds*");
    }

    [Fact]
    public void OnceTheLockIsReleased_ThePersonCanSimplySaveAgain()
    {
        using (var holder = Connect())
        {
            holder.Execute("BEGIN IMMEDIATE;");
            Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Expediting")).Status
                .Should().Be(EntryUpdateStatus.Busy);
            holder.Execute("ROLLBACK;");
        }

        Service().Update(Buyer(), Division, OwnLine, new EntryUpdate(Category: "Expediting")).Status
            .Should().Be(EntryUpdateStatus.Saved);
    }
}
