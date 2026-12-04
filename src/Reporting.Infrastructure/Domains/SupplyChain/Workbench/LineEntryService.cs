using Microsoft.Data.Sqlite;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>
/// What a caller wants to change on a line's entry. A field left null is not touched; an empty or
/// blank string clears it.
/// </summary>
/// <param name="Expected">
/// Optional stale-screen check (LL-001, check 3). For each field listed, the value the caller's screen was
/// showing. If the field is being changed and no longer holds that value, nothing is saved and the result is
/// <see cref="EntryUpdateStatus.Conflict"/>. A bulk edit sends none and overwrites on purpose.
/// </param>
public sealed record EntryUpdate(
    string? Category = null,
    string? Details = null,
    string? PlannersNotes = null,
    IReadOnlyDictionary<EntryField, string?>? Expected = null);

public enum EntryUpdateStatus
{
    /// <summary>At least one field changed and was saved.</summary>
    Saved,

    /// <summary>Every sent value already matched, or none was sent. Nothing was written.</summary>
    NoChange,

    /// <summary>No such line, a month-order header row, or a line the caller may not see.</summary>
    NotFound,

    /// <summary>The caller can see the line but may not write one of the fields. Nothing was saved.</summary>
    Forbidden,

    /// <summary>The category is not on the menu (or was retired and is not already on the line).</summary>
    InvalidCategory,

    /// <summary>A text field is longer than <see cref="LineEntryService.MaxTextLength"/>.</summary>
    TooLong,

    /// <summary>
    /// The caller's screen was stale for a field being changed. <see cref="EntryUpdateResult.Entry"/> holds the
    /// current entry; <see cref="EntryUpdateResult.ChangedBy"/> and <c>ChangedUtc</c> say who last changed that field.
    /// </summary>
    Conflict,

    /// <summary>
    /// Another writer held the store's write lock past the wait limit. Nothing was saved; the caller answers
    /// 503 and the person simply saves again.
    /// </summary>
    Busy,
}

/// <param name="Field">The field a refusal is about (Forbidden, InvalidCategory, TooLong, Conflict).</param>
/// <param name="ChangedBy">On a Conflict: who last changed <paramref name="Field"/> (not necessarily who last touched the line).</param>
/// <param name="ChangedUtc">On a Conflict: when that change was made, as yyyy-MM-ddTHH:mm:ss.</param>
public sealed record EntryUpdateResult(
    EntryUpdateStatus Status, LineEntryRecord? Entry = null, string? Field = null, string? Message = null,
    string? ChangedBy = null, string? ChangedUtc = null);

/// <summary>
/// The rules behind PATCH …/rows/{key}/entry: who may write which field (<see cref="SupplyChainPermissions"/>),
/// that a category is on the menu, text length, and the optional stale-screen check.
///
/// Everything is read and written inside one <see cref="EntryTransaction"/>, so no guard is checked outside
/// the transaction that relies on it. A request is all-or-nothing: if any field is refused, none is saved.
/// A line the caller may not see is reported as not found, so a buyer cannot probe other buyers' lines.
/// </summary>
public sealed class LineEntryService(WorkbenchStore store, SupplyChainRules rules, Func<DateTime>? utcNow = null)
{
    /// <summary>Longest Details or Planners Notes accepted. A guard against pasted documents, not a business rule.</summary>
    public const int MaxTextLength = 1000;

    private const int SqliteBusy = 5;      // SQLITE_BUSY: the database file is locked by another connection
    private const int SqliteLocked = 6;    // SQLITE_LOCKED: a table in it is locked

    private readonly Func<DateTime> _utcNow = utcNow ?? (() => DateTime.UtcNow);

    /// <summary>
    /// Whether a key is one of the live row types (a PPW planned buy or an open PO line), which have no row in the
    /// Line table: their buyer comes from MOVEX as it is now.
    /// </summary>
    public static bool IsLiveKey(string? lineKey) =>
        PlannedBuyKey.TryParse(lineKey, out _, out _) || PoActionKey.TryParse(lineKey, out _);

    public EntryUpdateResult Update(SupplyChainCaller caller, string division, string lineKey, EntryUpdate update) =>
        Update(caller, division, lineKey, update, liveLine: null);

