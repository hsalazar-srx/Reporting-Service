# Supply Chain module

The Supply Chain module is a set of pages in SM-Portal (`/supply-chain`) backed by Reporting-Service. Its purpose
(Hector, 2026-11-18): **consolidate every data source and data-entry point buyers use into one view, so each fact
is updated once and stays current**, instead of being retyped into MOVEX, Excel trackers and e-mails.

This folder documents every feature of the module, built and planned. One document per feature:

| # | Feature | Status | Document |
|---|---|---|---|
| 1 | Workbench: MSP lines, cards, OK/NG, edits | Built, in `master` (UAT set-up: runbook 7c). MSP file freshness and daily marks built 2026-12-03 (branch); live corrections (PO raised since the file, cancelled PO, PO not yet sent) built 2026-12-03 (stacked branch) | [01-workbench-msp-lines.md](01-workbench-msp-lines.md) |
| 2 | Dashboard: backlog per buyer, trend, trend backfill, MSP range marker | Built, in `master` | [02-dashboard.md](02-dashboard.md) |
| 3 | PPW planned buys | Verified against MOVEX 2026-11-18; built 2026-11-24/25 (branches) | [03-ppw-planned-buys.md](03-ppw-planned-buys.md) |
| 4 | Open PO actions (the weekly supplier action report) | Port verified line for line 2026-11-19; built 2026-11-24/25 (branches) | [04-open-po-actions.md](04-open-po-actions.md) |
| 5 | Reports and Categories tabs | R1 built; tabs not built (slice 6) | [05-reports-and-categories.md](05-reports-and-categories.md) |
| 6 | Supplier replies and MOVEX updates | Idea; needs decisions | [06-supplier-replies.md](06-supplier-replies.md) |
| 7 | Spreadsheet-style lists; the shared columns and the Category menu per list | Built 2026-11-25 (branches) | [07-spreadsheet-lists-and-shared-columns.md](07-spreadsheet-lists-and-shared-columns.md) |
| 8 | Feedback and bugs: a form in the module, a list with a status per item (also the UAT channel) | Built 2026-12-04 (branch) | [08-feedback.md](08-feedback.md) |
| 9 | Two tabs: Open PO actions folded into MSP lines, PO-only rows, notes carried to MSP lines | Reporting-Service built 2026-12-04 (branch) | [09-two-tabs.md](09-two-tabs.md) |

---

## What it replaces

