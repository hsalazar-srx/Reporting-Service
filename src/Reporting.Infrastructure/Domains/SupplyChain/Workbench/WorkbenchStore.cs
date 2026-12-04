using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using Reporting.Infrastructure.Domains.SupplyChain.MspOutput;

namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>What one sync did to the store.</summary>
public sealed record SyncRunResult(
    string Division,
    string FileName,
    string Result,
    string? Message,
    int RowsRead = 0,
    int LinesNew = 0,
    int LinesUpdated = 0,
    int LinesClosed = 0,
    int LinesReopened = 0)
{
    public const string Applied = "Applied";
    public const string Skipped = "Skipped";
    public const string Failed = "Failed";
}

/// <summary>
/// The MSP file a division's lines come from: the last one applied. WrittenAt is the file's write time on the share,
/// in the server's local time (Melbourne), as the sync records it.
/// </summary>
public sealed record MspFileApplied(string FileName, DateTime WrittenAt);

/// <summary>One buyer's figure for one bucket of a day. Cards are Kind "Card" with the card's name as the bucket.</summary>
public sealed record DailyCountRow(string Buyer, string Kind, string Bucket, int Count)
{
    public const string CardKind = "Card";
    public const string OpenKind = "Open";
    public const string OpenBucket = "Lines";
}

/// <summary>A day's figure for one bucket, summed over the buyers asked about.</summary>
public sealed record DailyTotal(DateOnly Day, string Kind, string Bucket, int Count);

/// <summary>
/// The Workbench's own SQLite file: the lines MSP reports (refreshed by each sync), the buyers'
/// entries against them, a log of every buyer edit, and a record of each sync.
///
/// This is the only thing Reporting-Service writes; its sources (MOVEX, DBSRV, the MSP output
/// folder on SRXAPP03) stay read-only. Only Reporting-Service opens the file.
///
/// Lines are keyed by division + <see cref="MspOutputLine.Key"/> (MOVEX identifiers), so buyer
/// entries survive every sync and can move to Oskar unchanged. Dates are stored as yyyy-MM-dd text.
/// </summary>
public sealed class WorkbenchStore(string databasePath, int busyTimeoutSeconds = 5)
{
    /// <summary>
    /// 1: first release. 2: Category entries say which views they are offered on (<see cref="CategoryView"/>).
    /// 3: the Feedback table (feedback and bugs raised from the Workbench, 2026-12-03).
    /// 4: LineEntry keeps who last changed each field and when, filled once from EntryChange (2026-12-04).
    /// </summary>
    public const int SchemaVersion = 4;