    /// <param name="liveLine">
    /// For a live key (<see cref="IsLiveKey"/>): the row as MOVEX holds it now, or null if MOVEX no longer holds it
    /// (the answer is then NotFound). Ignored for an MSP line, whose stored Line row is the truth.
    /// </param>
    public EntryUpdateResult Update(
        SupplyChainCaller caller, string division, string lineKey, EntryUpdate update, LineState? liveLine)
    {
        try
        {
            return UpdateCore(caller, division, lineKey, update, liveLine);
        }
        catch (SqliteException e) when (e.SqliteErrorCode is SqliteBusy or SqliteLocked)
        {
            // Another writer kept the lock past the wait limit. Nothing was committed.
            return new EntryUpdateResult(EntryUpdateStatus.Busy, Message:
                "The Workbench is busy saving someone else's change; please try again in a moment.");
        }
    }

    private EntryUpdateResult UpdateCore(
        SupplyChainCaller caller, string division, string lineKey, EntryUpdate update, LineState? liveLine)
    {
        if (IsLiveKey(lineKey) && liveLine is null)
            return new EntryUpdateResult(EntryUpdateStatus.NotFound);

        using var tx = IsLiveKey(lineKey)
            ? store.BeginEntryTransaction(division, lineKey, liveLine)
            : store.BeginEntryTransaction(division, lineKey);

        if (tx.Line is not { IsMoHeader: false } line || !caller.CanSee(line.Buyer))
            return new EntryUpdateResult(EntryUpdateStatus.NotFound);

        var current = tx.Current;
        var sent = new List<(EntryField Field, string? Value)>();
        if (update.Category is not null) sent.Add((EntryField.Category, Clean(update.Category)));
        if (update.Details is not null) sent.Add((EntryField.Details, Clean(update.Details)));
        if (update.PlannersNotes is not null) sent.Add((EntryField.PlannersNotes, Clean(update.PlannersNotes)));

        // 1. Permission: every field first, so a refused request writes nothing.
        foreach (var (field, _) in sent)
            if (!caller.CanEdit(field, line.Buyer, rules.ManagerOnlyBuyerCodes))
                return new EntryUpdateResult(EntryUpdateStatus.Forbidden, current, field.ToString(),
                    $"{caller.Role} may not change {field} on this line.");

        // 2. Valid values.
        var changes = new List<FieldChange>();
        foreach (var (field, value) in sent)
        {
            var old = Value(current, field);
            var newValue = value;

            if (value is not null && value.Length > MaxTextLength)
                return new EntryUpdateResult(EntryUpdateStatus.TooLong, current, field.ToString(),
                    $"{field} is longer than {MaxTextLength} characters.");

            if (field == EntryField.Category && value is not null)
            {
                if (string.Equals(value, old, StringComparison.OrdinalIgnoreCase))
                    newValue = old;   // already on the line: valid even if the menu has since retired it
                else
                {
                    newValue = CategoryView.AcceptedFor(lineKey)
                        .Select(view => tx.CanonicalCategory(value, view))
                        .FirstOrDefault(name => name is not null);
                    if (newValue is null)
                        return new EntryUpdateResult(EntryUpdateStatus.InvalidCategory, current, field.ToString(),
                            $"'{value}' is not on the Category menu for {CategoryView.Describe(CategoryView.ForLineKey(lineKey))}.");
                }
            }

            if (!string.Equals(newValue, old, StringComparison.Ordinal))
                changes.Add(new FieldChange(field, old, newValue));
        }

        // 3. Stale screen: only for fields that are actually changing.
        if (update.Expected is not null)
            foreach (var change in changes)
                if (update.Expected.TryGetValue(change.Field, out var expected) &&
                    !string.Equals(Clean(expected), change.OldValue, StringComparison.Ordinal))
                {
                    var last = tx.LastChange(change.Field);
                    var who = last?.ChangedBy ?? "someone else";
                    var when = last?.ChangedUtc;
                    return new EntryUpdateResult(EntryUpdateStatus.Conflict, current, change.Field.ToString(),
                        $"{change.Field} was changed by {who}{(when is null ? "" : $" at {when} UTC")} since it was loaded.",
                        last?.ChangedBy, last?.ChangedUtc);
                }

        if (changes.Count == 0)
            return new EntryUpdateResult(EntryUpdateStatus.NoChange, current);

        var saved = tx.Save(changes, caller.User, _utcNow());
        tx.Commit();
        return new EntryUpdateResult(EntryUpdateStatus.Saved, saved);
    }

    /// <summary>Trims; blank becomes null, which is how a field is cleared.</summary>
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Value(LineEntryRecord entry, EntryField field) => field switch
    {
        EntryField.Category => entry.Category,
        EntryField.Details => entry.Details,
        EntryField.PlannersNotes => entry.PlannersNotes,
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "Unknown entry field."),
    };
}
