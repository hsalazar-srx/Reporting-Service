using Dapper;
using Microsoft.Data.Sqlite;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>The part of a line the entry rules need: who holds it, and whether it is a real buyer line.</summary>
public sealed record LineState(string? Buyer, bool IsMoHeader, string? ClosedDate);

/// <summary>A buyer's, manager's or planner's entry against a line. Every field is null until someone sets it.</summary>
public sealed record LineEntryRecord(
    string? Category, string? Details, string? PlannersNotes, string? UpdatedBy, string? UpdatedUtc);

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
            .Query<LineEntryRecord>(
                "SELECT Category, Details, PlannersNotes, UpdatedBy, UpdatedUtc FROM LineEntry WHERE Division = @division AND LineKey = @lineKey;",
                new { division, lineKey }, transaction)
            .FirstOrDefault() ?? new LineEntryRecord(null, null, null, null, null);
    }

    /// <summary>The line, or null if the store has no such key.</summary>
    public LineState? Line { get; }

    /// <summary>The line's entry as it stands now; all null if nobody has written one.</summary>
    public LineEntryRecord Current { get; }

    /// <summary>The menu's spelling of an active category, or null if it is not on the menu or was retired.</summary>
    public string? CanonicalCategory(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : _connection.ExecuteScalar<string?>(
                "SELECT Name FROM Category WHERE Name = @name AND IsActive = 1;", new { name = name.Trim() }, _transaction);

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

    /// <summary>Writes the changed fields, one <c>EntryChange</c> row for each, and returns the entry as saved.</summary>
    public LineEntryRecord Save(IReadOnlyList<FieldChange> changes, string user, DateTime nowUtc)
    {
        var saved = Current with { UpdatedBy = user, UpdatedUtc = WorkbenchStore.Stamp(nowUtc) };
        foreach (var change in changes)
        {
            saved = change.Field switch
            {
                EntryField.Category => saved with { Category = change.NewValue },
                EntryField.Details => saved with { Details = change.NewValue },
                EntryField.PlannersNotes => saved with { PlannersNotes = change.NewValue },
                _ => throw new ArgumentOutOfRangeException(nameof(changes), change.Field, "Unknown entry field."),
            };
        }

        _connection.Execute("""
            INSERT INTO LineEntry (Division, LineKey, Category, Details, PlannersNotes, UpdatedBy, UpdatedUtc)
            VALUES (@Division, @LineKey, @Category, @Details, @PlannersNotes, @UpdatedBy, @UpdatedUtc)
            ON CONFLICT (Division, LineKey) DO UPDATE SET
                Category = excluded.Category, Details = excluded.Details, PlannersNotes = excluded.PlannersNotes,
                UpdatedBy = excluded.UpdatedBy, UpdatedUtc = excluded.UpdatedUtc;
            """,
            new
            {
                Division = _division, LineKey = _lineKey, saved.Category, saved.Details, saved.PlannersNotes,
                saved.UpdatedBy, saved.UpdatedUtc,
            },
            _transaction);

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
