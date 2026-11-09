namespace Reporting.Api.Models;

/// <summary>
/// Body of PATCH api/v1/supplychain/buyer-view/entry. The line is named in the body, not the URL: a line key
/// looks like <c>9118010|ITEM|1</c> and an item code containing a slash would not survive IIS in a path.
///
/// A field left out (or null) is not changed; an empty string clears it.
/// </summary>
/// <param name="Division">MSP division, e.g. D for Melbourne.</param>
/// <param name="LineKey">The line's key, e.g. 9118010|ITEM1|1 (MO, item, occurrence).</param>
/// <param name="Category">A Category menu entry; empty clears it.</param>
/// <param name="Details">Details / Issue text; empty clears it.</param>
/// <param name="PlannersNotes">Planners Notes text (planners only); empty clears it.</param>
/// <param name="Expected">
/// Optional stale-screen check: for each field being changed, the value the screen was showing, keyed by
/// <c>category</c>, <c>details</c> or <c>plannersNotes</c>. A mismatch answers 409. Bulk edits leave it out.
/// </param>
public sealed record EntryUpdateRequest(
    string Division,
    string LineKey,
    string? Category,
    string? Details,
    string? PlannersNotes,
    Dictionary<string, string?>? Expected);

/// <summary>A line's entry. Fields are null until someone sets them.</summary>
public sealed record LineEntryDto(
    string? Category, string? Details, string? PlannersNotes, string? UpdatedBy, string? UpdatedUtc);

/// <param name="Status">"Saved", or "NoChange" when every value already matched.</param>
/// <param name="Entry">The line's entry after the request.</param>
/// <param name="CorrelationId">Request trace ID for support lookups.</param>
public sealed record EntrySavedResponse(string Status, LineEntryDto Entry, string CorrelationId);

/// <summary>
/// 409: the screen was stale for <paramref name="Field"/>. Says who last changed that field and when,
/// and carries the current entry so the screen can offer "keep theirs / use mine".
/// </summary>
public sealed record EntryConflictResponse(
    string Code,
    string Message,
    string Field,
    string? ChangedBy,
    string? ChangedUtc,
    LineEntryDto Entry,
    string CorrelationId,
    DateTime Timestamp);

/// <summary>One entry of the Category menu.</summary>
public sealed record CategoryDto(string Name, string? Example);