    /// <summary>The per-field stamp columns schema 4 adds to LineEntry, with the field each belongs to.</summary>
    private static readonly (string Field, string By, string Utc)[] FieldStampColumns =
    [
        (nameof(EntryField.Category), "CategoryUpdatedBy", "CategoryUpdatedUtc"),
        (nameof(EntryField.Details), "DetailsUpdatedBy", "DetailsUpdatedUtc"),
        (nameof(EntryField.PlannersNotes), "PlannersNotesUpdatedBy", "PlannersNotesUpdatedUtc"),
    ];

    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Pooling = false, // release the file between operations so backups and tests can copy or delete it
        // How long a command waits for another writer's lock before failing with "database is locked".
        // Microsoft.Data.Sqlite retries on this timeout (default 30 s) and ignores PRAGMA busy_timeout.
        DefaultTimeout = WaitLimit(busyTimeoutSeconds),
    }.ToString();

    /// <summary>
    /// A lock wait of 0 would mean "wait forever" to ADO.NET, so a misread setting could freeze every save;
    /// at least one second is required.
    /// </summary>
    private static int WaitLimit(int seconds) =>
        seconds >= 1
            ? seconds
            : throw new ArgumentOutOfRangeException("busyTimeoutSeconds", seconds,
                "The lock wait limit must be at least 1 second; 0 would wait forever.");

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    /// <summary>Creates the tables if they don't exist and switches the file to WAL mode. Safe to call every start.</summary>
    public void EnsureSchema()
    {
        using var connection = Open();
        connection.Execute("PRAGMA journal_mode = WAL;");
        connection.Execute("""
            CREATE TABLE IF NOT EXISTS SchemaInfo (Version INTEGER NOT NULL);

            CREATE TABLE IF NOT EXISTS SyncRun (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                Division      TEXT NOT NULL,
                FileName      TEXT NOT NULL,
                FileWrittenAt TEXT NOT NULL,
                RunDate       TEXT NOT NULL,
                StartedUtc    TEXT NOT NULL,
                FinishedUtc   TEXT NOT NULL,
                Result        TEXT NOT NULL,
                Message       TEXT,
                RowsRead      INTEGER NOT NULL,
                LinesNew      INTEGER NOT NULL,
                LinesUpdated  INTEGER NOT NULL,
                LinesClosed   INTEGER NOT NULL,
                LinesReopened INTEGER NOT NULL);

            CREATE TABLE IF NOT EXISTS Line (
                Division         TEXT NOT NULL,
                LineKey          TEXT NOT NULL,
                IsMoHeader       INTEGER NOT NULL,
                MoOrder          TEXT NOT NULL,
                Occurrence       INTEGER NOT NULL,
                MoStartDate      TEXT,
                Item             TEXT NOT NULL,
                OrderNo          TEXT,
                Status           TEXT,
                ReqQty           REAL,
                QtyShort         REAL,
                RefOrder         TEXT,
                PlannedDate      TEXT,
                EnteredDate      TEXT,
                MatDue           TEXT,
                Supplier         TEXT,
                Description      TEXT,
                Buyer            TEXT,
                Customer         TEXT,
                BuyStatus        TEXT,
                Type             TEXT,
                CustomerSupplied TEXT,
                LeadTimeDays     INTEGER,
                PoLine           TEXT,
                MpnPrime         TEXT,
                MfrPrime         TEXT,
                MpnAlternative   TEXT,
                FirstSeenDate    TEXT NOT NULL,
                LastSeenDate     TEXT NOT NULL,
                LastSyncRunId    INTEGER NOT NULL,
                ClosedDate       TEXT,
                PRIMARY KEY (Division, LineKey));

            CREATE INDEX IF NOT EXISTS IX_Line_Buyer ON Line (Division, Buyer, ClosedDate);

            CREATE TABLE IF NOT EXISTS LineEntry (
                Division      TEXT NOT NULL,
                LineKey       TEXT NOT NULL,
                Category      TEXT,
                Details       TEXT,
                PlannersNotes TEXT,
                UpdatedBy     TEXT NOT NULL,
                UpdatedUtc    TEXT NOT NULL,
                -- Who last changed each field, and when (schema 4). The two columns above are the line's last change.
                CategoryUpdatedBy       TEXT,
                CategoryUpdatedUtc      TEXT,
                DetailsUpdatedBy        TEXT,
                DetailsUpdatedUtc       TEXT,
                PlannersNotesUpdatedBy  TEXT,
                PlannersNotesUpdatedUtc TEXT,
                PRIMARY KEY (Division, LineKey));

            CREATE TABLE IF NOT EXISTS EntryChange (
                Id         INTEGER PRIMARY KEY AUTOINCREMENT,
                Division   TEXT NOT NULL,
                LineKey    TEXT NOT NULL,
                Field      TEXT NOT NULL,
                OldValue   TEXT,
                NewValue   TEXT,
                ChangedBy  TEXT NOT NULL,
                ChangedUtc TEXT NOT NULL);

            CREATE INDEX IF NOT EXISTS IX_EntryChange_Line ON EntryChange (Division, LineKey);

            -- The menu buyers choose a Category from. Retired entries stay so old values remain readable.
            -- Views: where the entry is offered, comma-separated (msp, ppw, po).
            CREATE TABLE IF NOT EXISTS Category (
                Name      TEXT NOT NULL COLLATE NOCASE PRIMARY KEY,
                SortOrder INTEGER NOT NULL,
                Example   TEXT,
                IsActive  INTEGER NOT NULL DEFAULT 1,
                Views     TEXT NOT NULL DEFAULT 'msp');

            -- Exceptions to "the Windows account name is the MOVEX buyer code" (people who cover several codes).
            CREATE TABLE IF NOT EXISTS BuyerAccount (
                WindowsUser TEXT NOT NULL,
                BuyerCode   TEXT NOT NULL,
                PRIMARY KEY (WindowsUser, BuyerCode));

            -- One row per day, buyer and bucket, written at each sync; feeds the dashboard trend.
            CREATE TABLE IF NOT EXISTS DailyCount (
                CountDate TEXT NOT NULL,
                Division  TEXT NOT NULL,
                Buyer     TEXT NOT NULL,
                Kind      TEXT NOT NULL,
                Bucket    TEXT NOT NULL,
                Count     INTEGER NOT NULL,
                PRIMARY KEY (CountDate, Division, Buyer, Kind, Bucket));

            -- How many months of MO starts the MSP file behind a backfilled day held (NULL = the name did not say).
            -- A day the sync wrote has no row here: its range is read from the file the sync applied (SyncRun).
            CREATE TABLE IF NOT EXISTS DailyScope (
                CountDate   TEXT NOT NULL,
                Division    TEXT NOT NULL,
                RangeMonths INTEGER,
                PRIMARY KEY (CountDate, Division));

            -- Notes against a PPW planned buy, kept per warehouse + item so they survive renumbering.
            CREATE TABLE IF NOT EXISTS PlannedBuyEntry (
                Warehouse     TEXT NOT NULL,
                Item          TEXT NOT NULL,
                Category      TEXT,
                Details       TEXT,
                PlannersNotes TEXT,
                UpdatedBy     TEXT NOT NULL,
                UpdatedUtc    TEXT NOT NULL,
                PRIMARY KEY (Warehouse, Item));

            -- Feedback and bugs raised from the Workbench (schema 3). Context is the JSON the page sent with it.
            CREATE TABLE IF NOT EXISTS Feedback (
                Id         INTEGER PRIMARY KEY AUTOINCREMENT,
                CreatedUtc TEXT NOT NULL,
                CreatedBy  TEXT NOT NULL,
                Role       TEXT NOT NULL,
                Kind       TEXT NOT NULL,
                Text       TEXT NOT NULL,
                Context    TEXT,
                Status     TEXT NOT NULL,
                StatusBy   TEXT,
                StatusUtc  TEXT,
                Response   TEXT);
            """);

        var version = connection.ExecuteScalar<int?>("SELECT MAX(Version) FROM SchemaInfo;");
        if (version is null)
        {
            connection.Execute("INSERT INTO SchemaInfo (Version) VALUES (@SchemaVersion);", new { SchemaVersion });
            return;
        }

        if (version > SchemaVersion)
            throw new InvalidOperationException(
                $"Workbench database {databasePath} is schema version {version}; this build knows only up to {SchemaVersion}.");
        if (version < 2)
            UpgradeToVersion2(connection);
        if (version < 3)
            // The Feedback table was created above; only the version moves, so an older build refuses the file.
            connection.Execute("UPDATE SchemaInfo SET Version = 3;");
        if (version < 4)
            UpgradeToVersion4(connection);
    }

    /// <summary>
    /// Schema 4 keeps who last changed each field. The columns are added to an existing LineEntry and filled from each
    /// field's latest EntryChange row of the same division and line, which is who changed it last. A field with no history
    /// keeps no stamp. Runs in one transaction with the version change, so a later save is never overwritten by it.
    /// </summary>
    private static void UpgradeToVersion4(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();

        var columns = connection.Query<string>("SELECT name FROM pragma_table_info('LineEntry');", transaction: transaction)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, by, utc) in FieldStampColumns)
            foreach (var column in new[] { by, utc }.Where(c => !columns.Contains(c)))
                connection.Execute($"ALTER TABLE LineEntry ADD COLUMN {column} TEXT;", transaction: transaction);

        // Column names are this class's constants; the field name is a bound parameter.
        foreach (var (field, by, utc) in FieldStampColumns)
            connection.Execute($"""
                UPDATE LineEntry SET
                    {by} = (SELECT c.ChangedBy FROM EntryChange c
                             WHERE c.Division = LineEntry.Division AND c.LineKey = LineEntry.LineKey AND c.Field = @field
                             ORDER BY c.Id DESC LIMIT 1),
                    {utc} = (SELECT c.ChangedUtc FROM EntryChange c
                             WHERE c.Division = LineEntry.Division AND c.LineKey = LineEntry.LineKey AND c.Field = @field
                             ORDER BY c.Id DESC LIMIT 1);
                """, new { field }, transaction);

        connection.Execute("UPDATE SchemaInfo SET Version = 4;", transaction: transaction);
        transaction.Commit();
    }

    /// <summary>
    /// Schema 1 had one Category menu, for MSP lines. Its entries keep "msp"; the default menu's entries are then merged
    /// in once: an existing name gains the default's views, a missing one is added at the end. Retired entries stay
    /// retired. Runs in one transaction with the version change, so it happens exactly once.
    /// </summary>
    private static void UpgradeToVersion2(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();

        var columns = connection.Query<string>("SELECT name FROM pragma_table_info('Category');", transaction: transaction);
        if (!columns.Contains("Views", StringComparer.OrdinalIgnoreCase))
            connection.Execute("ALTER TABLE Category ADD COLUMN Views TEXT NOT NULL DEFAULT 'msp';", transaction: transaction);

        // An empty menu was never seeded: the seed at start-up fills it with the whole default menu.
        if (connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Category;", transaction: transaction) > 0)
            foreach (var entry in CategoryMenu.Default)
            {
                var stored = connection.ExecuteScalar<string?>(
                    "SELECT Views FROM Category WHERE Name = @name;", new { name = entry.Name }, transaction);
                if (stored is not null)
                    connection.Execute("UPDATE Category SET Views = @views WHERE Name = @name;",
                        new { name = entry.Name, views = CategoryView.Join(CategoryView.Split(stored).Concat(entry.Views)) },
                        transaction);
                else
                    connection.Execute("""
                        INSERT INTO Category (Name, SortOrder, Example, IsActive, Views)
                        SELECT @name, COALESCE(MAX(SortOrder), 0) + 1, @example, 1, @views FROM Category;
                        """, new { name = entry.Name, example = entry.Example, views = CategoryView.Join(entry.Views) },
                        transaction);
            }

        connection.Execute("UPDATE SchemaInfo SET Version = 2;", transaction: transaction);
        transaction.Commit();
    }

    // ---- Reading lines -------------------------------------------------------------------------

    /// <summary>
    /// One page of stored lines with their entries, for the Workbench list. Month-order header rows are never
    /// returned. Every filter value is a bound parameter and the sort is chosen from <see cref="LineSort"/>.
    /// </summary>
    public LinePage QueryLines(LineQuery query) => ReadLines(query, paged: true);

    /// <summary>
    /// Every line matching the query's scope and filters, in its sort order, ignoring its page. For the views
    /// that depend on live MOVEX data (OK/NG), which can only be filtered once the whole set is known.
    /// A Division holds about 10,000 open lines, so this is bounded.
    /// </summary>
    public LinePage QueryAllLines(LineQuery query) => ReadLines(query, paged: false);

    private LinePage ReadLines(LineQuery query, bool paged)
    {
        var parameters = new DynamicParameters();
        parameters.Add("division", query.Division);

        var where = new List<string> { "l.Division = @division", "l.IsMoHeader = 0" };

        if (query.OwnerCodes is not null)
        {
            var codes = query.OwnerCodes.Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length > 0).Distinct().ToList();
            if (codes.Count == 0) return new LinePage([], 0);
            where.Add("UPPER(TRIM(l.Buyer)) IN @ownerCodes");
            parameters.Add("ownerCodes", codes);
        }

        if (!string.IsNullOrWhiteSpace(query.Buyer))
        {
            where.Add("UPPER(TRIM(l.Buyer)) = @buyer");
            parameters.Add("buyer", query.Buyer.Trim().ToUpperInvariant());
        }
        if (!string.IsNullOrWhiteSpace(query.Type))
        {
            where.Add("l.Type = @type COLLATE NOCASE");
            parameters.Add("type", query.Type.Trim());
        }
        if (!string.IsNullOrWhiteSpace(query.Category))
        {
            where.Add("e.Category = @category COLLATE NOCASE");
            parameters.Add("category", query.Category.Trim());
        }
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            // % and _ are ordinary characters in a part number, so they are escaped rather than treated as wildcards.
            var text = query.Search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            where.Add("(" + string.Join(" OR ", SearchColumns.Select(column => $"l.{column} LIKE @search ESCAPE '\\'")) + ")");
            parameters.Add("search", $"%{text}%");
        }
        if (!query.IncludeGone)
            where.Add("l.ClosedDate IS NULL");

        var from = """
            FROM Line l
            LEFT JOIN LineEntry e ON e.Division = l.Division AND e.LineKey = l.LineKey
            """;
        var filter = string.Join(" AND ", where);

        // Ties are broken by the key, so a row can neither repeat nor vanish between two pages.
        var order = $"{SortColumn(query.Sort)} {(query.Descending ? "DESC" : "ASC")}, l.LineKey ASC";
        // SQLite reads a negative LIMIT as "no limit".
        parameters.Add("size", paged ? query.EffectivePageSize : -1);
        parameters.Add("offset", paged ? (query.EffectivePage - 1) * query.EffectivePageSize : 0);

        using var connection = Open();
        var total = connection.ExecuteScalar<int>($"SELECT COUNT(*) {from} WHERE {filter};", parameters);
        var rows = connection.Query<StoredLineRow>($"""
            SELECT l.LineKey, l.MoOrder, l.MoStartDate, l.Item, l.Description, l.Supplier, l.Customer, l.Buyer,
                   l.Type, l.Status, l.BuyStatus, l.ReqQty, l.QtyShort, l.PlannedDate, l.PoLine, l.ClosedDate,
                   l.LeadTimeDays, e.Category, e.Details, e.PlannersNotes, e.UpdatedBy, e.UpdatedUtc,
                   e.CategoryUpdatedBy, e.CategoryUpdatedUtc, e.DetailsUpdatedBy, e.DetailsUpdatedUtc,
                   e.PlannersNotesUpdatedBy, e.PlannersNotesUpdatedUtc
            {from}
            WHERE {filter}
            ORDER BY {order}
            LIMIT @size OFFSET @offset;
            """, parameters);

        return new LinePage(rows.Select(r => r.ToLine()).ToList(), total);
    }

    /// <summary>The Line columns a search box looks in. Fixed names, never caller text.</summary>
    private static readonly string[] SearchColumns = ["Item", "MoOrder", "Description", "Supplier", "Customer", "PoLine"];

    private static string SortColumn(LineSort sort) => sort switch
    {
        LineSort.MoStartDate => "l.MoStartDate",
        LineSort.Item => "l.Item COLLATE NOCASE",
        LineSort.Buyer => "l.Buyer COLLATE NOCASE",
        LineSort.Supplier => "l.Supplier COLLATE NOCASE",
        LineSort.Customer => "l.Customer COLLATE NOCASE",
        LineSort.Type => "l.Type COLLATE NOCASE",
        LineSort.Status => "l.Status COLLATE NOCASE",
        LineSort.PlannedDate => "l.PlannedDate",
        LineSort.Category => "e.Category COLLATE NOCASE",
        LineSort.Updated => "e.UpdatedUtc",
        _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, "Unknown sort column."),
    };

    /// <summary>A joined Line + LineEntry row as SQLite returns it: dates as text, quantities as REAL.</summary>
    private sealed class StoredLineRow
    {
        public string LineKey { get; set; } = "";
        public string MoOrder { get; set; } = "";
        public string? MoStartDate { get; set; }
        public string Item { get; set; } = "";
        public string? Description { get; set; }
        public string? Supplier { get; set; }
        public string? Customer { get; set; }
        public string? Buyer { get; set; }
        public string? Type { get; set; }
        public string? Status { get; set; }
        public string? BuyStatus { get; set; }
        public double? ReqQty { get; set; }
        public double? QtyShort { get; set; }
        public string? PlannedDate { get; set; }
        public string? PoLine { get; set; }
        public string? ClosedDate { get; set; }
        public long? LeadTimeDays { get; set; }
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

        public WorkbenchLine ToLine() => new(
            LineKey, MoOrder, ParseDay(MoStartDate), Item, Description, Supplier, Customer, Buyer, Type, Status, BuyStatus,
            ReqQty is null ? null : (decimal)ReqQty, QtyShort is null ? null : (decimal)QtyShort,
            ParseDay(PlannedDate), PoLine, ParseDay(ClosedDate),
            new StoredEntry
            {
                Category = Category, Details = Details, PlannersNotes = PlannersNotes, UpdatedBy = UpdatedBy,
                UpdatedUtc = UpdatedUtc, CategoryUpdatedBy = CategoryUpdatedBy, CategoryUpdatedUtc = CategoryUpdatedUtc,
                DetailsUpdatedBy = DetailsUpdatedBy, DetailsUpdatedUtc = DetailsUpdatedUtc,
                PlannersNotesUpdatedBy = PlannersNotesUpdatedBy, PlannersNotesUpdatedUtc = PlannersNotesUpdatedUtc,
            }.ToRecord(),
            LeadTimeDays is null ? null : (int)LeadTimeDays);

        private static DateOnly? ParseDay(string? text) =>
            text is null ? null : DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    // ---- Line entries --------------------------------------------------------------------------

    /// <summary>
    /// Starts a write transaction over one line's entry. It takes the write lock straight away, so the
    /// checks made before saving cannot be overtaken by another writer. Dispose it; commit to keep the changes.
    /// </summary>
    public EntryTransaction BeginEntryTransaction(string division, string lineKey) =>
        BeginEntryTransaction(division, lineKey, liveLine: null, useLiveLine: false);

    /// <summary>
    /// The same, for a row that has no Line row (a PPW planned buy or an open PO line): <paramref name="liveLine"/> is
    /// the row as MOVEX holds it now, read by the caller.
    /// </summary>
    public EntryTransaction BeginEntryTransaction(string division, string lineKey, LineState? liveLine) =>
        BeginEntryTransaction(division, lineKey, liveLine, useLiveLine: true);

    private EntryTransaction BeginEntryTransaction(string division, string lineKey, LineState? liveLine, bool useLiveLine)
    {
        var connection = Open();
        try
        {
            return new EntryTransaction(connection, connection.BeginTransaction(deferred: false), division, lineKey,
                useLiveLine, liveLine);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The entries written against the given keys in a division, for rows the store does not hold (PPW planned buys,
    /// open PO lines). Keys with no entry are absent from the answer.
    /// </summary>
    public IReadOnlyDictionary<string, LineEntryRecord> ReadEntries(string division, IReadOnlyCollection<string> lineKeys)
    {
        var found = new Dictionary<string, LineEntryRecord>(StringComparer.Ordinal);
        if (lineKeys.Count == 0) return found;

        using var connection = Open();
        // SQLite allows 32,766 parameters; a division's open PO lines are a few thousand, so chunks of 900 stay far below.
        foreach (var chunk in lineKeys.Distinct(StringComparer.Ordinal).Chunk(900))
        {
            var rows = connection.Query<StoredEntry>($"""
                SELECT LineKey, {StoredEntry.Columns}
                  FROM LineEntry
                 WHERE Division = @division AND LineKey IN @keys;
                """, new { division, keys = chunk });
            foreach (var r in rows)
                found[r.LineKey] = r.ToRecord();
        }
        return found;
    }

    // ---- Category menu -------------------------------------------------------------------------

    /// <summary>Fills an empty menu. Does nothing once it has any entry, so managers' changes survive a restart.</summary>
    public void SeedCategories(IEnumerable<CategorySeed> entries)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (connection.ExecuteScalar<long>("SELECT COUNT(*) FROM Category;", transaction: transaction) > 0) return;

        var order = 0;
        connection.Execute(
            "INSERT INTO Category (Name, SortOrder, Example, IsActive, Views) VALUES (@Name, @SortOrder, @Example, 1, @Views);",
            entries.Select(e => new { Name = e.Name.Trim(), SortOrder = ++order, e.Example, Views = CategoryView.Join(e.Views) }),
            transaction);
        transaction.Commit();
    }

    /// <summary>The same, for entries that apply everywhere: each is offered on every view.</summary>
    public void SeedCategories(IEnumerable<(string Name, string? Example)> entries) =>
        SeedCategories(entries.Select(e => new CategorySeed(e.Name, e.Example, CategoryView.All)));

    /// <summary>The menu in order, with each entry's views. Retired entries are left out unless asked for.</summary>
    public IReadOnlyList<CategoryEntry> GetCategories(bool includeRetired = false)
    {
        using var connection = Open();
        return connection
            .Query<(string Name, string? Example, long IsActive, string Views)>(
                "SELECT Name, Example, IsActive, Views FROM Category WHERE IsActive = 1 OR @includeRetired = 1 ORDER BY SortOrder;",
                new { includeRetired = includeRetired ? 1 : 0 })
            .Select(c => new CategoryEntry(c.Name, c.Example, c.IsActive == 1, CategoryView.Split(c.Views)))
            .ToList();
    }

    /// <summary>
    /// Adds an entry at the end of the menu, offered on <paramref name="views"/> (every view if none are given).
    /// False if the name is already there, whatever its case.
    /// </summary>
    public bool AddCategory(string name, string? example, IReadOnlyCollection<string>? views = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("A category needs a name.", nameof(name));
        var stored = CategoryView.Join(views is { Count: > 0 } ? views : CategoryView.All);
        if (stored.Length == 0)
            throw new ArgumentException($"Views must be among: {string.Join(", ", CategoryView.All)}.", nameof(views));

        using var connection = Open();
        return connection.Execute("""
            INSERT OR IGNORE INTO Category (Name, SortOrder, Example, IsActive, Views)
            SELECT @name, COALESCE(MAX(SortOrder), 0) + 1, @example, 1, @views FROM Category;
            """, new { name = name.Trim(), example, views = stored }) > 0;
    }

    /// <summary>
    /// Takes an entry off the menu. It stays in the table so lines already using it still read correctly.
    /// False if there is no such entry.
    /// </summary>
    public bool RetireCategory(string name)
    {
        using var connection = Open();
        return connection.Execute("UPDATE Category SET IsActive = 0 WHERE Name = @name;", new { name = name.Trim() }) > 0;
    }

    /// <summary>
    /// The menu's own spelling of an active entry, or null if the name isn't on the menu (or was retired), or is not
    /// offered on <paramref name="view"/> when one is given.
    /// </summary>
    public string? CanonicalCategory(string? name, string? view = null)
    {
        using var connection = Open();
        return FindCategory(connection, null, name, view);
    }

    /// <summary>Shared with <see cref="EntryTransaction"/>, which looks the name up inside its own transaction.</summary>
    internal static string? FindCategory(SqliteConnection connection, SqliteTransaction? transaction, string? name, string? view)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var found = connection.Query<(string Name, string Views)>(
            "SELECT Name, Views FROM Category WHERE Name = @name AND IsActive = 1;", new { name = name.Trim() }, transaction)
            .FirstOrDefault();
        return found.Name is not null && (view is null || CategoryView.Split(found.Views).Contains(view)) ? found.Name : null;
    }

    // ---- Buyer accounts ------------------------------------------------------------------------

    /// <summary>"SRXGLOBAL\name" or "name@domain" → "NAME", the form MOVEX buyer codes and the BuyerAccount table use.</summary>
    public static string NormaliseUser(string user)
    {
        var name = user.Trim();
        var slash = name.LastIndexOf('\\');
        if (slash >= 0) name = name[(slash + 1)..];
        var at = name.IndexOf('@');
        if (at >= 0) name = name[..at];
        return name.Trim().ToUpperInvariant();
    }

    /// <summary>
    /// The MOVEX buyer codes this account owns. If an override exists for the person it lists every code
    /// they own (and replaces the name match, so an AD name can't collide with someone else's MOVEX code);
    /// otherwise the account name itself is the code.
    /// </summary>
    public IReadOnlyList<string> BuyerCodesFor(string user)
    {
        var account = NormaliseUser(user);
        using var connection = Open();
        var codes = connection
            .Query<string>("SELECT BuyerCode FROM BuyerAccount WHERE WindowsUser = @account ORDER BY BuyerCode;", new { account })
            .ToList();
        return codes.Count > 0 ? codes : [account];
    }

    /// <summary>Sets the codes a person owns, replacing any earlier ones. An empty list removes the override.</summary>
    public void SetBuyerCodes(string user, IEnumerable<string> buyerCodes)
    {
        var account = NormaliseUser(user);
        var codes = buyerCodes.Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length > 0).Distinct().ToList();

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        connection.Execute("DELETE FROM BuyerAccount WHERE WindowsUser = @account;", new { account }, transaction);
        connection.Execute(
            "INSERT INTO BuyerAccount (WindowsUser, BuyerCode) VALUES (@account, @code);",
            codes.Select(code => new { account, code }), transaction);
        transaction.Commit();
    }

    /// <summary>True when this exact file (name and write time) has already been applied.</summary>
    public bool WasApplied(string fileName, DateTime fileWrittenAt)
    {
        using var connection = Open();
        return connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM SyncRun WHERE FileName = @fileName AND FileWrittenAt = @written AND Result = 'Applied';",
            new { fileName, written = Stamp(fileWrittenAt) }) > 0;
    }

    /// <summary>Rows read by the division's last applied sync, or null if it has never synced.</summary>
    public int? LastAppliedRowCount(string division)
    {
        using var connection = Open();
        return connection.ExecuteScalar<int?>(
            "SELECT RowsRead FROM SyncRun WHERE Division = @division AND Result = 'Applied' ORDER BY Id DESC LIMIT 1;",
            new { division });
    }

    /// <summary>The division's last applied MSP file, or null if it has never synced. Skipped and failed runs don't count.</summary>
    public MspFileApplied? LastAppliedFile(string division)
    {
        using var connection = Open();
        var row = connection.QuerySingleOrDefault<AppliedFileRow>(
            "SELECT FileName, FileWrittenAt FROM SyncRun WHERE Division = @division AND Result = 'Applied' ORDER BY Id DESC LIMIT 1;",
            new { division });
        return row is null
            ? null
            : new MspFileApplied(row.FileName, DateTime.ParseExact(row.FileWrittenAt, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
    }

    private sealed record AppliedFileRow(string FileName, string FileWrittenAt);

    // ---- Feedback ------------------------------------------------------------------------------

    private const string FeedbackColumns =
        "Id, CreatedUtc, CreatedBy, Role, Kind, Text, Context, Status, StatusBy, StatusUtc, Response";

    /// <summary>Stores a new item and returns it as stored.</summary>
    public FeedbackItem AddFeedback(DateTime createdUtc, string createdBy, string role, string kind, string text,
        string? context, string status)
    {
        using var connection = Open();
        var id = connection.ExecuteScalar<long>("""
            INSERT INTO Feedback (CreatedUtc, CreatedBy, Role, Kind, Text, Context, Status)
            VALUES (@createdUtc, @createdBy, @role, @kind, @text, @context, @status);
            SELECT last_insert_rowid();
            """, new { createdUtc = Stamp(createdUtc), createdBy, role, kind, text, context, status });
        return GetFeedback(connection, id)!;
    }

    /// <summary>Items newest first, optionally only one status and only one person's (account compared without case).</summary>
    public IReadOnlyList<FeedbackItem> ListFeedback(string? status, string? createdBy)
    {
        using var connection = Open();
        return connection.Query<FeedbackRow>($"""
            SELECT {FeedbackColumns} FROM Feedback
             WHERE (@status IS NULL OR Status = @status)
               AND (@createdBy IS NULL OR CreatedBy = @createdBy COLLATE NOCASE)
             ORDER BY CreatedUtc DESC, Id DESC;
            """, new { status, createdBy }).Select(r => r.ToItem()).ToList();
    }

    public FeedbackItem? GetFeedback(long id)
    {
        using var connection = Open();
        return GetFeedback(connection, id);
    }

    /// <summary>Sets the status, and the answer when one is given; null when there is no such item.</summary>
    public FeedbackItem? UpdateFeedbackStatus(long id, string status, string? response, string by, DateTime atUtc)
    {
        using var connection = Open();
        var changed = connection.Execute("""
            UPDATE Feedback SET Status = @status, Response = COALESCE(@response, Response), StatusBy = @by, StatusUtc = @at
             WHERE Id = @id;
            """, new { id, status, response, by, at = Stamp(atUtc) });
        return changed == 0 ? null : GetFeedback(connection, id);
    }

    private static FeedbackItem? GetFeedback(SqliteConnection connection, long id) =>
        connection.QuerySingleOrDefault<FeedbackRow>($"SELECT {FeedbackColumns} FROM Feedback WHERE Id = @id;", new { id })
            ?.ToItem();

    /// <summary>Reads back a time written by <see cref="Stamp"/> as UTC.</summary>
    private static DateTime ParseStamp(string text) =>
        DateTime.ParseExact(text, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private sealed class FeedbackRow
    {
        public long Id { get; set; }
        public string CreatedUtc { get; set; } = "";
        public string CreatedBy { get; set; } = "";
        public string Role { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Text { get; set; } = "";
        public string? Context { get; set; }
        public string Status { get; set; } = "";
        public string? StatusBy { get; set; }
        public string? StatusUtc { get; set; }
        public string? Response { get; set; }

        public FeedbackItem ToItem() => new(Id, ParseStamp(CreatedUtc), CreatedBy, Role, Kind, Text, Context, Status, StatusBy,
            StatusUtc is null ? null : ParseStamp(StatusUtc), Response);
    }

    /// <summary>
    /// The PO lines on the division's open lines, whoever's they are: POs MSP already allocated, so not "raised since the
    /// file". Values not in the PO.line.sub form are left out.
    /// </summary>
    public IReadOnlySet<PoLineRef> PoLinesOnOpenLines(string division)
    {
        using var connection = Open();
        var values = connection.Query<string>(
            "SELECT DISTINCT PoLine FROM Line WHERE Division = @division AND ClosedDate IS NULL AND PoLine IS NOT NULL;",
            new { division });
        var lines = new HashSet<PoLineRef>();
        foreach (var value in values)
            if (PoLineRef.TryParse(value, out var reference))
                lines.Add(reference);
        return lines;
    }

    /// <summary>Records a sync that didn't change any line (skipped or failed).</summary>
    public void RecordRun(SyncRunResult result, DateTime fileWrittenAt, DateOnly runDate, DateTime startedUtc, DateTime finishedUtc)
    {
        using var connection = Open();
        InsertRun(connection, null, result, fileWrittenAt, runDate, startedUtc, finishedUtc);
    }

    /// <summary>
    /// Applies one day's MSP file to the division's lines, in one transaction:
    /// new keys are added, existing ones refreshed (and reopened if they had closed), and open
    /// lines missing from the file are closed on <paramref name="runDate"/>. Buyer entries are
    /// never touched.
    /// </summary>
    public SyncRunResult ApplySnapshot(
        string division, string fileName, DateTime fileWrittenAt, DateOnly runDate,
        IReadOnlyList<MspOutputLine> lines, DateTime startedUtc, DateTime finishedUtc)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        var existing = connection
            .Query<(string LineKey, string? ClosedDate)>(
                "SELECT LineKey, ClosedDate FROM Line WHERE Division = @division;", new { division }, transaction)
            .ToDictionary(x => x.LineKey, x => x.ClosedDate);

        var inFile = lines.Select(l => l.Key).ToHashSet(StringComparer.Ordinal);
        var linesNew = lines.Count(l => !existing.ContainsKey(l.Key));
        var linesReopened = lines.Count(l => existing.TryGetValue(l.Key, out var closed) && closed is not null);
        var linesUpdated = lines.Count - linesNew;
        var toClose = existing.Where(e => e.Value is null && !inFile.Contains(e.Key)).Select(e => e.Key).ToList();

        var result = new SyncRunResult(division, fileName, SyncRunResult.Applied, null,
            lines.Count, linesNew, linesUpdated, toClose.Count, linesReopened);
        var runId = InsertRun(connection, transaction, result, fileWrittenAt, runDate, startedUtc, finishedUtc);
        var day = Day(runDate);

        connection.Execute("""
            INSERT INTO Line (Division, LineKey, IsMoHeader, MoOrder, Occurrence, MoStartDate, Item, OrderNo, Status,
                ReqQty, QtyShort, RefOrder, PlannedDate, EnteredDate, MatDue, Supplier, Description, Buyer, Customer,
                BuyStatus, Type, CustomerSupplied, LeadTimeDays, PoLine, MpnPrime, MfrPrime, MpnAlternative,
                FirstSeenDate, LastSeenDate, LastSyncRunId, ClosedDate)
            VALUES (@Division, @LineKey, @IsMoHeader, @MoOrder, @Occurrence, @MoStartDate, @Item, @OrderNo, @Status,
                @ReqQty, @QtyShort, @RefOrder, @PlannedDate, @EnteredDate, @MatDue, @Supplier, @Description, @Buyer, @Customer,
                @BuyStatus, @Type, @CustomerSupplied, @LeadTimeDays, @PoLine, @MpnPrime, @MfrPrime, @MpnAlternative,
                @Day, @Day, @RunId, NULL)
            ON CONFLICT (Division, LineKey) DO UPDATE SET
                IsMoHeader = excluded.IsMoHeader, MoOrder = excluded.MoOrder, Occurrence = excluded.Occurrence,
                MoStartDate = excluded.MoStartDate, Item = excluded.Item, OrderNo = excluded.OrderNo,
                Status = excluded.Status, ReqQty = excluded.ReqQty, QtyShort = excluded.QtyShort,
                RefOrder = excluded.RefOrder, PlannedDate = excluded.PlannedDate, EnteredDate = excluded.EnteredDate,
                MatDue = excluded.MatDue, Supplier = excluded.Supplier, Description = excluded.Description,
                Buyer = excluded.Buyer, Customer = excluded.Customer, BuyStatus = excluded.BuyStatus,
                Type = excluded.Type, CustomerSupplied = excluded.CustomerSupplied,
                LeadTimeDays = excluded.LeadTimeDays, PoLine = excluded.PoLine, MpnPrime = excluded.MpnPrime,
                MfrPrime = excluded.MfrPrime, MpnAlternative = excluded.MpnAlternative,
                LastSeenDate = excluded.LastSeenDate, LastSyncRunId = excluded.LastSyncRunId, ClosedDate = NULL;
            """,
            lines.Select(l => new
            {
                Division = division, LineKey = l.Key, IsMoHeader = l.IsMoHeader ? 1 : 0, l.MoOrder, l.Occurrence,
                MoStartDate = Day(l.MoStartDate), l.Item, OrderNo = l.Order, l.Status,
                ReqQty = (double?)l.ReqQty, QtyShort = (double?)l.QtyShort, l.RefOrder,
                PlannedDate = Day(l.PlannedDate), EnteredDate = Day(l.EnteredDate), MatDue = Day(l.MatDue),
                l.Supplier, l.Description, l.Buyer, l.Customer, l.BuyStatus, l.Type, l.CustomerSupplied,
                l.LeadTimeDays, l.PoLine, l.MpnPrime, l.MfrPrime, l.MpnAlternative, Day = day, RunId = runId,
            }),
            transaction);

        connection.Execute(
            "UPDATE Line SET ClosedDate = @Day WHERE Division = @Division AND LineKey = @LineKey;",
            toClose.Select(key => new { Day = day, Division = division, LineKey = key }),
            transaction);

        CarryPoNotes(connection, transaction, division, finishedUtc);

        transaction.Commit();
        return result;
    }

    /// <summary>
    /// Carries notes written on PO lines (<c>PO|</c> keys, from the Open PO actions tab or a PO-only row) onto the open MSP
    /// lines that now name those PO lines, in every division. Run at start, so the lines that already name a noted PO line
    /// on the day the tabs were folded get its note. Returns how many MSP lines received one; a second run finds none.
    /// </summary>
    public int CarryPoNotesToMspLines(DateTime nowUtc)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var carried = CarryPoNotes(connection, transaction, division: null, nowUtc);
        transaction.Commit();
        return carried;
    }

    /// <summary>
    /// Copies each noted PO line's entry to the open MSP lines naming that PO line which have no entry row at all. A line
    /// whose own entry exists, even one cleared on purpose, is never touched. The copy keeps who wrote the note and when;
    /// the history records the carry, by the Workbench, at <paramref name="nowUtc"/>. The <c>PO|</c> entry stays, so the
    /// note is back if the PO line becomes PO-only again.
    /// </summary>
    /// <param name="division">One division, or null for all.</param>
    internal static int CarryPoNotes(SqliteConnection connection, SqliteTransaction transaction, string? division, DateTime nowUtc)
    {
        var bare = connection.Query<(string Division, string LineKey, string PoLine)>("""
            SELECT l.Division, l.LineKey, l.PoLine FROM Line l
             WHERE l.ClosedDate IS NULL AND l.IsMoHeader = 0 AND l.PoLine IS NOT NULL
               AND (@division IS NULL OR l.Division = @division)
               AND NOT EXISTS (SELECT 1 FROM LineEntry e WHERE e.Division = l.Division AND e.LineKey = l.LineKey);
            """, new { division }, transaction).ToList();
        if (bare.Count == 0) return 0;

        var notes = connection.Query<StoredEntry>($"""
            SELECT Division, LineKey, {StoredEntry.Columns} FROM LineEntry
             WHERE LineKey LIKE '{PoActionKey.Prefix}%' AND (@division IS NULL OR Division = @division)
               AND (Category IS NOT NULL OR Details IS NOT NULL OR PlannersNotes IS NOT NULL);
            """, new { division }, transaction)
            .ToDictionary(n => (n.Division, n.LineKey));

        var carried = 0;
        foreach (var line in bare)
        {
            if (!PoLineRef.TryParse(line.PoLine, out var reference)
                || !notes.TryGetValue((line.Division, PoActionKey.For(reference)), out var stored))
                continue;

            // The whole entry, each field's stamp included: who wrote the note, not the carry.
            var note = stored.ToRecord();
            connection.Execute(StoredEntry.Upsert, StoredEntry.Parameters(line.Division, line.LineKey, note), transaction);

            var changedBy = $"Workbench (carried from {stored.LineKey})";
            var fields = new (EntryField Field, string? Value)[]
            {
                (EntryField.Category, note.Category), (EntryField.Details, note.Details),
                (EntryField.PlannersNotes, note.PlannersNotes),
            };
            connection.Execute("""
                INSERT INTO EntryChange (Division, LineKey, Field, OldValue, NewValue, ChangedBy, ChangedUtc)
                VALUES (@Division, @LineKey, @Field, NULL, @NewValue, @ChangedBy, @ChangedUtc);
                """,
                fields.Where(f => f.Value is not null).Select(f => new
                {
                    line.Division, line.LineKey, Field = f.Field.ToString(), NewValue = f.Value, ChangedBy = changedBy,
                    ChangedUtc = Stamp(nowUtc),
                }),
                transaction);
            carried++;
        }

        return carried;
    }

    private static long InsertRun(SqliteConnection connection, SqliteTransaction? transaction, SyncRunResult result,
        DateTime fileWrittenAt, DateOnly runDate, DateTime startedUtc, DateTime finishedUtc) =>
        connection.ExecuteScalar<long>("""
            INSERT INTO SyncRun (Division, FileName, FileWrittenAt, RunDate, StartedUtc, FinishedUtc, Result, Message,
                RowsRead, LinesNew, LinesUpdated, LinesClosed, LinesReopened)
            VALUES (@Division, @FileName, @FileWrittenAt, @RunDate, @StartedUtc, @FinishedUtc, @Result, @Message,
                @RowsRead, @LinesNew, @LinesUpdated, @LinesClosed, @LinesReopened);
            SELECT last_insert_rowid();
            """,
            new
            {
                result.Division, result.FileName, FileWrittenAt = Stamp(fileWrittenAt), RunDate = Day(runDate),
                StartedUtc = Stamp(startedUtc), FinishedUtc = Stamp(finishedUtc), result.Result, result.Message,
                result.RowsRead, result.LinesNew, result.LinesUpdated, result.LinesClosed, result.LinesReopened,
            },
            transaction);

    // ---- Daily counts ----------------------------------------------------------------------------

    /// <summary>
    /// Replaces a day's figures for a division (all its buyers and buckets) in one transaction, so a second sync
    /// the same day overwrites the first rather than adding to it.
    /// </summary>
    public void ReplaceDailyCounts(DateOnly day, string division, IReadOnlyCollection<DailyCountRow> rows)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var date = Day(day);
        connection.Execute("DELETE FROM DailyCount WHERE CountDate = @date AND Division = @division;",
            new { date, division }, transaction);
        // A day the sync writes takes its range from the file the sync applied, not from an earlier backfill.
        connection.Execute("DELETE FROM DailyScope WHERE CountDate = @date AND Division = @division;",
            new { date, division }, transaction);
        connection.Execute("""
            INSERT INTO DailyCount (CountDate, Division, Buyer, Kind, Bucket, Count)
            VALUES (@date, @division, @Buyer, @Kind, @Bucket, @Count);
            """,
            rows.Select(r => new { date, division, r.Buyer, r.Kind, r.Bucket, r.Count }), transaction);
        transaction.Commit();
    }

    /// <summary>Whether the day has any figures at all for the division, from any source.</summary>
    public bool HasAnyDailyCounts(DateOnly day, string division)
    {
        using var connection = Open();
        return connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM DailyCount WHERE CountDate = @date AND Division = @division;",
            new { date = Day(day), division }) > 0;
    }

    /// <summary>
    /// Adds a day's figures only if the day has none, and says whether it did. The check and the insert are one
    /// transaction, so figures written meanwhile (by the sync) are never replaced: a backfill only fills gaps.
    /// </summary>
    public bool AddDailyCountsIfAbsent(
        DateOnly day, string division, IReadOnlyCollection<DailyCountRow> rows, int? rangeMonths = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var date = Day(day);
        var exists = connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM DailyCount WHERE CountDate = @date AND Division = @division;",
            new { date, division }, transaction) > 0;
        if (exists) return false;

        connection.Execute("""
            INSERT INTO DailyCount (CountDate, Division, Buyer, Kind, Bucket, Count)
            VALUES (@date, @division, @Buyer, @Kind, @Bucket, @Count);
            """,
            rows.Select(r => new { date, division, r.Buyer, r.Kind, r.Bucket, r.Count }), transaction);
        connection.Execute("""
            INSERT INTO DailyScope (CountDate, Division, RangeMonths) VALUES (@date, @division, @rangeMonths)
            ON CONFLICT (CountDate, Division) DO UPDATE SET RangeMonths = excluded.RangeMonths;
            """, new { date, division, rangeMonths }, transaction);
        transaction.Commit();
        return true;
    }

    /// <summary>
    /// How many months of MO starts each day's MSP file held, for the days from <paramref name="from"/> to
    /// <paramref name="to"/> that have a source for it (null = the file name did not say). A backfilled day has it stored;
    /// a day the sync wrote has it read from the file the sync applied that day (the latest, if there were several).
    /// </summary>
    public IReadOnlyDictionary<DateOnly, int?> ReadDailyScopes(string division, DateOnly from, DateOnly to)
    {
        var parameters = new { division, from = Day(from), to = Day(to) };
        using var connection = Open();

        var scopes = new Dictionary<DateOnly, int?>();
        foreach (var run in connection.Query<(string RunDate, string FileName)>("""
                     SELECT RunDate, FileName FROM SyncRun
                      WHERE Division = @division AND Result = 'Applied' AND RunDate BETWEEN @from AND @to
                      ORDER BY Id;
                     """, parameters))
        {
            var day = DateOnly.ParseExact(run.RunDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            scopes[day] = MspOutputFileName.TryParse(run.FileName, out var name) ? name!.MonthsAhead(day) : null;
        }

        foreach (var stored in connection.Query<(string CountDate, long? RangeMonths)>("""
                     SELECT CountDate, RangeMonths FROM DailyScope
                      WHERE Division = @division AND CountDate BETWEEN @from AND @to;
                     """, parameters))
            scopes[DateOnly.ParseExact(stored.CountDate, "yyyy-MM-dd", CultureInfo.InvariantCulture)] = (int?)stored.RangeMonths;

        return scopes;
    }

    /// <summary>
    /// Whether a day's figures include the cards that need MOVEX (the NG card is the marker). A day written while
    /// MOVEX was down has no such rows, so a later check knows to try again.
    /// </summary>
    public bool HasLiveDailyCounts(DateOnly day, string division)
    {
        using var connection = Open();
        return connection.ExecuteScalar<long>("""
            SELECT COUNT(*) FROM DailyCount
             WHERE CountDate = @date AND Division = @division AND Kind = @kind AND Bucket = @bucket;
            """, new { date = Day(day), division, kind = DailyCountRow.CardKind, bucket = nameof(Card.Ng) }) > 0;
    }

    /// <summary>
    /// The figures of each day from <paramref name="from"/> to <paramref name="to"/> (inclusive), oldest first,
    /// summed over buyers. <paramref name="buyers"/> limits the sum to those buyer codes (null = every buyer).
    /// </summary>
    public IReadOnlyList<DailyTotal> ReadDailyCounts(
        string division, DateOnly from, DateOnly to, IReadOnlyCollection<string>? buyers)
    {
        var parameters = new DynamicParameters();
        parameters.Add("division", division);
        parameters.Add("from", Day(from));
        parameters.Add("to", Day(to));

        var buyerFilter = string.Empty;
        if (buyers is not null)
        {
            var codes = buyers.Select(c => c.Trim().ToUpperInvariant()).Where(c => c.Length > 0).Distinct().ToList();
            if (codes.Count == 0) return [];
            buyerFilter = "AND UPPER(TRIM(Buyer)) IN @buyers";
            parameters.Add("buyers", codes);
        }

        using var connection = Open();
        return connection.Query<(string CountDate, string Kind, string Bucket, long Total)>($"""
            SELECT CountDate, Kind, Bucket, SUM(Count) AS Total
              FROM DailyCount
             WHERE Division = @division AND CountDate BETWEEN @from AND @to {buyerFilter}
             GROUP BY CountDate, Kind, Bucket
             ORDER BY CountDate, Kind, Bucket;
            """, parameters)
            .Select(r => new DailyTotal(DateOnly.ParseExact(r.CountDate, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                r.Kind, r.Bucket, (int)r.Total))
            .ToList();
    }

    private static string? Day(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static string Stamp(DateTime time) => time.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
}