| Today | Feature that replaces it |
|---|---|
| MSP Excel file worked weekly by buyers (Kar Mei's WW workbook, Category Menu tab) | 1 Workbench |
| Real-Time MSP and Open PO status trackers (Excel) | 1 Workbench, 3, 4 |
| Stargile PPW page, one buyer at a time, release date moved 2 weeks ahead by hand | 3 PPW planned buys |
| 24-month MSP run on request for the long-lead customers | 3 (long window) |
| Crystal Reports OPO exported to Excel, details typed into the copy | 4 Open PO actions |
| IE9-only Smart Workbooks | 4 Open PO actions |
| Weekly supplier action report (DBSRV view), replies retyped into MOVEX and the trackers | 4, then 6 |

Everything people write against a row (category, details, planners notes) is stored in the Workbench's SQLite
store, with a history of every change. MOVEX is read-only from this module today.

---

## Row types

| Type | Source | Key | Read |
|---|---|---|---|
| MSP line | MSP's daily file on SRXAPP03 | `Division` + MSP line key | Synced daily into SQLite |
| PPW planned buy (planned) | MOVEX `MPOPLP`, live | warehouse + item | On page load |
| Open PO action (planned) | MOVEX `MPLINE` / `MPHEAD` / `MITPLO` / `CSYCAL`, live | PO.line.sub | On page load |

An Open PO action whose PO line is already on an MSP row is shown on that row. Since 2026-12-04 the others are
"PO only" rows in the MSP lines tab ([09](09-two-tabs.md)).

---

## How it fits together

```mermaid
---
config:
  theme: light
  layout: elk
  look: classic
---
flowchart LR
    subgraph SRXAPP03
        MSP["PHP MSP<br/>daily 05:30"] --> OUT["Output share<br/>MSP*.xlsx"]
    end
    subgraph AS400["AS/400 (DB2)"]
        MPLINE["MPLINE / MPHEAD"]
        MITPLO["MITPLO"]
        MPOPLP["MPOPLP"]
        CSYCAL["CSYCAL"]
    end
    subgraph RS["Reporting-Service (SRXWEBAPP1)"]
        SYNC["WorkbenchSync"] --> DB[("Workbench SQLite<br/>lines, entries, history,<br/>daily counts")]
        LIVE["Live reads<br/>(cached 60 s)"]
        API["/api/v1/supplychain/workbench/*"]
        DB --> API
        LIVE --> API
    end
    subgraph Portal["SM-Portal"]
        PROXY["/supply-chain/* proxy<br/>role from AD, edit audit"]
        UI["Workbench · Dashboard ·<br/>Reports · Categories · Feedback"]
    end
    OUT --> SYNC
    MPLINE --> LIVE
    MITPLO -.planned.-> LIVE
    MPOPLP -.planned.-> LIVE
    CSYCAL -.planned.-> LIVE
    API --> PROXY --> UI
```

---

## Where things live

| What | Where |
|---|---|
| Domain code | `src/Reporting.Infrastructure/Domains/SupplyChain/` (`MspOutput/`, `Workbench/`, R1 fetcher) |
| API | `src/Reporting.Api/Controllers/WorkbenchController.cs` (sync, backfill), `WorkbenchEntriesController.cs` (rows, summary, trend, categories, entry), `WorkbenchLiveRowsController.cs` (planned-buys, po-actions), `WorkbenchFeedbackController.cs` (feedback) |
| Configuration | `appsettings.json` sections `WorkbenchSync`, `SupplyChainRules`, `WorkbenchLiveRead`, `PlannedBuys` (long-window customers only in the deployed file), `RateLimiting:WorkbenchPermitLimit` |
| Data file | SQLite at `WorkbenchSync:DatabasePath`, schema 2 since 2026-11-25 ([07](07-spreadsheet-lists-and-shared-columns.md)), schema 3 (Feedback table) from the feedback build ([08](08-feedback.md)), schema 4 (who last changed each entry field, [07](07-spreadsheet-lists-and-shared-columns.md)); upgraded on start, older builds refuse it |
| UAT set-up | [runbooks/uat-deployment.md](../runbooks/uat-deployment.md) sections 7c (MSP lines, sync), 7d (PPW, Open PO, schema 2), 7e (live corrections), 7f (feedback, schema 3) and 7g (two tabs, schema 4); troubleshooting in [runbooks/TROUBLESHOOTING.md](../runbooks/TROUBLESHOOTING.md) |
| Decisions | [ai/evidence/decision-log.md](../../ai/evidence/decision-log.md) (2026-11-09 rename, 2026-11-19 consolidation, 2026-11-25 spreadsheet lists and per-list menu, 2026-12-03 MSP file freshness, 2026-12-03 live corrections to the file, 2026-12-04 feedback in the module, 2026-12-04 two tabs) |
| Portal | SM-Portal `src/Controllers/SupplyChainController.cs`, `src/Services/SupplyChainAccess.cs`, `frontend/src/components/supply-chain/` |
| Verification queries (local, not in a repo) | `C:\Projects\MSP\context\DBSRV-discovery\07`, `12`, `13`, `14` `*.sql` |
| Knowledge vault | design notes `reviews/2026-11-03-supply-chain-buyer-view-design-note.md`, `reviews/2026-11-19-supply-chain-workbench-adds-ppw-planned-buys-and-open-po-actions-design-note.md`; project `projects/purchasing-process-improvements.md` |

## Roles

From the person's AD groups, resolved by SM-Portal (manager over planner over buyer) and sent to Reporting-Service
as trusted headers (`X-SC-User`, `X-SC-Role`). Reporting-Service decides what each role sees and edits
(`SupplyChainPermissions.cs`).

| Role | AD group | Sees | Edits |
|---|---|---|---|
| Buyer | `pur-buyer` | lines of their own buyer codes | Category, Details on own lines (not generic codes) |
| Planner | none yet (proposed `pur-planner`) | every line | Planners Notes |
| Manager | `pur-manager`, `pur-admin` | every line | Category, Details on every line, including generic codes |

The Reports tab follows the report roles (`rpt-supplychain`, `rpt-supplychain-mgmt`), not the Workbench role.

**Test users (UAT only, temporary, from 2026-11-30).** Testers who can't use Windows sign-in, such as Melbourne (a
domain SRXGLOBAL doesn't trust), can sign in to SM-Portal with a test account. Each test account is given its roles in
SM-Portal's server secrets file, in place of AD groups. This also covers the planner role before `pur-planner` exists.

- **What Reporting-Service receives:** the same headers as for a Windows user, with `X-SC-User` set to `UAT\<name>`.
  Nothing changes here.
- **How a buyer's lines are found:** `BuyerCodesFor` strips the domain, so the name must be the tester's MOVEX buyer
  code. If it isn't, add a `BuyerAccount` row.
- **Where it is set up:** SM-Portal decision 006 and its runbook section "Test Users in UAT".
