# 3. PPW planned buys

**Status:** Designed and verified against MOVEX 2026-11-18. Reporting-Service side built 2026-11-24 (branch
`feat/workbench-ppw-and-open-po-actions`) and checked against MOVEX through the service the same day; portal not
built.

**Live check 2026-11-24 (local service, real MOVEX):** D 1,424 planned buys (999 within 14 days, 425 shown only for
a long-window customer), L 502 (all within 7 days; none of the three customers builds in L). The 425 buys / 282
items beyond the window equal query 3 of the 12 file run minutes later (425 / 282). The same run found 48 buys
(16 items) used by no open MO, up from 1 on 2026-11-18; they are not shown beyond the window.

## As built (Reporting-Service)

| Piece | Where |
|---|---|
| Settings `PlannedBuys` (windows per division, long window, customers) | `PlannedBuysOptions`; validated at startup |
| SQL: buys (query 07) and demand (customer tracing) | `PlannedBuyQueries` in `WorkbenchLiveQueries.cs` |
| Which buys show, customers per row, long window | `PlannedBuyRules` (`PlannedBuy.cs`), pure C# |
| DB2 read, cached per company + division + cutoff for `WorkbenchLiveRead:CacheSeconds` | `Db2PlannedBuySource`, `LiveDivisionCache` |
| List: role scope, buyer, search, category, "due within window", sort, paging | `PlannedBuysService` |
| `GET /api/v1/supplychain/workbench/planned-buys` | `WorkbenchLiveRowsController` |
| Notes | `PATCH .../entry` with `lineKey = PPW|<warehouse>|<item>`; stored in `LineEntry`/`EntryChange` like MSP lines (the empty `PlannedBuyEntry` table is not used) |

`GET planned-buys` parameters: `division` (required, must have a window), `buyer`, `search`, `category`,
`withinWindowOnly`, `sort` (releaseDate, item, warehouse, supplier, buyer, category, updated), `descending`,
`refresh`, `page`, `pageSize`, and `all=true` for every buy as one page, which the portal uses and filters in the
browser ([07](07-spreadsheet-lists-and-shared-columns.md)). The response carries `windowDays` and `liveAvailable` (false = MOVEX could not be
read; no rows, since none are stored). Saving a note on a planned buy reads MOVEX first to find who holds it;
if MOVEX cannot be read the answer is 503 `MOVEX_UNAVAILABLE` and nothing is saved.
**Replaces:** Stargile's PPW page (one buyer at a time, release date moved two weeks ahead by hand) and the
24-month MSP run done on request to see the long-lead customers.

## Rows

One row per planned purchase proposal (`MVXCDTA.MPOPLP`), read live, with the columns of Stargile's PPW export
(validated query: `MSP/context/DBSRV-discovery/07-ppw-all-buyers.sql`; MPN and Text come from
`COMCDTA100.ZPOPEXTN`). Notes are kept per **warehouse + item** in `PlannedBuyEntry`, so they survive MRP
renumbering the proposal. Buyers get PPW as their default row type; planners and managers keep All.

## Window (release date `PORELD`)

| Division | Planned buys shown | Source |
|---|---|---|
| D | release date before today + 14 days | Stargile PPW (`07-ppw-all-buyers.sql:75`); purchasing 2026-11-18 |
| L | release date before today + 7 days | purchasing 2026-11-18 |
| Long-window customers (both divisions) | release date before today + 2 years | purchasing 2026-11-18 |

Same status (00–60) and action-message (≤ B7) filters as Stargile's screen. No "from" date: overdue proposals stay.

## Long-window customers

Three customers whose lead times run up to two years. Each is configured with **customer numbers** (for MOs that
have a customer order) and **item groups** (for MOs that do not). The values live in the deployed
`appsettings.json`, not in this repository; the confirmed list and the lookups behind it are in
`MSP/context/DBSRV-discovery/12-ppw-long-window-checks.sql` (queries 0a and 0b). In those lookups the item-group
codes equal the account numbers; an account marked "Do not use" (status 90) is excluded.

```json
"PlannedBuys": {
  "WindowDays": { "D": 14, "L": 7 },
  "LongWindowDays": 730,
  "LongWindowCustomers": [
    { "Name": "<customer>", "CustomerNumbers": [ "<OKCUNO>" ], "ItemGroups": [ "<MMITGR>" ] }
  ]
}
```

## Which customer a planned buy is for

`MPOPLP` has no customer column. Purchasing's answer (2026-11-18): use the customer MSP shows. A planned buy belongs
to a customer when an **open MO** for that customer uses the item in the same warehouse. MSP names an MO's customer
like this (`MSP/context/MSP-Prod/db/dbmovex.php:382-387, 643-679`):

1. The MO has a customer order (`MWOHED.VHRORN` not blank) → `OOHEAD.OACUNO` → `OCUSMA.OKCUNM`. If `VHRORN` is not a
   customer order it is a parent MO, which MSP follows up.
2. The MO has no customer order → the item group of the MO's product (`MITMAS.MMITGR`), printed as the group's
   text (`CSYTAB`, `CTSTCO = 'ITGR'`, `CTTX40`).

So MSP's Customer column holds both account names and item-group texts; a "customer" with no account is an item
group. Open MOs as MSP selects them: `VHWHST <= '60'`, `VHWHHS <= '70'` (`MSPMailer.php:67`); materials
`VMWMST < '99'` (`dbmovex.php:485`). **No start-date limit**, unlike MSP's 12-month range.

**Shared components** (an item used by a long-window customer and by others): the long window wins and the row
lists every customer the item serves (purchasing, 2026-11-18; to confirm with buyers).

## Verified 2026-11-18 (division D)

| Planned buys due between 14 days and 2 years | Buys | Items |
|---|---|---|
| Traced to a long-window customer | 718 | 444 |
| Traced to other customers only | 594 | 324 |
| No open MO uses the item | 1 | 1 |

- The rule sees practically all demand; the untraced buy belongs to another customer's item group.
- Latest release date then: 2027-12-13 (MOVEX plans about 13–15 months ahead).
- Each query ran in 2 seconds or less, so the rows can be read live.
- In MSP's 17 Nov D file, most of these customers' MOs had no customer order (identified by item group); one
  customer's MOs all had one. Both keys are therefore needed.
- None of the three customers appeared in division L's MSP file. L's exception is configured but changes nothing today.

## Screen

The buyers' default view carries about 700 more rows than a 14-day view. Sort by release date, show a Customer
column, and offer a **Due within 14 days** quick filter that gives the plain Stargile view in one click.

## Before deployment

- Check that **the service's DB2 account** can read `COMCDTA100.ZPOPEXTN` (query 1 of the 12 file, run as that user).
  Hector's account can (2026-11-18).
- Put the `PlannedBuys` block, with the long-window customers, in the deployed appsettings file.
- Step by step, with checks and rollback: [uat-deployment.md Section 7d](../runbooks/uat-deployment.md#section-7d-ppw-planned-buys-open-po-actions-and-workbench-schema-2-release-of-2026-11-25).

## Build outline (tests first)

1. `PlannedBuys` configuration and its validation.
2. A live fetcher: query 07 plus the customer tracing (12 file, query 3), Polly like the other DB2 readers.
3. Rows: `type` filter value for planned buys; customer list per row; entries through `PlannedBuyEntry`.
4. Portal: type filter, PPW default for buyers, Due within 14 days, download in the PPW layout.
