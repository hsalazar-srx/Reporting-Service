using Dapper;
using Microsoft.Data.Sqlite;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>The part of a line the entry rules need: who holds it, and whether it is a real buyer line.</summary>
public sealed record LineState(string? Buyer, bool IsMoHeader, string? ClosedDate);

/// <summary>Who last changed a field, and when (UTC, yyyy-MM-ddTHH:mm:ss).</summary>
public sealed record FieldStamp(string By, string Utc);

/// <summary>
/// A buyer's, manager's or planner's entry against a line. Every field is null until someone sets it. UpdatedBy and
/// UpdatedUtc are the line's last change; each field's own stamp says who last changed that field (schema 4,
/// 2026-12-04), null if nobody has since the field history began.
/// </summary>
public sealed record LineEntryRecord(
    string? Category, string? Details, string? PlannersNotes, string? UpdatedBy, string? UpdatedUtc,
    FieldStamp? CategoryUpdated = null, FieldStamp? DetailsUpdated = null, FieldStamp? PlannersNotesUpdated = null)
{
    public static readonly LineEntryRecord Empty = new(null, null, null, null, null);

    /// <summary>The entry with one field's value and stamp set.</summary>
    public LineEntryRecord With(EntryField field, string? value, FieldStamp stamp) => field switch
    {
        EntryField.Category => this with { Category = value, CategoryUpdated = stamp },
        EntryField.Details => this with { Details = value, DetailsUpdated = stamp },
        EntryField.PlannersNotes => this with { PlannersNotes = value, PlannersNotesUpdated = stamp },
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "Unknown entry field."),
    };
}

/// <summary>
/// A LineEntry row as SQLite holds it: each field's stamp in two columns. <see cref="Columns"/> lists them, so every
/// read selects the same set.
/// </summary>
internal sealed class StoredEntry
{
    public const string Columns = "Category, Details, PlannersNotes, UpdatedBy, UpdatedUtc, CategoryUpdatedBy, "
        + "CategoryUpdatedUtc, DetailsUpdatedBy, DetailsUpdatedUtc, PlannersNotesUpdatedBy, PlannersNotesUpdatedUtc";

    /// <summary>Filled only when a query selects them with <see cref="Columns"/>.</summary>
    public string Division { get; set; } = "";
    public string LineKey { get; set; } = "";
    public string? Category { get; set; }
    public string? Details { get; set; }
    public string? PlannersNotes { get; set; }
    public string? UpdatedBy { get; set; }
    public string? UpdatedUtc { get; set; }
    public string? CategoryUpdatedBy { get; set; }
    public string? CategoryUpdatedUtc { get; set; }
    public string? DetailsUpdatedBy { get; set; }
    public string? DetailsUpdatedUtc { get; set; }
    public string? PlannersNotesUpdatedBy { get; set; }
    public string? PlannersNotesUpdatedUtc { get; set; }

    public LineEntryRecord ToRecord() => new(Category, Details, PlannersNotes, UpdatedBy, UpdatedUtc,
        Stamp(CategoryUpdatedBy, CategoryUpdatedUtc), Stamp(DetailsUpdatedBy, DetailsUpdatedUtc),
        Stamp(PlannersNotesUpdatedBy, PlannersNotesUpdatedUtc));

    private static FieldStamp? Stamp(string? by, string? utc) => by is null || utc is null ? null : new FieldStamp(by, utc);

    /// <summary>The parameters an INSERT of <see cref="Columns"/> takes, for one entry.</summary>
    public static object Parameters(string division, string lineKey, LineEntryRecord e) => new
    {
        Division = division, LineKey = lineKey, e.Category, e.Details, e.PlannersNotes, e.UpdatedBy, e.UpdatedUtc,
        CategoryUpdatedBy = e.CategoryUpdated?.By, CategoryUpdatedUtc = e.CategoryUpdated?.Utc,
        DetailsUpdatedBy = e.DetailsUpdated?.By, DetailsUpdatedUtc = e.DetailsUpdated?.Utc,
        PlannersNotesUpdatedBy = e.PlannersNotesUpdated?.By, PlannersNotesUpdatedUtc = e.PlannersNotesUpdated?.Utc,
    };

    /// <summary>Inserts an entry, or replaces every column of the line's existing one.</summary>
    public const string Upsert = $"""
        INSERT INTO LineEntry (Division, LineKey, {Columns})
        VALUES (@Division, @LineKey, @Category, @Details, @PlannersNotes, @UpdatedBy, @UpdatedUtc, @CategoryUpdatedBy,
            @CategoryUpdatedUtc, @DetailsUpdatedBy, @DetailsUpdatedUtc, @PlannersNotesUpdatedBy, @PlannersNotesUpdatedUtc)
        ON CONFLICT (Division, LineKey) DO UPDATE SET
            Category = excluded.Category, Details = excluded.Details, PlannersNotes = excluded.PlannersNotes,
            UpdatedBy = excluded.UpdatedBy, UpdatedUtc = excluded.UpdatedUtc,
            CategoryUpdatedBy = excluded.CategoryUpdatedBy, CategoryUpdatedUtc = excluded.CategoryUpdatedUtc,
            DetailsUpdatedBy = excluded.DetailsUpdatedBy, DetailsUpdatedUtc = excluded.DetailsUpdatedUtc,
            PlannersNotesUpdatedBy = excluded.PlannersNotesUpdatedBy, PlannersNotesUpdatedUtc = excluded.PlannersNotesUpdatedUtc;
        """;
}

