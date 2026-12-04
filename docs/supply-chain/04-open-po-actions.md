# 4. Open PO actions

**Status:** Designed. The DB2 port of the weekly supplier action report was verified line for line against the
report's own view on 2026-11-19. Reporting-Service side built 2026-11-24 (branch
`feat/workbench-ppw-and-open-po-actions`); portal not built.

**Live check 2026-11-24 (local service, real MOVEX):** the service's 5,777 open PO lines (D 3,111, L 2,666) equal
the verified port query run a minute later, line for line, with every field identical (action, dates, buyer,
working days, AM column, extra MRP entries). MSP rows whose PO line is open carried the same action.

## As built (Reporting-Service)

| Piece | Where |
|---|---|
| SQL: the 14 file's query 2, returning a fixed code per rule | `PoActionQueries` in `WorkbenchLiveQueries.cs` |
| Codes, names, keys, one row per PO line (earliest new required date wins) | `PoAction.cs` (`PoActionCode`, `PoActionMenu`, `PoActionRules`) |
| DB2 read, cached per company + division | `Db2PoActionSource`, `LiveDivisionCache` |
| List: role scope, buyer, search, category, action filter, sort, paging | `PoActionsService` |
| `GET /api/v1/supplychain/workbench/po-actions` | `WorkbenchLiveRowsController` |
| The action on MSP rows whose PO line is open | `WorkbenchRow.PoAction`, `poAction` on each row of `GET rows` |
| Notes | `PATCH .../entry` with `lineKey = PO|<po>.<line>.<sub>`, stored in `LineEntry`/`EntryChange` |

**Actions are fixed, not configurable (Hector, 2026-11-23).** The SQL returns a code (`CANCEL`, `CONFIRM`,
`DEFER`, `BRING_FORWARD`, `NO_ACTION`, `NOTE_NO_ACTION`); the names are the supplier report's own words, so the
buyer's screen and the supplier's report always say the same thing. Buyers narrow the list with the Action filter
(`actions=DEFER,CONFIRM`). Because codes, not names, travel between DB2, the API and the screen, a configurable
list could be added later without touching the rules.

`GET po-actions` parameters: `division` (required), `buyer`, `search`, `category`, `actions` (comma-separated
codes), `sort` (poLine, action, newRequired, confirmed, requested, item, supplier, buyer, category, updated),
`descending`, `refresh`, `page`, `pageSize`, and `all=true` for every line as one page, which the portal uses and
filters in the browser ([07](07-spreadsheet-lists-and-shared-columns.md)). The response lists `actionTypes` (code,
name, hint) for the filter. Each row carries `supplierName` (`CIDMAS.IDSUNM`, 2026-11-25). Buyers' OPO sheets
filter on it, and the report's view does not have it. It is selected as the query's last column, so the verified
columns keep their positions.
**Replaces:** the Crystal Reports OPO output that buyers export to Excel and add details to, the IE9-only Smart
Workbooks, and the Open PO status tracker. The details buyers type move into the Workbench store.

## The source: the weekly supplier action report

Every week suppliers receive an "action orders" report listing their open PO lines with an action: Please confirm
order, Goods to be Deferred, Goods to be brought forward, Cancellation, No action required. It comes from the SQL
Server view `dbo.EmailSuppliersDatasource` on DBSRV (MovexDatawarehouse); its definition is in
`MSP/context/DBSRV-discovery/06-find-email-recipient.rpt.txt:16-74`. The view calls `dbo.WorkingDays` (definition
supplied by Hector, 2026-11-19).

The Workbench shows the same action, with the same labels, read live from DB2, so the buyer's row and the
supplier's report always agree. Port: `MSP/context/DBSRV-discovery/14-opo-action-port.sql` (query 2).

## Which PO lines

`MPLINE` joined to `MPHEAD`, `CIDMAS` (supplier) and `MITBAL` (buyer = `MBBUYE`):

