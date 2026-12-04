# 7. Spreadsheet-style lists, and the columns every list shares

**Status:** Built 2026-11-25 on branches `feat/workbench-ppw-and-open-po-actions` (Reporting-Service) and
`feat/supplychain-ppw-and-po-actions` (SM-Portal). Not yet tried with real data in the portal.

Buyers work these lists in Excel today. They filter and sort every column there, and then type their reasons and
remarks into the copy. The Workbench lists should behave the same way, so that dropping the copy costs buyers nothing.

## What a person can do in each list

PPW planned buys, MSP lines and Open PO actions all behave the same way:

| Excel | Workbench |
|---|---|
| AutoFilter arrow on every heading | Funnel button on every heading, opening a menu with: sort A to Z / Z to A (smallest to largest for numbers, oldest to newest for dates); a condition (contains for text, from / to for numbers and dates); a tick list of the column's values with a count each, `(Select all)`, `(Blanks)` and its own search |
| The tick list only offers what the other filters leave | The same |
| Search box in the value list, then OK, keeps the matches | The same (`(Select all search results)`) |
| Funnel icon on a filtered column | Filled funnel; a chip above the list per filter, removed with one click; "Clear all filters (n)" |
| Click a heading to sort | Click the column name; again to reverse; blanks stay last |
| A typed cell stays visible until the filter is reapplied | A row edited since the filters were set stays in view until a filter, the search, the sort or the page changes |
| Save a filtered sheet | "Download Excel" saves the rows the filters leave, in the order shown, in the list's existing export layout |

Each list also has its own search box above it. The search looks only in that list's fields, and every word typed
must be found:

| List | Search looks in |
|---|---|
| PPW planned buys | item, description, MPN, supplier code and name, plan order, warehouse, customers |
| MSP lines | item, MO, description, supplier, customer, PO line |
| Open PO actions | PO line, item, description, supplier code and name, warehouse |