/// <summary>One field that changes in a save, with the value it replaces.</summary>
public sealed record FieldChange(EntryField Field, string? OldValue, string? NewValue);

/// <summary>
/// One write transaction over a single line's entry. It takes SQLite's write lock when it starts
/// (BEGIN IMMEDIATE), so everything read here — the line's buyer, the current entry, the Category
/// menu — is still true when <see cref="Save"/> writes. That closes the check-then-write gap (LL-001,
/// check 4): a sync that changes the buyer or a manager who retires a category cannot slip in between.
///
/// Dispose without <see cref="Commit"/> rolls everything back.
/// </summary>
public sealed class EntryTransaction : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private readonly string _division;
    private readonly string _lineKey;

    /// <param name="useLiveLine">
    /// True for a row with no Line row (PPW planned buy, open PO line): <paramref name="liveLine"/>, read from MOVEX by
    /// the caller, stands in for it. MOVEX is not under this lock, so that check is as of the read (at most the live
    /// cache window old); everything in the store still is.
    /// </param>
    internal EntryTransaction(SqliteConnection connection, SqliteTransaction transaction, string division, string lineKey,
        bool useLiveLine = false, LineState? liveLine = null)
    {
        _connection = connection;
        _transaction = transaction;
        _division = division;
        _lineKey = lineKey;

        Line = useLiveLine
            ? liveLine
            : connection
                .Query<(string? Buyer, long IsMoHeader, string? ClosedDate)>(
                    "SELECT Buyer, IsMoHeader, ClosedDate FROM Line WHERE Division = @division AND LineKey = @lineKey;",
                    new { division, lineKey }, transaction)
                .Select(l => new LineState(l.Buyer, l.IsMoHeader == 1, l.ClosedDate))
                .FirstOrDefault();

        Current = connection
            .Query<StoredEntry>(
                $"SELECT {StoredEntry.Columns} FROM LineEntry WHERE Division = @division AND LineKey = @lineKey;",
                new { division, lineKey }, transaction)
            .FirstOrDefault()?.ToRecord() ?? LineEntryRecord.Empty;
    }

    /// <summary>The line, or null if the store has no such key.</summary>
    public LineState? Line { get; }

    /// <summary>The line's entry as it stands now; all null if nobody has written one.</summary>
    public LineEntryRecord Current { get; }

    /// <summary>
    /// The menu's spelling of an active category offered on <paramref name="view"/>, or null if it is not on the menu,
    /// was retired, or belongs to other views.
    /// </summary>
    public string? CanonicalCategory(string? name, string view) =>
        WorkbenchStore.FindCategory(_connection, _transaction, name, view);

    /// <summary>Who last changed <paramref name="field"/> on this line, and when; null if it was never changed.</summary>
    public (string ChangedBy, string ChangedUtc)? LastChange(EntryField field)
    {
        var row = _connection
            .Query<(string ChangedBy, string ChangedUtc)>(
                "SELECT ChangedBy, ChangedUtc FROM EntryChange WHERE Division = @division AND LineKey = @lineKey AND Field = @field ORDER BY Id DESC LIMIT 1;",
                new { division = _division, lineKey = _lineKey, field = field.ToString() }, _transaction)
            .ToList();
        return row.Count == 0 ? null : row[0];
    }

    /// <summary>
    /// Writes the changed fields, one <c>EntryChange</c> row for each, and returns the entry as saved. Only the changed
    /// fields get a new stamp; the others keep who changed them last.
    /// </summary>
    public LineEntryRecord Save(IReadOnlyList<FieldChange> changes, string user, DateTime nowUtc)
    {
        var stamp = new FieldStamp(user, WorkbenchStore.Stamp(nowUtc));
        var saved = changes.Aggregate(Current with { UpdatedBy = stamp.By, UpdatedUtc = stamp.Utc },
            (entry, change) => entry.With(change.Field, change.NewValue, stamp));

        _connection.Execute(StoredEntry.Upsert, StoredEntry.Parameters(_division, _lineKey, saved), _transaction);

        _connection.Execute("""
            INSERT INTO EntryChange (Division, LineKey, Field, OldValue, NewValue, ChangedBy, ChangedUtc)
            VALUES (@Division, @LineKey, @Field, @OldValue, @NewValue, @ChangedBy, @ChangedUtc);
            """,
            changes.Select(c => new
            {
                Division = _division, LineKey = _lineKey, Field = c.Field.ToString(), c.OldValue, c.NewValue,
                ChangedBy = user, ChangedUtc = saved.UpdatedUtc,
            }),
            _transaction);

        return saved;
    }

    public void Commit() => _transaction.Commit();

    public void Dispose()
    {
        _transaction.Dispose();
        _connection.Dispose();
    }
}
