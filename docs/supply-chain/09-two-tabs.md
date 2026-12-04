# 9. Two tabs: Open PO actions folded into MSP lines

**Status:** Reporting-Service side built 2026-12-04 (branch `feat/workbench-two-tabs`); portal side in progress.

**Why.** Ruwani's feedback (2026-12-02) asked for two tabs, PPW planned buys and MSP lines, so that each update is
entered once. Before this change a buyer could find the same PO line twice: on the MSP line that MSP allocated it to,
and on the Open PO actions tab. Each place had its own note. Hector decided on 2026-12-02 that the Open PO actions tab
goes, its actions show on MSP lines, and PO lines that are on no MSP line show in the MSP tab as "PO only" rows.

## What a row is now

| Kind | What it is | Key | Its note |
|---|---|---|---|
| `Msp` | A line of the MSP file. When its PO line is open in MOVEX it carries that line's supplier report action (`poAction`) | MSP line key | The MSP line's own |
| `PoOnly` | An open PO line (status 15–74, as read for [04](04-open-po-actions.md)) on no open MSP line | `PO|<po>.<line>.<sub>` | The one written on the Open PO actions tab, or on this row |

A PO line is on no MSP line when it is:
- a stock buy;
- a PO for an MO outside MSP's range;
- a PO that MSP's first-in, first-out allocation left over (`dbmovex.php:1241-1281`);
- a PO line whose MSP line has gone from the file.

## The API

`GET .../workbench/rows` takes `includePoOnly=true`.
- The PO-only rows come after the MSP lines, ordered by PO, line and subline.
- Each row says what it is in `kind` (`Msp` or `PoOnly`).
- `poOnlyIncluded` in the response is false when the open PO lines could not be read. The MSP lines still come back.
- The open PO lines are read once per request, for both the actions on MSP lines and the PO-only rows (cached 60 s).

| Filter | On PO-only rows |
|---|---|
| Role scope | The PO line's buyer (`MITBAL.MBBUYE`), as on the Open PO actions tab |
| Buyer, search, category | Applied. Search covers PO line, item, description, supplier code and name, and warehouse |
| Type | A Type filter leaves PO-only rows out: they have no MSP type |
| Cards, OK/NG | Ignored with `includePoOnly`. Both are about MSP lines, so no PO-only rows are added |

A PO-only row has no MO, customer, MSP status or quantities. Its OK/NG is null, because there is no MO to be on time
for. Its ETA follows the same rule as on MSP lines (the confirmed date, none at a no-ETA status).

`poAction` on every row now also carries the supplier report's other columns: warehouse, quantities, status, dates,
buyer, supplier, supplier name, working days and the MRP action message. The portal builds the "Download as Open PO
actions" sheet from the MSP tab with them, so buyers' formulas keep working.

`GET po-actions` stays for now. The portal no longer calls it once its side is deployed.

## Notes follow the PO line onto the MSP line

When an MSP line names a PO line that has a note on its `PO|` key, the note is copied to the MSP line. That happens
when the file first links a PO-only line to an MO shortfall, and on the day of the upgrade for lines already linked.

- **When:** at every sync (inside the same transaction as the file), and once at start for every division.
- **Only onto an MSP line with no entry row at all.** An MSP line's own note is never overwritten, and neither is one
  that someone cleared on purpose.
- **Who and when:** the copy keeps who wrote the note and when. The history records the carry as
  `Workbench (carried from PO|…)`, at the time of the carry.
- **The `PO|` entry stays.** If the PO line becomes PO-only again, its note is still there.

## Category

On an MSP line the menu now offers the Open PO codes too (`CategoryView.AcceptedFor`). This is the default until
purchasing answers Q9 ("should MSP lines that carry a PO action also offer the Open PO codes?"). The rule is a set of
views, so changing it is one line. PO-only rows keep the Open PO codes.

## Not done here

- **The coverage count:** how many open PO lines are on no MSP line. The plan had a read-only script count it first,
  but this session cannot reach MOVEX. The count is visible in UAT as the number of "PO only" rows per division.