- lowest status `IBPUSL` 15–74. The report itself lists 20–74, so a PO released but not yet printed or sent (status 15,
  MSP's "Order not printed") was not listed until B2B sent it. Found in UAT on 2026-12-03 (vault Buy status note, "B2B
  gap"); whether B2B moves 15 → 20 quickly and every time is unverified. Since 2026-12-03 status 15 lines are read with
  their own code `NOT_SENT` ("Not yet sent"), ahead of every rule of the report, so no action is guessed for them (the
  report's rules would have said "Please confirm order"). The portal's supplier report download leaves them out, so
  the sheet stays the report's 20–74 lines. Lines at 20–74 get exactly the action they had before;
- not fully received: `IBORQA - IBRVQA > 0`;
- facility `IAFACI <> 'P'`; order type `IAORTY` not `040` or `H40`.

## The MRP action

`MITPLO` row for the PO line: company, warehouse, `MOORCA = '251'`, `TRIM(MORIDN) = TRIM(IBPUNO)` and
**`MORIDL = IBPNLI * 1000 + IBPNLS`**: MITPLO stores the PO line and subline in one number (the view splits it as
line / 1000 and subline % 1000). New Required ETA = `MONNDT` (alternate planning date). Action message = `MOACTP`.
`MOAMOF` (action message closed) is not used by the report, so closed messages still count.

## Working days

`dbo.WorkingDays(facility, a, b)` sums the calendar's goods-receiving flag for the PO facility's division,
**counting both end dates**, in either order. In DB2: `SUM(CSYCAL.CDDDAY)` for `CDCONO = 100`, `CDDIVI = IAFACI`,
`CDYMD8` between the two dates. Null when a date is missing or there are no calendar rows.

`CSYCAL` has **two** columns with the text "Goods receiving day", `CDGDAY` and `CDDDAY`, and they differ on 195
days in L and 56 in D. The replica's `[Goods receiving day]` is `CDDDAY`: by column position and type, and because
DBSRV's per-division totals equal `SUM(CDDDAY)` exactly (D 28,779; L 8,148). DBSRV names columns after MOVEX's
column text, which is why the two can only be told apart this way.

## The action (first match wins; MOVEX dates of 0 are treated as empty)

| # | Condition | Action |
|---|---|---|
| 1 | MRP action message `B7` | Cancellation |
| 2 | no confirmed date, status not 35 | Please confirm order |
| 3 | no confirmed date, status 35 | No action required |
| 4 | working days > 4 and confirmed date before new required date | Goods to be Deferred |
| 5 | working days > 0 and confirmed date after new required date | Goods to be brought forward |
| 6 | no new required date, requested = confirmed, status 35 | No action required |
| 7 | anything else | Note: No action required |

The report's AM column: `B7` for cancellations; blank without a confirmed date; `B3` when working days > 4 and
confirmed < requested; `B1` when working days > 4 and confirmed > requested; blank otherwise.

The view has two more branches that compare the requested date with `GETDATE()`. A date at midnight never equals
the current time, so they never fire; the port leaves them out with the same result.

Also shown: Dev. Confirm ETA (`IBPDDT`, only when there is a new required date), order sent (`IALEDT`, first
printout date), requested (`IBDWDT`) and confirmed (`IBCODT`) dates, quantities.

## Parity, 2026-11-19

The view (exported from SSMS) and the DB2 port were run within minutes of each other and compared PO line by PO line:

| | Result |
|---|---|
| PO lines in both | 5,518 |
| Action and AM | identical on every line |
| Every other column | identical |
| Lines the view dropped for lack of a supplier e-mail | none in that run |

Open PO lines that day: D 2,876 (618 Please confirm, 330 Deferred, 711 Brought forward, 77 Cancellation);
L 2,653 (872 Deferred).

## Differences kept on purpose

- `MOORCA = '251'` in the join. The view has no category filter; the results were identical, and the filter stops
  another order type's planning row with the same number from attaching.
- No supplier e-mail filter, and one row per PO line. The view only lists suppliers with a type-02 e-mail address
  and repeats a line once per address.
- Real line numbers. The view builds the PO reference with `CONVERT(varchar(2), line)`, which SQL Server turns into
  `*` for lines 100 and above: suppliers receive `PO.*.0` and cannot tell which line is meant (one PO with ten such
  lines, four of them cancellations, on 2026-11-19). **Fix in the view:** `varchar(4)` for line and subline.
  Hector has access to make it.

## Still to decide

- **One PO line, two MRP entries.** One line had two category-251 rows with alternate dates a day apart; the
  report sends it twice. The Workbench needs one row: proposed, the earliest date, with a note that MRP holds another.
- **Crystal / IE9 extras.** Buyers export the Crystal OPO report to Excel and add details. A sample of each would
  show whether they carry columns or filters beyond the supplier report that the Workbench should also show.

## Rows in the Workbench

Since 2026-12-04 these lines have no tab of their own; see [09](09-two-tabs.md).
- When the PO line is on an MSP line, the action shows on that line.
- Otherwise it is a "PO only" row in the MSP lines tab, key `PO|<po>.<line>.<sub>`.
- Notes are kept per key in `LineEntry`, with the same history. A `PO|` note is carried onto the MSP line once the
  file links the PO line to an MO.
- The report's layout is downloaded from the MSP lines tab.

## Build outline (tests first)

1. Fetcher: query 2 of the 14 file, one row per PO line (rule above), Polly like the other DB2 readers.
2. Merge onto MSP rows by PO line; standalone rows for the rest.
3. Entries and history for PO-line rows.
4. Cards: whether Please confirm / Deferred / Brought forward / Cancellation become cards (to discuss with purchasing).
5. Portal: type filter, action column, download layout.