Quick filters stay where buyers expect them. On PPW, "Due within 14 days only" is the filter of the new Window column
(Stargile's plain view). On MSP lines, the cards and "Show lines gone from MSP" choose which lines are loaded. The
Action filter on Open PO actions is now the Action column's tick list.

Each list keeps its filters while another list is looked at, as the sheets of one workbook do.

## How: the whole list is loaded once, filtered in the browser

Decision (Hector, 2026-11-25): load each list whole and filter it in the browser, rather than send every filter to
the server.

| | Rows (whole list a manager sees) | Source |
|---|---|---|
| PPW planned buys | D about 1,400, L about 500 | live check 2026-11-24 ([03](03-ppw-planned-buys.md)) |
| Open PO actions | D about 3,100, L about 2,700 | live check 2026-11-24 ([04](04-open-po-actions.md)) |
| MSP lines | D about 10,500, L about 14,400 rows in the 12-month MSP files of 2026-11-12 (MO header rows included; the Workbench lists components only) | `IT-Strategy/Improvements/Purchasing-Processes/November_2026` |

- `all=true` on `GET rows`, `GET planned-buys` and `GET po-actions` returns every matching row as one page (page 1,
  page size = total). Role scope still applies: a buyer gets only their own rows. SM-Portal forwards `all`.
- For MSP lines, `all` uses the same path the cards already used: every line is read and MOVEX is asked once (cached
  60 s). The server does no more work than it did for a card.
- The cards stay a server question (the server's card definition also gives the count). Everything else, including
  OK / NG, buyer and category, is a column filter in the browser.
- The old server-side filters (`buyer`, `category`, `search`, `sort`, paging, `withinWindowOnly`, `actions`) still
  work; the portal no longer uses them.
- Cost: the first open of MSP lines for a manager on L carries the largest answer (some MB before compression).
  SM-Portal compresses these answers itself (below), so this does not depend on IIS dynamic compression being
  installed on SRXWEBAPP1. The hop from Reporting-Service to SM-Portal is on the same server and stays uncompressed.
  Confirmed on UAT 2026-11-26: the lists arrive with `Content-Encoding: gzip` (browsers offer Brotli on HTTPS only).

### Measured on real data, 2026-11-25 (local services, division D, manager)

| List | Rows | JSON per row | Whole list, unpacked | Server, cold |
|---|---|---|---|---|
| MSP lines | 9,164 | 587 bytes | about 5.4 MB | 1.9 s (every line + MOVEX); 0.09 s within the minute |
| PPW planned buys | 1,593 | 785 bytes | about 1.25 MB | 1.1 s |
| Open PO actions | 3,082 | 604 bytes | about 1.9 MB | 0.05 to 0.65 s |

Before compression this is under half a second on the office LAN but several seconds over a slow VPN, so these
safeguards were added:

| Risk | Safeguard | Where |
|---|---|---|
| Large answers on slow links | SM-Portal compresses the Supply Chain read answers (Brotli, else gzip, fastest level); nothing else is compressed | SM-Portal `Middleware/SupplyChainCompression.cs` |
| Several people opening a list when the 60 s MOVEX memory ends each run the same DB2 read | Asks for the same division while a read is running share it; one asker leaving does not cancel it for the others; an older read never overwrites a newer answer | `LiveDivisionCache` |
| Opening MSP lines read every line and MOVEX twice (the list and the card counts at once) | The card counts are asked after the list has loaded, and find MOVEX already read | portal `MspLinesView.tsx` |
| Every save re-read the card counts (every line, and MOVEX once its minute is up) | Read once, 3 s after the last of a burst of saves; once at the end of a bulk edit | portal `MspLinesView.tsx` |
| A list left open shows old data (lists stay loaded while another is looked at) | A list shown again, or a browser tab that comes back, is read again if it loaded more than 5 minutes ago; filters and unsaved typing are kept | portal `useWholeList.ts` |

### End to end on real data, 2026-11-25 (portal + Reporting-Service on a laptop, MOVEX, division D, manager)

Script: the browser signs in with the Windows account, reads only, and records counts and timings. All checks
passed. The list arrives whole; the summary is asked only after the list; categories and supplier names are present;
there is one row per PO line; switching lists asks the server nothing; there are no page errors.

| | MSP lines | PPW planned buys | Open PO actions |
|---|---|---|---|
| Rows (all of them) | 9,164 | 1,589 | 3,077 |
| Unpacked / on the wire (Brotli) | 5,746 KB / 682 KB | 1,258 KB / 172 KB | 1,947 KB / 227 KB |
| Server, cold | 2.5 to 3.0 s | 1.1 to 1.3 s | 0.14 to 0.2 s |
| On screen after | 2.8 to 3.5 s | 1.2 to 1.4 s | 0.3 s |

Working the 9,164 MSP lines in the browser:

| Action | Time |
|---|---|
| Open a column menu (192 suppliers) | 76 to 111 ms |
| Apply a filter | 119 to 148 ms |
| Search, including the 250 ms typing pause | about 380 ms |
| Sort | 40 to 65 ms |
| Draw 500 rows per page | about 400 ms |
| Switch back to a loaded list | about 125 ms |
| Browser memory, three lists loaded | 111 MB |

Found and fixed by this run:

- **PPW rows shared a key.** A planned buy's note is kept per warehouse + item, but MOVEX often holds several proposals
  for one item: D had 143 items with 420 rows (up to 13 for one item), L 108 items with 341 rows. The screen now tells
  rows apart by plan order; all proposals of an item share one note, as designed.
- **Is one note per item right?** Buyers' own PPW sheet (28 Sep) mostly agrees. Among items with several proposals,
  the KPI reason differs between proposals for 6 of 279 items in D and 1 of 35 in L. Remarks differ more: 12 of 279
  in D, but 13 of 35 in L. To confirm with purchasing whether L needs notes per proposal.
- **A cold MSP list read MOVEX twice in a row.** The PO status of every line, then the division's open PO actions.
  The two reads now run side by side (`WorkbenchRowsService`, whole-list path). Measured gain still to be confirmed
  after a restart.

Seen, not changed: five "Refresh from MOVEX" on the open PO list at the same second took 3.4 s together. A refresh
does not share an earlier read, by design, so DB2 served them one after another. This is rare enough to leave.

How fresh each part is: MSP lines, once a day (the 05:30 MSP run, synced 05:45 to 09:30). PO status, ETA, planned
buys and open PO actions, MOVEX as of at most a minute before the list loaded ("Refresh from MOVEX" reads again).
Notes, as of when the list loaded; a save is checked against what the screen showed, so someone else's change is
never overwritten unseen.

Watch: MSP lines grow with MSP's range (6 to 12 months took D from about 6,400 to 9,500 lines). A 24-month daily
run would roughly double the largest answer.

Portal code: `frontend/src/components/supply-chain/gridModel.ts` (filter, sort and search rules, tested without a
browser), `DataGrid.tsx`, `ColumnMenu.tsx`, `GridToolbar.tsx`, `useWholeList.ts`.

## Should Category, Details and Planners Notes be on every list?

The three columns came from the MSP workbook. The question is whether buyers write the same things against planned
buys and open PO lines. These are the column profiles of the buyers' own working copies, counted 2026-11-25:

| Sheet (file) | Column buyers type into | Filled | What it holds |
|---|---|---|---|
| MSP WW41 (`WW 41_Single Real-Time Weekly MSP Report_05-Oct-2026.xlsx`) | Category | 1,308 of 3,648 | menu (Category Menu tab, 19 entries) |
| | Details / Issue | 539 | free text |
| | Planners Notes | **0** | — |
| MSP WW44 consolidated (`CONSOLIDATED_WW 44_…26-Oct-2026.csv`) | Category / Details/Issue / Planners Notes | 1,397 / 484 / **0** | as WW41 |
| PPW D (`PPW_28Sep26 Planned buys weekly generated demand.xlsx`) | KPI reason code | 926 of 926 | menu ("KPI code" tab, codes effective 22 Jul 2024) |
| | Remark | 801 | free text |
| | Aging | 580 | a number in 579 of them |
| PPW L (same file) | KPI reason code / Remark / Aging | 299 / 226 / 43 of 299 | as D |
| OPO L01 WW40 (`OPO_280926_WW40_L01 outstanding orders.xlsx`) | PPC Reason Code | 2,407 of 2,407 | menu ("reason code" tab, a list per action) |
| | Remark | 174 | free text |
| | Comments WK 33 (Latest ETA) | 2,375 | a date in 2,215 of them, else text such as TBA |
| | Unconfirmed | 189 | small whole numbers (2 to 25) |

Neither the PPW nor the OPO sheet has a planners column. Buyers' own words are in the requirement deck presented to
purchasing (`Requirment for Supply Chain_Dashboard & Report Automation.md`, page 2). Today there are "three different
reason-code lists" and the "same PO, ETA, reason and remark keyed into PPW, OPO and MSP". The deck proposes "one
standard reason-code list".

Verdict, from that evidence:

- **Category: yes, on every list.** It is the reason code buyers already pick on every PPW and OPO row. Before this
  change, though, the menu was the MSP one. It lacked the most used values of the other two sheets: "Executed" is
  1,381 of 2,407 OPO rows, and "PO Released" in its spellings is 168 of 926 PPW rows. Fixed by the per-list menu
  below.
- **Details / Issue: yes, on every list.** It is the Remark column of the PPW and OPO sheets.
- **Planners Notes: no evidence for PPW or OPO, and none of use on MSP either.** It is empty in both MSP samples.
  Only the Planner role can write it (`SupplyChainPermissions`), and that role has no AD group yet. Decision (Hector,
  2026-11-25): **keep it on every list** for now.

## Who last changed each field (2026-12-04)

Ruwani's feedback (2026-12-02) asked for "last updated" per field: a line's single "Updated" stamp says nothing about
whether a Category set three weeks ago is still current when someone added a Details line today.

- **Stored per field.** `LineEntry` keeps who last changed Category, Details and Planners Notes, and when (schema 4).
  A save stamps only the fields it changes. The line's own `UpdatedBy` / `UpdatedUtc` stays: it is the last change of
  any field.
- **Filled once from the history.** The upgrade takes each field's latest `EntryChange` row. A field with no history
  has no stamp.
- **Clearing a field stamps it,** so the list can say who emptied it.
- **A carried note keeps its stamps** (doc [09](09-two-tabs.md)): the author, not the carry.
- **API:** each `entry` carries `categoryUpdated`, `detailsUpdated` and `plannersNotesUpdated`, each `{ by, utc }` or
  null.
- **On screen (SM-Portal):** "updated 04 Dec" under each field that holds text, in the person's own time zone (the
  year is added when it is not this year), with who and when on hover. An empty field shows nothing, even one that was cleared; the history has that.

Why stored columns, not the latest history row read on every load: the lists read about 10,000 entries a time, and a
carried note's history row names the Workbench, not the person who wrote it.

The weekly colours of slice 7d (amber for a value from before this week's Monday, green for one changed this week) will
read these stamps.

## Plan orders and POs told apart (2026-12-04)

The same feedback found plan orders and POs easy to confuse: both are 7-digit MOVEX numbers. Decision (Hector,
2026-12-02): no MOVEX change; the Workbench labels them. A PPW plan order shows a grey **PLO** in front, an MSP line's
PO line a blue **PO**. Only the screen shows the label: downloads, sorting, filters and search use the bare number.
Nothing changes in Reporting-Service.

## The Category menu, per list

Decision (Hector, 2026-11-25): there is one menu, and each entry says which lists it is offered on (`msp`, `ppw`,
`po`). Each list's dropdown shows only its own reasons. A category saved on a row must be offered on that row's list,
otherwise the answer is 400 `INVALID_CATEGORY` (the row's list comes from its key: `PPW|`, `PO|`, otherwise MSP).

The seed (`CategoryMenu.Default`, 36 entries) comes from the three sheets' own menus:

| List | Entries | Source |
|---|---|---|
| MSP lines | the 19 entries of the WW41 workbook's Category Menu tab (names checked against the tab 2026-11-25) | MSP WW41 |
| PPW planned buys | the 8 KPI codes effective 22 Jul 2024, without their numbers, plus "PO Released" | PPW "KPI code" tab |
| Open PO lines | the PPC reason codes of every action type together (17) | OPO "reason code" tab |

Where two sheets use the same words, one entry serves both. "Customer Supply" and "Pending Supplier/Pending Buyer
Action" are on all three lists; the first six MSP entries are also PPW codes.

Schema 2 of the store adds `Category.Views`. A store written by an earlier build is upgraded once on start:
- Its entries keep `msp`.
- An entry the default menu also has gains the default's lists.
- The other default entries are added at the end.
- Retired entries stay retired.
`GET categories` returns `views` for each entry.

Left for purchasing (Ruwani, Kar Mei) to agree, for the "one standard list" the deck asks for:

- Near-synonyms kept apart for now: "Expediting" / "Expedition In Progress", "In-Transit" / "Part In-Transit",
  "Others-Please specify" / "Others-Please explain" / "Others", "Pending PO confirmation" / "Pending Supplier".
- OPO reason codes depend on the action (a different list for pull in, push out, cancellation, please confirm). The
  Workbench offers the union on every open PO line.
- PPW codes 1 to 7 carry an "Exemption" flag for the KPI. The Workbench does not record it yet.

## Gaps the evidence shows, not built

Each needs a decision from purchasing before it is built.

- **Latest ETA on open PO lines.** Buyers type a date on 99% of OPO rows ("Comments WK 33 (Latest ETA)"). Is it the
  confirmed date MOVEX should hold (`MPLINE.IBCODT`, shown live), or a separate buyer estimate? If MOVEX should hold
  it, the gap is a MOVEX update, which is feature [06](06-supplier-replies.md).
- **Aging on PPW.** A number on 579 of 580 filled D rows. Its definition is not in the sheet (perhaps days or weeks
  past release). If it is derived, the Workbench can work it out instead of buyers typing it.
- **Unconfirmed on OPO.** Whole numbers 2 to 25 on 189 rows; meaning not in the sheet.
