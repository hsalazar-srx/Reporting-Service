using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Reporting.Api.Controllers;
using Reporting.Api.Models;
using Reporting.Infrastructure.Domains.SupplyChain.Workbench;

namespace Reporting.Tests.Domains.SupplyChain;

/// <summary>
/// POST, GET and PATCH api/v1/supplychain/workbench/feedback: who is calling comes from the trusted X-SC-* headers, as
/// for every Workbench endpoint; the rules themselves are <see cref="FeedbackServiceTests"/>.
/// </summary>
public sealed class WorkbenchFeedbackControllerTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"workbench-feedback-api-{Guid.NewGuid():N}.db");
    private readonly WorkbenchStore _store;

    public WorkbenchFeedbackControllerTests()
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

    private WorkbenchFeedbackController Controller(string? user = @"SRXGLOBAL\abuyer", string? role = "buyer",
        bool configured = true)
    {
        var controller = configured ? new WorkbenchFeedbackController(new FeedbackService(_store)) : new WorkbenchFeedbackController();
        var http = new DefaultHttpContext { TraceIdentifier = "trace-1" };
        if (user is not null) http.Request.Headers[SupplyChainCaller.UserHeader] = user;
        if (role is not null) http.Request.Headers[SupplyChainCaller.RoleHeader] = role;
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    private static T Body<T>(IActionResult result, int status) where T : class
    {
        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(status);
        return objectResult.Value.Should().BeAssignableTo<T>().Subject;
    }

    private static FeedbackCreateRequest Bug(string text = "The ETA column is empty", string? context = null) => new()
    {
        Kind = "bug",
        Text = text,
        Context = context is null ? null : JsonDocument.Parse(context).RootElement.Clone(),
    };

    private FeedbackDto Raise(string user = @"SRXGLOBAL\abuyer", string role = "buyer") =>
        Body<FeedbackSavedResponse>(Controller(user, role).Create(Bug()), 201).Item;

    [Fact]
    public void Create_SavesTheItem_AsTheCaller_With201()
    {
        var saved = Body<FeedbackSavedResponse>(
            Controller().Create(Bug(context: """{"tab":"workbench","lineKey":"9118010|ITEM1|1"}""")), 201);

        saved.Item.CreatedBy.Should().Be(@"SRXGLOBAL\abuyer");
        saved.Item.Role.Should().Be("buyer");
        saved.Item.Status.Should().Be("new");
        saved.Item.Context.Should().Contain("9118010|ITEM1|1");
        saved.CorrelationId.Should().Be("trace-1");
    }

    [Theory]
    [InlineData(null, "buyer")]
    [InlineData(@"SRXGLOBAL\abuyer", "admin")]
    public void Create_WithoutAKnownIdentity_Is400(string? user, string? role) =>
        Body<ErrorResponse>(Controller(user, role).Create(Bug()), 400).Code.Should().Be("IDENTITY_REQUIRED");

    [Fact]
    public void Create_TooLongText_Is400TextTooLong() =>
        Body<ErrorResponse>(Controller().Create(Bug(new string('x', FeedbackService.MaxTextLength + 1))), 400)
            .Code.Should().Be("TEXT_TOO_LONG");

    [Fact]
    public void Create_AnUnknownKind_Is400() =>
        Body<ErrorResponse>(Controller().Create(new FeedbackCreateRequest { Kind = "complaint", Text = "x" }), 400)
            .Code.Should().Be("PARAMETER_VALIDATION_FAILED");

    [Fact]
    public void List_ShowsEveryItem_WithTheKindsAndStatusesForTheScreen()
    {
        Raise();
        Raise(@"SRXGLOBAL\aplanner", "planner");

        var list = Body<FeedbackListResponse>(Controller().List(new FeedbackListRequest()), 200);

        list.Items.Should().HaveCount(2);
        list.Kinds.Should().Equal("bug", "idea", "question");
        list.Statuses.Should().Equal(FeedbackStatus.All);
    }

    [Fact]
    public void List_Mine_IsTheCallersOwnItems()
    {
        Raise();
        Raise(@"SRXGLOBAL\aplanner", "planner");

        Body<FeedbackListResponse>(Controller().List(new FeedbackListRequest { Mine = true }), 200)
            .Items.Should().ContainSingle().Which.CreatedBy.Should().Be(@"SRXGLOBAL\abuyer");
    }

    [Fact]
    public void List_AnUnknownStatus_Is400() =>
        Body<ErrorResponse>(Controller().List(new FeedbackListRequest { Status = "closed" }), 400)
            .Code.Should().Be("PARAMETER_VALIDATION_FAILED");

    [Fact]
    public void Update_ByAManager_SetsStatusAndAnswer()
    {
        var item = Raise();

        var saved = Body<FeedbackSavedResponse>(Controller(@"SRXGLOBAL\amanager", "manager")
            .Update(item.Id, new FeedbackUpdateRequest { Status = "fixed", Response = "Fixed in today's release" }), 200);

        saved.Item.Status.Should().Be("fixed");
        saved.Item.Response.Should().Be("Fixed in today's release");
        saved.Item.StatusBy.Should().Be(@"SRXGLOBAL\amanager");
    }

    [Fact]
    public void Update_BySomeoneWhoIsNotAManager_Is403() =>
        Body<ErrorResponse>(Controller().Update(Raise().Id, new FeedbackUpdateRequest { Status = "fixed" }), 403)
            .Code.Should().Be("FEEDBACK_MANAGERS_ONLY");

    [Fact]
    public void Update_AnItemThatDoesNotExist_Is404() =>
        Body<ErrorResponse>(Controller(@"SRXGLOBAL\amanager", "manager").Update(999, new FeedbackUpdateRequest { Status = "fixed" }), 404)
            .Code.Should().Be("FEEDBACK_NOT_FOUND");

    [Fact]
    public void WithoutTheWorkbenchStore_EveryCallIs503()
    {
        Body<ErrorResponse>(Controller(configured: false).Create(Bug()), 503).Code.Should().Be("WORKBENCH_NOT_CONFIGURED");
        Body<ErrorResponse>(Controller(configured: false).List(new FeedbackListRequest()), 503).Code.Should().Be("WORKBENCH_NOT_CONFIGURED");
        Body<ErrorResponse>(Controller(configured: false).Update(1, new FeedbackUpdateRequest()), 503).Code.Should().Be("WORKBENCH_NOT_CONFIGURED");
    }
}
