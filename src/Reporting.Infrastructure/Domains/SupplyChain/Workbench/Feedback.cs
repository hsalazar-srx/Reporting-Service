using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>What an item is about. Fixed: the screen offers these three.</summary>
public static class FeedbackKind
{
    public const string Bug = "bug";
    public const string Idea = "idea";
    public const string Question = "question";

    public static readonly IReadOnlyList<string> All = [Bug, Idea, Question];

    /// <summary>The kind in its stored form, or null when it is not one of the three.</summary>
    public static string? Normalise(string? kind) =>
        All.FirstOrDefault(k => string.Equals(k, kind?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Where an item stands. A new item is "new"; managers move it on.</summary>
public static class FeedbackStatus
{
    public const string New = "new";
    public const string InProgress = "in-progress";
    public const string Fixed = "fixed";
    public const string WontFix = "wont-fix";
    public const string Answered = "answered";

    public static readonly IReadOnlyList<string> All = [New, InProgress, Fixed, WontFix, Answered];

    /// <summary>The status in its stored form, or null when it is not one of the five.</summary>
    public static string? Normalise(string? status) =>
        All.FirstOrDefault(s => string.Equals(s, status?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>An item of feedback as stored. Times are UTC.</summary>
/// <param name="Context">The JSON object the page sent with it (tab, filters, the row raised from), or null.</param>
public sealed record FeedbackItem(
    long Id,
    DateTime CreatedUtc,
    string CreatedBy,
    string Role,
    string Kind,
    string Text,
    string? Context,
    string Status,
    string? StatusBy,
    DateTime? StatusUtc,
    string? Response);

public enum FeedbackOutcome
{
    Saved,

    /// <summary>A kind, status or context that is not allowed, or no text.</summary>
    Invalid,

    TooLong,
    NotFound,

    /// <summary>Only managers change an item's status or answer it.</summary>
    Forbidden,

    /// <summary>The store was locked by another writer past the wait limit. Nothing was saved.</summary>
    Busy,
}

public sealed record FeedbackResult(FeedbackOutcome Outcome, FeedbackItem? Item = null, string? Message = null);

/// <summary>
/// Feedback and bugs raised from inside the Workbench (Hector, 2026-11-30: a form inside the module and a list with a
/// status per item). Anyone with a Workbench role raises items and sees them all: the team is small, so a duplicate is
/// spotted. Only managers, which includes IT through pur-admin, change the status and answer. The UAT testers use it,
/// including from test accounts, so their findings are not lost in e-mail.
/// </summary>
public sealed class FeedbackService(WorkbenchStore store, Func<DateTime>? utcNow = null)
{
    public const int MaxTextLength = 4000;
    public const int MaxResponseLength = 2000;
    public const int MaxContextLength = 2000;

    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const string BusyMessage = "The Workbench is busy saving someone else's change; please try again in a moment.";

    private readonly Func<DateTime> _utcNow = utcNow ?? (() => DateTime.UtcNow);

    public FeedbackResult Submit(SupplyChainCaller caller, string? kind, string? text, string? context)
    {
        var storedKind = FeedbackKind.Normalise(kind);
        if (storedKind is null)
            return Invalid($"kind must be one of: {string.Join(", ", FeedbackKind.All)}.");

        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return Invalid("Please write what happened or what you would like.");
        if (trimmed.Length > MaxTextLength)
            return new FeedbackResult(FeedbackOutcome.TooLong, Message: $"Please keep it under {MaxTextLength:N0} characters.");

        if (context is not null)
        {
            if (context.Length > MaxContextLength)
                return new FeedbackResult(FeedbackOutcome.TooLong, Message: $"context is over {MaxContextLength:N0} characters.");
            if (!IsJsonObject(context)) return Invalid("context must be a JSON object.");
        }

        return Saving(() => store.AddFeedback(Truncate(_utcNow()), caller.User, RoleName(caller.Role), storedKind, trimmed,
            context, FeedbackStatus.New));
    }

    /// <summary>Every item, newest first; <paramref name="status"/> must already be one of <see cref="FeedbackStatus.All"/>.</summary>
    public IReadOnlyList<FeedbackItem> List(string? status, string? createdBy) =>
        store.ListFeedback(FeedbackStatus.Normalise(status), string.IsNullOrWhiteSpace(createdBy) ? null : createdBy.Trim());

    /// <param name="response">The answer; null keeps the one given before.</param>
    public FeedbackResult ChangeStatus(SupplyChainCaller caller, long id, string? status, string? response)
    {
        if (caller.Role != SupplyChainRole.Manager)
            return new FeedbackResult(FeedbackOutcome.Forbidden, Message: "Only managers change the status of feedback.");

        var storedStatus = FeedbackStatus.Normalise(status);
        if (storedStatus is null)
            return Invalid($"status must be one of: {string.Join(", ", FeedbackStatus.All)}.");

        var answer = response?.Trim();
        if (answer is { Length: > MaxResponseLength })
            return new FeedbackResult(FeedbackOutcome.TooLong, Message: $"Please keep the answer under {MaxResponseLength:N0} characters.");

        try
        {
            var item = store.UpdateFeedbackStatus(id, storedStatus, answer, caller.User, Truncate(_utcNow()));
            return item is null
                ? new FeedbackResult(FeedbackOutcome.NotFound, Message: "No such feedback item.")
                : new FeedbackResult(FeedbackOutcome.Saved, item);
        }
        catch (SqliteException e) when (e.SqliteErrorCode is SqliteBusy or SqliteLocked)
        {
            return new FeedbackResult(FeedbackOutcome.Busy, Message: BusyMessage);
        }
    }

    private static FeedbackResult Saving(Func<FeedbackItem> save)
    {
        try
        {
            return new FeedbackResult(FeedbackOutcome.Saved, save());
        }
        catch (SqliteException e) when (e.SqliteErrorCode is SqliteBusy or SqliteLocked)
        {
            return new FeedbackResult(FeedbackOutcome.Busy, Message: BusyMessage);
        }
    }

    private static FeedbackResult Invalid(string message) => new(FeedbackOutcome.Invalid, Message: message);

    private static bool IsJsonObject(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Stored to the second, so what is returned equals what a later read gives.</summary>
    private static DateTime Truncate(DateTime utc) =>
        new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    private static string RoleName(SupplyChainRole role) => role.ToString().ToLowerInvariant();
}
