# 5. Reports and Categories tabs

**Status:** R1 built and in the catalog. The Reports and Categories tabs of the module are slice 6, not built.

## Reports tab

Shows the Supply Chain reports from the Reporting-Service catalog (`domain: SupplyChain`). The tab appears only for
a person whose report roles allow at least one of them (`rpt-supplychain`, `rpt-supplychain-mgmt`, `rpt-admin`);
the Workbench role does not decide it.

| Report | Catalog id | Status | Role |
|---|---|---|---|
| R1 POs Issued by Buyer | `supplychain.po-issued-by-buyer` | Built (PR #15) | `Reporting_SupplyChain_Management` |
| R2 MSP backlog | — | Planned (purchasing spec v2) | — |
| R3 PPW port | — | Planned; may be served by the PPW planned-buys download ([03](03-ppw-planned-buys.md)) | — |

R1 counts the POs each buyer issued, per week and per day, with PO lines; a PO counts on the day it was first
printed and sent (`MPHEAD.IALEDT`). Five sheets: POs per buyer per week, PO lines per buyer per week, Daily, PO
Detail, Definitions. Live from MOVEX, JSON or Excel.

## Categories tab

The Category menu buyers choose from (`Category` table). Since schema 2 (2026-11-25) each entry says which lists it
is offered on (MSP lines, PPW planned buys, open PO lines). The seed holds the three sheets' own menus: the WW41
workbook's 19 entries, the PPW KPI codes and the OPO PPC reason codes (`CategoryMenu.Default`, 36 entries). After
the seed the database is the source of truth. The evidence and the upgrade of older stores are in
[07](07-spreadsheet-lists-and-shared-columns.md#the-category-menu-per-list).

Planned: managers maintain the menu, adding and retiring entries and choosing their lists. The details of the screen
are still to agree; the store already takes the lists (`AddCategory(name, example, views)`). Retired entries stay,
so old values remain readable. `Received` is special: it makes a line OK (`SupplyChainRules:OkCategory`) and must
not be retired.

The 19 MSP names were checked against the workbook's Category Menu tab on 2026-11-25 and match. Two entries have a
trailing space in the workbook, which the store trims.
