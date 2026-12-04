using FluentAssertions;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// Feedback and bugs raised from inside the Workbench (slice 2, plan of 2026-11-30): anyone with a Workbench role can
/// raise an item and see every item; only managers (which includes IT through pur-admin) change its status and answer.
/// The UAT testers use it, so this is how their findings reach IT.
/// </summary>
public sealed class FeedbackServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 4, 0, 30, 0, DateTimeKind.Utc);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-feedback-{Guid.NewGuid():N}.db");
    private readonly WorkbenchStore _store;
    private DateTime _now = Now;

    public FeedbackServiceTests()
    {
        _store = new WorkbenchStore(_path);
        _store.EnsureSchema();
    }

    public void Dispose()
    {
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            if (File.Exists(file))
                File.Delete(file);
    }

    private FeedbackService Service() => new(_store, () => _now);

    private static SupplyChainCaller Buyer => new(@"SRXGLOBAL\abuyer", SupplyChainRole.Buyer, []);
    private static SupplyChainCaller Planner => new(@"SRXGLOBAL\aplanner", SupplyChainRole.Planner, []);
    private static SupplyChainCaller Manager => new(@"SRXGLOBAL\amanager", SupplyChainRole.Manager, []);
    private static SupplyChainCaller Tester => new(@"UAT\MRASCOVICI", SupplyChainRole.Buyer, []);

    private FeedbackItem Raise(SupplyChainCaller caller, string kind = FeedbackKind.Bug, string text = "The ETA column is empty",
        string? context = null)
    {
        var result = Service().Submit(caller, kind, text, context);
        result.Outcome.Should().Be(FeedbackOutcome.Saved, result.Message);
        return result.Item!;
    }

    // ---- Raising an item -----------------------------------------------------------------------

    [Fact]
    public void AnyRole_CanRaiseAnItem_WhichStartsAsNew()
    {
        var item = Raise(Buyer, FeedbackKind.Idea, "  Group by supplier please  ",
            context: """{"tab":"workbench","view":"msp","lineKey":"9118010|ITEM1|1"}""");

        item.Id.Should().BePositive();
        item.CreatedBy.Should().Be(@"SRXGLOBAL\abuyer");
        item.Role.Should().Be("buyer");
        item.Kind.Should().Be("idea");
        item.Text.Should().Be("Group by supplier please");
        item.Context.Should().Contain("9118010|ITEM1|1");
        item.Status.Should().Be(FeedbackStatus.New);
        item.CreatedUtc.Should().Be(Now);
        item.StatusBy.Should().BeNull();
        item.Response.Should().BeNull();
    }

    [Fact]
    public void ATestAccount_CanRaiseAnItem_ItIsTheUatChannel() =>
        Raise(Tester).CreatedBy.Should().Be(@"UAT\MRASCOVICI");

    [Theory]
    [InlineData("BUG", "bug")]
    [InlineData("question", "question")]
    public void TheKind_IsOneOfThree_AnyCase(string given, string stored) =>
        Raise(Planner, given).Kind.Should().Be(stored);

    [Theory]
    [InlineData("complaint")]
    [InlineData(null)]
    public void AnUnknownKind_IsRefused(string? kind) =>
        Service().Submit(Buyer, kind, "text", null).Outcome.Should().Be(FeedbackOutcome.Invalid);

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void AnItemWithoutText_IsRefused(string? text) =>
        Service().Submit(Buyer, FeedbackKind.Bug, text, null).Outcome.Should().Be(FeedbackOutcome.Invalid);

    [Fact]
    public void TextLongerThan4000Characters_IsRefused_AndNothingIsSaved()
    {
        var result = Service().Submit(Buyer, FeedbackKind.Bug, new string('x', FeedbackService.MaxTextLength + 1), null);

        result.Outcome.Should().Be(FeedbackOutcome.TooLong);
        Service().List(null, null).Should().BeEmpty();
        Service().Submit(Buyer, FeedbackKind.Bug, new string('x', FeedbackService.MaxTextLength), null)
            .Outcome.Should().Be(FeedbackOutcome.Saved);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("\"tab\"")]
    public void AContextThatIsNotAJsonObject_IsRefused(string context) =>
        Service().Submit(Buyer, FeedbackKind.Bug, "text", context).Outcome.Should().Be(FeedbackOutcome.Invalid);

    [Fact]
    public void AContextLongerThan2000Characters_IsRefused() =>
        Service().Submit(Buyer, FeedbackKind.Bug, "text", $$"""{"x":"{{new string('y', FeedbackService.MaxContextLength)}}"}""")
            .Outcome.Should().Be(FeedbackOutcome.TooLong);

    // ---- Listing -------------------------------------------------------------------------------

    [Fact]
    public void EveryoneSeesEveryItem_NewestFirst()
    {
        Raise(Buyer, text: "first");
        _now = Now.AddMinutes(5);
        Raise(Manager, text: "second");

        Service().List(null, null).Select(i => i.Text).Should().Equal("second", "first");
    }

    [Fact]
    public void TheList_CanBeNarrowedToAStatus_AndToMine()
    {
        var mine = Raise(Buyer, text: "mine");
        Raise(Planner, text: "theirs");
        Service().ChangeStatus(Manager, mine.Id, FeedbackStatus.Fixed, null).Outcome.Should().Be(FeedbackOutcome.Saved);

        Service().List(FeedbackStatus.Fixed, null).Select(i => i.Text).Should().Equal("mine");
        Service().List(FeedbackStatus.New, null).Select(i => i.Text).Should().Equal("theirs");
        Service().List(null, @"srxglobal\ABUYER").Select(i => i.Text).Should().Equal("mine");   // the account, any case
    }

    // ---- Status and answer: managers only ------------------------------------------------------

    [Fact]
    public void AManager_SetsTheStatusAndAnswer_AndIsRecordedAsWhoDidIt()
    {
        var item = Raise(Buyer);
        _now = Now.AddHours(2);

        var result = Service().ChangeStatus(Manager, item.Id, "IN-PROGRESS", "Looking at it today");

        result.Outcome.Should().Be(FeedbackOutcome.Saved);
        result.Item!.Status.Should().Be(FeedbackStatus.InProgress);
        result.Item.Response.Should().Be("Looking at it today");
        result.Item.StatusBy.Should().Be(@"SRXGLOBAL\amanager");
        result.Item.StatusUtc.Should().Be(Now.AddHours(2));
        result.Item.Text.Should().Be(item.Text);
    }

    [Fact]
    public void ChangingOnlyTheStatus_KeepsTheAnswerGivenBefore()
    {
        var item = Raise(Buyer);
        Service().ChangeStatus(Manager, item.Id, FeedbackStatus.InProgress, "Looking at it");

        Service().ChangeStatus(Manager, item.Id, FeedbackStatus.Fixed, null).Item!.Response.Should().Be("Looking at it");
    }

    [Theory]
    [InlineData(SupplyChainRole.Buyer)]
    [InlineData(SupplyChainRole.Planner)]
    public void SomeoneWhoIsNotAManager_CannotChangeTheStatus_EvenOfTheirOwnItem(SupplyChainRole role)
    {
        var caller = new SupplyChainCaller(@"SRXGLOBAL\abuyer", role, []);
        var item = Raise(caller);

        Service().ChangeStatus(caller, item.Id, FeedbackStatus.Fixed, "done").Outcome.Should().Be(FeedbackOutcome.Forbidden);
        Service().List(null, null).Single().Status.Should().Be(FeedbackStatus.New);
    }

    [Theory]
    [InlineData("closed")]
    [InlineData(null)]
    public void AnUnknownStatus_IsRefused(string? status) =>
        Service().ChangeStatus(Manager, Raise(Buyer).Id, status, null).Outcome.Should().Be(FeedbackOutcome.Invalid);

    [Fact]
    public void AnAnswerLongerThan2000Characters_IsRefused() =>
        Service().ChangeStatus(Manager, Raise(Buyer).Id, FeedbackStatus.Answered,
            new string('x', FeedbackService.MaxResponseLength + 1)).Outcome.Should().Be(FeedbackOutcome.TooLong);

    [Fact]
    public void AnItemThatDoesNotExist_IsNotFound() =>
        Service().ChangeStatus(Manager, 999, FeedbackStatus.Fixed, null).Outcome.Should().Be(FeedbackOutcome.NotFound);

    [Fact]
    public void TheStatuses_AreTheAgreedFive_InTheirOrder() =>
        FeedbackStatus.All.Should().Equal("new", "in-progress", "fixed", "wont-fix", "answered");
}
