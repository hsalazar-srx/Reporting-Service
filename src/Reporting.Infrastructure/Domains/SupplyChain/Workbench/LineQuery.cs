namespace Reporting.Infrastructure.Domains.SupplyChain.Workbench;

/// <summary>The columns a list can be sorted by. A closed set, so no caller text ever reaches the SQL.</summary>
public enum LineSort
{
    MoStartDate,
    Item,
    Buyer,
    Supplier,
    Customer,
    Type,
    Status,
    PlannedDate,
    Category,
    Updated,
}

/// <summary>
/// Which stored lines the Workbench list should return. The ETA, PO status and OK/NG come from MOVEX and are
/// added to the page afterwards, so they cannot be filtered or sorted here.
/// </summary>
/// <param name="Division">Melbourne is D.</param>
/// <param name="OwnerCodes">
/// The buyer codes whose lines may be shown. Null means every line (planners and managers). An empty list
/// means no lines, never all of them: a buyer with no codes sees nothing.
/// </param>
/// <param name="Buyer">Only this buyer code. It can narrow <paramref name="OwnerCodes"/>, never widen it.</param>
/// <param name="Type">Only this MSP line type.</param>
/// <param name="Category">Only lines with this Category.</param>
/// <param name="Search">Text found in the item, MO, description, supplier, customer or PO line.</param>
/// <param name="IncludeGone">Also lines that have left the MSP file, which are hidden by default.</param>
/// <param name="All">
/// Every matching line in one answer, ignoring the page: the portal loads a list once and filters and sorts it in the
/// browser, as buyers do in Excel. Bounded: a division holds about 10,000 open lines.
/// </param>
public sealed record LineQuery(
    string Division,
    IReadOnlyCollection<string>? OwnerCodes,
    string? Buyer = null,
    string? Type = null,
    string? Category = null,
    string? Search = null,
    bool IncludeGone = false,
    LineSort Sort = LineSort.MoStartDate,
    bool Descending = false,
    int Page = 1,
    int PageSize = LineQuery.DefaultPageSize,
    bool All = false)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    /// <summary>First page is 1; anything lower is the first page.</summary>
    public int EffectivePage => Math.Max(Page, 1);

    /// <summary>A missing or non-positive size is the default; a large one is capped.</summary>
    public int EffectivePageSize => PageSize < 1 ? DefaultPageSize : Math.Min(PageSize, MaxPageSize);
}

/// <summary>Paging shared by the Workbench lists. With "all" the whole list is one page.</summary>
public static class ListPaging
{
    public static IReadOnlyList<T> Take<T>(IReadOnlyList<T> rows, bool all, int page, int size) =>
        all ? rows : rows.Skip((page - 1) * size).Take(size).ToList();

    /// <summary>The page and page size an answer reports: page 1 holding every row when "all" was asked for.</summary>
    public static (int Page, int PageSize) Reported(bool all, int page, int size, int total) =>
        all ? (1, total) : (page, size);
}

/// <summary>A stored MSP line with the entry written against it. No MOVEX data yet.</summary>
/// <param name="LeadTimeDays">The item's lead time in weekdays, as MSP wrote it; null in files from before 14 Oct 2026.</param>
public sealed record WorkbenchLine(
    string LineKey,
    string MoOrder,
    DateOnly? MoStartDate,
    string Item,
    string? Description,
    string? Supplier,
    string? Customer,
    string? Buyer,
    string? Type,
    string? Status,
    string? BuyStatus,
    decimal? ReqQty,
    decimal? QtyShort,
    DateOnly? PlannedDate,
    string? PoLine,
    DateOnly? ClosedDate,
    LineEntryRecord Entry,
    int? LeadTimeDays = null);

/// <param name="Lines">The requested page.</param>
/// <param name="Total">Lines matching across all pages.</param>
public sealed record LinePage(IReadOnlyList<WorkbenchLine> Lines, int Total);
