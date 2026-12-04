# 1. Workbench: MSP lines

**Status:** Built and in `master` (Reporting-Service and SM-Portal). UAT set-up: runbook section 7c.
**Replaces:** the MSP Excel file buyers worked each week (Kar Mei's WW workbook with its Category Menu tab), and
the Real-Time MSP tracker.

## What a person sees

One list of MSP lines for a division: MO, MO start date, item, description, supplier, customer, buyer, type,
status, Last MSP Status (MSP's buy status), required and short quantities, planned date and PO line, plus what MOVEX says about the PO
**now** (PO status, ETA), the line's OK/NG, and the three fields people write: **Category**, **Details** and
**Planners Notes**. Above it, six cards that are one-click filters. Filters: buyer, type, category, search,
card, OK/NG, sort, include lines gone from MSP. Page sizes 50 and 100; Excel download of the filtered list; bulk
edit of a selection.

## Where the lines come from: the daily sync

The PHP MSP on SRXAPP03 runs at 05:30 and writes `MSP<to><from><division><company>.xlsx` files to its Output share.
`WorkbenchSync` (in-process timer) copies them into the Workbench's SQLite file.

| Rule | Value / where |
|---|---|
| When | every `CheckIntervalMinutes` (15) inside `WindowStart`–`WindowEnd` (05:45–09:30, server local time) |
| Which file | the **earliest** daily MSP file written each day per division (`EarliestDailyFilePerDay`); later on-request runs the same day (e.g. 24-month runs) are ignored |
| Too fresh | a file written less than `MinFileAgeMinutes` (5) ago waits for the next check |
| Sanity guard | a file with fewer rows than `MinRowRatio` (0.5) of the last applied file is refused, so a broken MSP run cannot close hundreds of lines |
| Lines that disappear | kept, with a `ClosedDate` ("Gone from MSP"); they reopen if they come back |
| Share access | `NetworkShareConnection` with `ShareUser` / `SharePassword` (secrets file); empty = the process's own login |
| Manual run | `POST /api/v1/supplychain/workbench/sync` (admin key); last runs: `GET .../sync` |

Every run is recorded in `SyncRun` (file, rows read, new, updated, closed, reopened, result).

**Freshness on the page (2026-12-03).** The rows and summary responses carry `mspFile: { fileName, writtenAt }`, the
last `Applied` run for the division (`WorkbenchStore.LastAppliedFile`); a skipped or failed run never replaces it, and a
division never synced gives `null`. `writtenAt` is the file's server-local time without a zone. The portal shows it
under the MSP lines ("Daily columns: MSP file of 2026-11-09 05:50") and marks the columns that come from the file
(Buyer, MO, MO start, Item, Supplier, Customer, Last MSP Status, PO line, Req qty) and the card counted from it alone
(Gone from MSP) with ◷. No PO and Overdue to order start from the file but are corrected during the day (next section),
so they carry no mark. MSP's "Buy status" is labelled
**Last MSP Status** on screen and in the download; the API field stays `buyStatus`. Why: a PO confirmed after
05:30 still shows "Unconfirmed PO" (MSP's `MOSTAT = 20` at file time) next to a live PO action that already reflects the
confirmation (vault `reviews/2026-12-02-email-to-ruwani-buy-status-...`, change 1).

MSP's date range is a setting (`ToDateMonths` in `MSPMelb.conf` on SRXAPP03): 6 months until early November 2026,
12 since. It decides how many MOs, and so how many lines, a file holds.

## What MOVEX adds, live

For the PO lines on the page, `LivePoLineSource` reads `MPLINE` (status, confirmed delivery date `IBCODT`,
requested date `IBDWDT`) in batches of 500 POs, keyed PO.line.sub, cached `WorkbenchLiveRead:CacheSeconds` (60).
Polly retry and circuit breaker as the other DB2 readers. If MOVEX cannot be read, the stored rows still come back
with `liveAvailable: false`, and PO status, ETA and OK/NG show as unknown rather than wrong.

Pitfalls already handled: `IBPUNO` is CHAR(7) and short PO numbers are stored right-justified; PO numbers can be
letter-prefixed; about 2.4% of open PO lines have several sub-lines with their own dates.

## Corrections to the morning file (2026-12-03)

The file stays the source of the MSP columns. Two live overlays correct what changed in MOVEX since it was written
(vault `reviews/2026-12-02-email-to-ruwani-buy-status-...`, change 2 and the status-99 outcome):

- **PO cancelled in MOVEX.** When the line's PO line is at a `SupplyChainRules:CancelledStatuses` status (99), the row
  carries `poCancelled: true`, has no ETA, is **NG** whatever its Category, and counts in **No PO**: the buyer's next step
  is the same, raise a PO (Hector, 2026-12-03). Read from the same `MPLINE` batch as the PO status.
- **PO raised since the file.** On a line whose file says "No purchase order" (or whose PO is now cancelled), the row
  carries `poRaisedSinceFile: { poLine, status, entered }`: the first open PO line (status 15–74) for the same item in
  the division, entered at or after the file's `writtenAt` (`MPHEAD.IARGDT` + `IARGTM`, vault MPHEAD note), and on no
  stored line (a PO line on a stored line was in the file). The line then leaves No PO and Overdue to order.
  - **Matched by item, not by MO or warehouse.** MSP itself matches POs to MOs by item alone
    (`MSP_Source_Code/db/dbmovex.php:1244`, read 2026-12-03), so this is no looser than MSP. One PO can therefore take
    several No PO lines of the same item out of the card until the next file says which MO it covers; the label says a
    PO exists for the item, not that it covers the MO.
  - **Read from the open PO lines** (`PoActionQueries.Open`, cached 60 s, shared with the PO actions), only when a line
    on the page needs it. The rows and summary responses carry `newPosChecked: false` when they could not be read; No
    PO and Overdue to order are then the file's view.
  - **Assumption:** the AS/400 entry time and the MSP file's write time are both Melbourne local time.

The daily trend is written from the summary straight after the morning sync, so it stays the morning's view.

## OK/NG (`OkNgPolicy`)

Kar Mei's rule (purchasing, 2026-11-05): **OK** when the Category is `Received` (`SupplyChainRules:OkCategory`),
or the ETA is set and on or before the MO start date; otherwise **NG**. ETA = `MPLINE.IBCODT`, empty at the
`NoEtaStatuses` (20), at the `CancelledStatuses` (99) and when MOVEX holds 0. A cancelled PO line is NG whatever its
Category (2026-12-03). Computed on every read, never stored.

## Cards (`Cards.cs`; one definition counts and lists, so the number always equals the lines shown)

| Card | Definition | Source |
|---|---|---|
| No PO | Buy Status "No purchase order", or the PO cancelled in MOVEX; minus lines with a PO raised since the file | MSP.php:332; 2026-12-03 |
| Overdue to order | No PO and MSP's Planned Date (today + lead time in weekdays) after MO start; for a cancelled PO, today + the line's lead time in weekdays (the file's Planned Date is the old PO's) | MSP.php:282, 326 |
| NG | OK/NG is NG | Kar Mei's rule |
| Awaiting confirmation | PO line at a no-ETA status (20) | MSP.php:270-275 |
| Not updated | no change to the line's entry for more than 7 days | mockup v4, to confirm with purchasing |
| Gone from MSP | line no longer in the MSP output | — |

All cards except Gone look at open lines only.

## Edits

`PATCH /api/v1/supplychain/workbench/entry` writes Category, Details or Planners Notes for one line.

- **Who may write what:** `SupplyChainPermissions` (see the roles table in the [README](README.md#roles)).
  Generic buyer codes (`SupplyChainRules:ManagerOnlyBuyerCodes`) are editable by managers only.
- **Category** must be on the menu (`Category` table, seeded from `CategoryMenu.Default`, 19 entries from the WW41
  workbook; managers add and retire entries). Text fields ≤ 1,000 characters.
- **Conflicts:** the request carries the value the screen showed (`expected`). If someone changed the field since,
  nothing is saved and the answer is 409 `EDIT_CONFLICT` with who, when and the current entry; the portal offers
  "keep theirs" or "use mine".
- **History:** every change is a row in `EntryChange` (field, old, new, who, when). SM-Portal also audits every
  edit attempt, including refused ones, with the fields touched and never the text.
- **Busy store:** 503 `STORE_BUSY` with `Retry-After: 2`.

## Who a buyer is

The Windows account name is taken as the MOVEX buyer code. Exceptions (people who cover several codes) are rows
in `BuyerAccount`.

## API (Reporting-Service; the portal proxies them under `/supply-chain/*`)

| Endpoint | Purpose |
|---|---|
| `GET workbench/rows` | a page of rows: `division`, `buyer`, `type`, `category`, `search`, `card`, `okNg`, `sort`, `descending`, `includeGone`, paging; `all=true` returns every matching line as one page (the portal filters it in the browser, [07](07-spreadsheet-lists-and-shared-columns.md)) |
| `GET workbench/summary` | card counts and backlog per buyer (see [02-dashboard.md](02-dashboard.md)) |
| `GET workbench/categories` | the Category menu |
| `PATCH workbench/entry` | save one field (see Edits) |
| `POST` / `GET workbench/sync` | run / inspect the sync (admin) |

Errors: 400 `IDENTITY_REQUIRED`, `PARAMETER_VALIDATION_FAILED`, `INVALID_CATEGORY`, `TEXT_TOO_LONG`; 403
`FIELD_NOT_ALLOWED`; 404 `LINE_NOT_FOUND`; 409 `EDIT_CONFLICT`; 503 `WORKBENCH_NOT_CONFIGURED`, `STORE_BUSY`.
Rate limit: `RateLimiting:WorkbenchPermitLimit` (300 per minute) per person, so one person's Excel download cannot
use everyone's budget.

## Store tables (SQLite, WAL)

`SyncRun`, `Line`, `LineEntry`, `EntryChange`, `Category`, `BuyerAccount`, `DailyCount`, `DailyScope`,
`PlannedBuyEntry` (created for PPW planned buys, not yet used). Path: `WorkbenchSync:DatabasePath`.

## Open

- Card definitions to review with Ruwani and Kar Mei (Not updated window in particular).
- Planner role has no AD group yet.
- ~~OK/NG assumption: no PO status other than 20 needs special handling.~~ **Disproved 2026-12-03.** Status 99 means a
  cancelled order (buyer-confirmed; vault `m3-knowledge/tables/mpline-purchase-order-lines.md`). In UAT, MO 9122798 was
  linked by the morning file to a PO cancelled later that day; it stayed out of No PO and could show OK from the
  cancelled line's old confirmed date. **Fixed 2026-12-03**: see "Corrections to the morning file".
- A line partly received and then cancelled is also 99. If one shows up, check `IBRVQA` before treating it as no PO.
- Why MSP linked MO 9122798 to PO 5311379 rather than the buyer's 5311310 is not established. MSP's item-only,
  planned-date-first matching (`dbmovex.php:1244`) would explain it, but that is not verified for this case.
- Statuses between 20 and 35 are still not covered by purchasing's OK/NG answer.
