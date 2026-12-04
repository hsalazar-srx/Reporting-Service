# Decision Log — Reporting Service

**Format:** ADR (Architecture Decision Record)

---

## ADR-001: Audit Logging Deferred to Iteration 2

- **Date:** March 2026
- **Context:** WORKSPACE_RULES.md mandates SQL Server for audit logs. Service is read-only.
- **Decision:** Defer audit to Iteration 2 using JSONL. `IAuditService` abstracts storage.
- **Rationale:** No idempotency or operational audit queries needed for read-only service.
- **Consequences:** Audit entries are `report-executed` events only.
- **Reversibility:** Yes — swap `IAuditService` implementation in Iteration 2 or 3.
- **Approval required:** Yes — Architecture Team (pending, required before T27)

## ADR-002: API Versioning from Day One

- **Date:** March 2026
- **Context:** Breaking changes will occur as domains are added.
- **Decision:** All routes use `/api/v1/` prefix. `X-Api-Version: 1.0` response header.
- **Rationale:** Zero cost at start; prevents forced migration of all callers on breaking changes.
- **Reversibility:** Not applicable — additive change.

## ADR-003: Synchronous Execution (Iteration 1)

- **Date:** March 2026
- **Context:** Cost Management reports expected < 60s. Complex Smartbooks may exceed 5 min.
- **Decision:** Synchronous with 300s timeout (configurable per report).
- **Limitation:** Async polling planned for RSAI-2 (// TODO RSAI-2: async job polling).
- **Reversibility:** Yes — add async layer in RSAI-2 without breaking existing API.

## ADR-004: Interim RBAC via AD Group Allowlist

- **Date:** March 2026
- **Context:** Full RBAC deferred to Iteration 3. Reports must not be open to all AD users.
- **Decision:** SM-Portal checks AD group allowlist (`config/reporting-access-config.json`).
- **Consequences:** Reporting team must maintain allowlist until RSAI-3.
- **Reversibility:** Yes — replace allowlist check with RbacMiddleware in RSAI-3.

## ADR-005: QuestPDF for PDF Generation

- **Date:** March 2026
- **Context:** Need composable PDF generation for Smartbook sections.
- **Decision:** QuestPDF Community Edition.
- **Risk:** Commercial license may be required (see Gap 11). Fallback: PdfSharp.
- **Approval required:** IT/Legal license review before production deployment (T21a).

## ADR-006: Azure Key Vault for Production Secrets

- **Date:** March 2026
- **Context:** WORKSPACE_RULES.md mandates Azure Key Vault for production. Not IIS env vars.
- **Decision:** Azure Key Vault for all production secrets.
- **Risk:** Azure KV may not be provisioned on SRXWEBAPP1.
- **Fallback:** Infrastructure Exception with IT if unavailable.

## ADR-007: Polly Implemented from Scratch in Db2DirectFetcher

- **Date:** March 2026
- **Context:** `DirectQueryDataSource` template has no Polly. Plan incorrectly assumed it did.
- **Decision:** `Db2DirectFetcher` implements Polly `ResiliencePipeline` independently.
- **Policy:** Retry(3, exponential) + CircuitBreaker(5 failures → 30s open).
- **Reversibility:** N/A — this is the correct approach.

## 2026-10-23: Supply Chain domain and per-department report roles

- **Date:** 23 October 2026
- **Context:** Ruwani Thilanka (Supply Chain) needs POs issued per buyer; the finance reports must stay
  hidden from her and hers from finance. Both existing reports require the single role `Reporting_Read`.
- **Decision:** New domain `SupplyChain` with report `supplychain.po-issued-by-buyer` (MPHEAD), requiring
  `Reporting_SupplyChain_Management`. Roles follow the vault's ADR-061: one report-audience Application
  Role per department and level (`rpt-<dept>`, `rpt-<dept>-mgmt`), with Business Function groups (`grp-*`)
  nested into them in AD, and `rpt-admin` for support. Enforcement stays in SM-Portal (`ReportAccess`).
- **Consequences:** SM-Portal's `config/rbac-config.json` needs the new role before anyone can see the
  report (deny by default). The two existing reports move off `Reporting_Read` later
  (`Reporting_General`, `Reporting_Finance_Management`). This delivers the per-domain roles ADR-004
  deferred to "Iteration 3", without new middleware.
- **Reversibility:** Yes — a role name in the catalog and a config entry.

## ADR-008: Rename Namespaces from SrxReporting.* to Reporting.*

- **Date:** March 2026
- **Context:** Stakeholder preference for cleaner naming.
- **Decision:** All assemblies, namespaces use `Reporting.*` prefix.
- **Approved by:** Stakeholder (verbal — March 2026).

## ADR-011: Catalog Reload Tests Trigger the Reload Explicitly

- **Date:** 2026-11-03
- **Context:** `BackgroundReload_OnFailure_ServesLastKnownGoodCatalog` and `BackgroundReload_OnSuccess_ClearsLastKnownGoodFlag` failed intermittently in full-suite runs (3 of 5 runs on master 28a12f4). They used a real 50 ms `Timer` and asserted after `Task.Delay(300/500)`. With xUnit running test classes in parallel, thread-pool pressure delays the timer callback past the wait. The timer's reads (`FileShare.Read`) also race with the test's `File.WriteAllText`.
- **Decision:** `JsonReportCatalogProvider.ReloadInBackgroundAsync()` changed from `private` to `internal` (visible to `Reporting.Tests` through the existing `InternalsVisibleTo`). The tests create the provider with `Timeout.InfiniteTimeSpan` so the timer never fires, then call and await the reload directly. The `[Collection("CatalogTests")]` attribute, added earlier to work around the timer race, is removed.
- **Rejected:** Injecting `TimeProvider`. `FakeTimeProvider.Advance` fires the callback, but the reload is fire-and-forget async file I/O, so the tests would still need to wait for it. It would add a package and a constructor parameter without removing the wait.
- **Consequences:** No production behaviour change: same constructor, timer and reload logic. The tests no longer cover the timer calling the reload; that is one line of constructor wiring.
- **Verification:** Full suite (`dotnet test`) run 12 times in a row, 225/225 passed each time.
- **Reversibility:** Yes. Revert the visibility change and the test edits.

## 2026-11-03: Supply Chain buyer view — MSP file sync and its own SQLite store

- **Date:** 3 November 2026
- **Context:** Purchasing (Ruwani Thilanka, meeting 2026-10-30) want Kar Mei's weekly "Single Real-Time
  Weekly MSP Report" Excel file replaced by a page where each buyer updates only their own lines and the
  MSP columns refresh themselves. The legacy PHP MSP on SRXAPP03 stays and writes a report file every
  weekday (Output folder, since 2017). Decisions by Hector Salazar; design note in the Knowledge vault
  (`reviews/2026-11-03-supply-chain-buyer-view-design-note.md`).
- **Decision:**
  1. A self-contained module, `Domains/SupplyChain/BuyerView` (with `Domains/SupplyChain/MspOutput`), in
     Reporting-Service, not a new service: it reuses the data sources the service already has, and is
     removed whole when Oskar's Purchase Planners Workbench takes over. SM-Portal stays the gateway
     (sign-in, `pur-buyer` / `pur-manager`, pages), with no storage of its own.
  2. Storage: one SQLite file (`BuyerViewSync:DatabasePath`, `E:\data\supplychain.db` on SRXWEBAPP1),
     `Microsoft.Data.Sqlite` 8.0.31 pinned, Dapper. This is the **only** thing Reporting-Service writes;
     its sources (MOVEX, DBSRV, the MSP Output folder) stay read-only. Not MyInvois's `audit.db`.
  3. The MSP reader finds columns by header text, never position (18 columns before hotfix 1, 20 after,
     23 after hotfix 2). MSP's `//0` is an empty MOVEX date.
  4. Line key = MO + item + occurrence. The PO line is a field, not part of the key, so raising a PO
     keeps the line and its buyer entries. Tested on the real D100 files of 29 Oct – 3 Nov 2026: day-to-day
     churn 10–130 lines instead of 80–170 with the PO line in the key.
  5. Sync: the newest daily D100 file (customer runs skipped), applied in one transaction; lines missing
     from the file are closed, never deleted; buyer entries are never touched; a file with under half the
     previous row count is refused. Timer every 15 min, 05:45–09:30 Melbourne time, plus
     `POST /api/v1/supplychain/buyer-view/sync` for a Windows scheduled task (503 when disabled or failed).
     **Off by default** (`BuyerViewSync:Enabled=false`).
  6. Share access: the `ReportingAPI` app pool runs as ApplicationPoolIdentity with loadUserProfile=false,
     and SRXAPP03 is in the untrusted CORP domain, so the service connects to `\\SRXAPP03\MSPOutput$` as
     `SRXAPP03\svc-msp-read` itself (`NetworkShareConnection`, `WNetAddConnection2`) for each sync.
     Credentials in the NTFS secrets file (ADR-009); `Setup-ServerSecrets.ps1` asks for them (optional).
     Rejected: a named app pool identity + cmdkey, which would change how the whole service runs.
- **Consequences:** Reporting-Service is no longer purely stateless: it owns one SQLite file, which must be
  on a backed-up path (`E:\data\` is in the server backup, confirmed 2026-11-04) with a nightly copy. The edit API and SM-Portal
  pages follow after purchasing validate the scope (2026-11-04).
- **Reversibility:** Yes — the module, its settings and its file can be removed without touching reports.

## 2026-11-09: Rename "buyer view" to "Workbench"

- **Date:** 9 November 2026
- **Context:** The module began as Kar Mei's weekly file for buyers. It is now the shared working list of
  the Supply Chain module in SM-Portal, read by buyers, planners and managers (planners and managers see
  every line), and the plan already calls this tab the Workbench. The name no longer described the code.
- **Decision:** Rename everything called "buyer view" to **Workbench**, in one commit with no behaviour change:

  | Was | Now |
  |---|---|
  | `Domains/SupplyChain/BuyerView`, namespace `...SupplyChain.BuyerView` | `Domains/SupplyChain/Workbench`, `...SupplyChain.Workbench` |
  | `BuyerViewStore`, `BuyerViewSync`, `BuyerViewSyncService`, `BuyerViewController`, `BuyerViewEntriesController` | `WorkbenchStore`, `WorkbenchSync`, `WorkbenchSyncService`, `WorkbenchController`, `WorkbenchEntriesController` |
  | route `/api/v1/supplychain/buyer-view/...` | `/api/v1/supplychain/workbench/...` |
  | configuration and secrets section `BuyerViewSync` | `WorkbenchSync` |
  | error code `BUYER_VIEW_NOT_CONFIGURED` | `WORKBENCH_NOT_CONFIGURED` |

  Kept because they are accurate: the Buyer role, `BuyerAccount`, buyer codes, and the `SupplyChainRules` section.
- **Why now:** Nothing was deployed. The UAT steps (data folder, secrets-file entry, `appsettings.UAT.json`
  section, first sync) had not been done, and SM-Portal had no caller yet, so no server configuration, secrets file or
  client used the old names. Renaming after a UAT deployment would mean coordinated changes to server
  files, the secrets file and SM-Portal.
- **Consequences:**
  - Any server configured under the old names must rename its `BuyerViewSync` section (appsettings and the
    `secrets.json` block) to `WorkbenchSync`. None was, as of this entry.
  - Earlier entries in this log, the vault design note (`2026-11-03-supply-chain-buyer-view-design-note.md`)
    and PR #16 keep the old names; they are a record of what was decided at the time.
- **Verification:** Full suite 445/445 before and after. `git mv` was used so file history follows.
- **Reversibility:** Yes, but cheaper the sooner it is done.

## 2026-11-19: The Workbench consolidates MSP lines, PPW planned buys and Open PO actions

- **Date:** 18–19 November 2026
- **Context:** Buyers work from several sources and retype the same facts into each: the MSP Excel file, Stargile's
  PPW page (one buyer at a time, release date moved two weeks ahead by hand), the Crystal Reports OPO output
  exported to Excel with details added, IE9-only Smart Workbooks, and the weekly supplier action report whose
  replies are retyped into MOVEX and the Real-Time MSP and Open PO status trackers. Hector set the module's goal:
  consolidate every data source and data-entry point into one view, so each fact is updated once and stays current.
- **Decision:**
  - The Workbench gets two more row types, read live from DB2: **PPW planned buys** (`MPOPLP`, Stargile's PPW logic)
    and **Open PO actions** (a port of the DBSRV view behind the weekly supplier action report).
  - PPW window: release date before today + 14 days (D), + 7 days (L), + 2 years for three long-window customers,
    configured by customer number and item group in the deployed appsettings. A planned buy's customer is traced
    the way MSP names an MO's customer; shared components take the long window.
  - Open PO actions reproduce the supplier report's action exactly (same labels), keyed PO.line.sub, shown on the
    MSP row when the PO line is already there.
  - What buyers type against any row (category, details, notes) is stored in the Workbench store with history,
    replacing the Excel copies of the exports. MOVEX stays read-only for now.
- **Evidence:** PPW customer tracing covered all but one of 1,313 D planned buys due in 14 days to 2 years
  (2026-11-18). The Open PO port matched the view on all 5,518 PO lines (2026-11-19). Details and query files:
  `docs/supply-chain/03-ppw-planned-buys.md`, `docs/supply-chain/04-open-po-actions.md`.
- **Alternatives rejected:**
  - Read the DBSRV view instead of DB2: DBSRV is a replica on SQL Server 2005 (end of life) that lags MOVEX, and
    the view loses PO lines numbered 100 and above (`varchar(2)` overflow).
  - Keep the Crystal / Excel trackers and only link to them: leaves the retyping the goal is to remove.
  - Read customers from MSP's file for PPW: MSP stops at its 12-month range, while the long window needs 2 years.
- **Consequences:** a planned `PlannedBuys` configuration section; one more DB2 read per page load for each new
  row type; the service's DB2 account needs read access to `COMCDTA100.ZPOPEXTN` (to verify before deployment).
- **Reversibility:** Yes. Each row type is a separate reader and filter value; removing one leaves MSP lines intact.
- **Vault:** ADR-063.

## 2026-11-25: Workbench lists filter in the browser like Excel; one Category menu tagged per list

- **Date:** 25 November 2026
- **Context:** Hector asked for the Workbench lists to behave like the Excel sheets buyers use (filter and sort on
  every column heading), a search fitted to each list, and an evidence check of whether Category, Details and Planners
  Notes belong on every list.
- **Decision:**
  - Each list is loaded whole (`all=true` on rows, planned-buys and po-actions; role scope unchanged) and filtered,
    sorted, searched and paged in the browser. Cards stay a server question.
  - One Category menu; each entry is offered on the lists it applies to (`msp`, `ppw`, `po`), and a save is refused
    when the category is not offered on the row's list. Seeded with the MSP workbook menu, the PPW KPI codes and the
    OPO PPC reason codes; schema 2 upgrades an older store once.
  - Category and Details stay on every list. Planners Notes stays on every list as well (Hector), although no sheet
    gives evidence of its use.
  - Open PO rows carry the supplier name.
- **Evidence:** column profiles of the buyers' own copies (MSP WW41 and WW44, PPW 28 Sep, OPO WW40 L01): every PPW and
  OPO row has a reason code, and remarks are common. There is no planners column outside MSP, and Planners Notes is
  empty in both MSP samples. "Executed" is 1,381 of 2,407 OPO rows and was not on the MSP menu. Details:
  `docs/supply-chain/07-spreadsheet-lists-and-shared-columns.md`.
- **Alternatives rejected:**
  - Column filters on the server with a distinct-values API: more code in both repos, a round trip per click, and
    the MOVEX columns (ETA, OK/NG) still need every line read on the server.
  - One flat menu that managers extend: every dropdown would show about 35 reasons, most of them not for that list.
- **Consequences:** a manager opening MSP lines on L loads the largest answer (about 14,000 rows in the 12-month
  file). The store schema is now 2: a build before this one refuses to open an upgraded store.
- **Reversibility:** Partly. The server still accepts the old filter parameters, so the portal could go back to
  server paging. The schema 2 column stays; an older build would need it removed by hand.

## 2026-12-03: The Workbench names the MSP file its daily columns come from

- **Date:** 3 December 2026
- **Context:** Ruwani's team saw "Unconfirmed PO" next to a PO action that had already moved on. MSP's Buy status is
  `MITPLO.MOSTAT = 20` in the 05:30 file; the PO action is read live from MOVEX (`IBCODT`, `IBPUSL`, `MONNDT`), so a
  confirmation entered after 05:30 shows in one and not the other until the next morning.
- **Decision (change 1 of the vault reply `reviews/2026-12-02-email-to-ruwani-buy-status-...`):**
  - Rows and summary responses carry `mspFile` (file name and written time) from the last applied `SyncRun` of the
    division; null when none.
  - The portal states the file time under the MSP lines, and marks ◷ the columns and the cards that come from the file
    (No PO, Overdue to order, Gone from MSP).
  - "Buy status" is labelled "Last MSP Status" on screen and in the download. The API field keeps its name.
- **Alternatives rejected:**
  - Re-running the PHP MSP during the day: it recalculates everything for one line, runs in the CORP domain, and is
    built as a mailer.
- **Follow-up, planned and not built:**
  - Live corrections on top of the file: a PO raised since the file (status 15–74); a PO cancelled during the day.
    Status 99 is buyer-confirmed as cancelled on 2026-12-03, and UAT found a line linked to such a PO that could show OK.
  - Status-15 POs on screen as "Not yet sent".
  - Recorded in docs 01, 02 and 04. Built the same day; see the next entry.
- **Consequences:** buyers who filtered or pivoted on the download's "Status" column see it renamed.
- **Reversibility:** Yes. The response field is additive and the labels are text.

## 2026-12-03: The Workbench corrects the morning file for POs raised, cancelled or not yet sent

- **Date:** 3 December 2026
- **Context:** the follow-up of the previous entry. In UAT, MO 9122798 was linked by the morning file to a PO cancelled
  later that day; the line stayed out of No PO and could show OK from the cancelled line's old confirmed date. A PO a
  buyer raises during the day stays "No purchase order" until the next file. A released PO not yet sent (status 15) was
  in no list.
- **Decision:**
  - `SupplyChainRules:CancelledStatuses` (["99"]): a cancelled PO line has no ETA, is NG whatever its Category, and
    counts in No PO (Hector: the buyer's next step is the same, raise a PO). Overdue to order tests it with today plus
    the line's lead time in weekdays, as MSP does for a no-PO line.
  - A No PO line (or one whose PO is cancelled) shows the first PO raised for its item in the division since the file
    was written (`MPHEAD.IARGDT` + `IARGTM`), unless that PO line is on a stored line. The line then leaves No PO and
    Overdue to order. Matching by item is no looser than MSP's own matching (`dbmovex.php:1244`).
  - The open PO lines read (`PoActionQueries.Open`) takes status 15–74, with status 15 as `NOT_SENT` ahead of every rule
    of the report. The portal's supplier report download leaves those lines out, so it stays the report's 20–74.
  - The PO-raised check reuses that read (cached 60 s) rather than a new query. When it cannot be read, the responses say
    `newPosChecked: false` and the two cards are the file's view.
- **Alternatives rejected:**
  - A separate "Cancelled PO" card: the buyer's action is the same as for No PO (Hector).
  - Matching by MO's warehouse: the stored line has no warehouse, and MSP does not match by warehouse either.
  - A new DB2 query for POs raised today: the open PO lines read already joins `MPHEAD` and is cached for the division.
- **Consequences:** No PO and Overdue to order now change during the day, so they lose the ◷ daily mark. One PO raised
  for an item takes every No PO line of that item out of the card until the next file says which MO it covers. The
  summary now reads the open PO lines too (one cached read per division). The daily trend is still written straight
  after the morning sync.
- **Assumption:** the AS/400 entry time and the MSP file time are both Melbourne local time.
- **Reversibility:** Yes. Empty `CancelledStatuses` turns the first off; the rest is additive response fields.

## 2026-12-04: Feedback and bugs are raised and followed inside the Workbench

- **Date:** 4 December 2026
- **Context:** Hector (2026-11-30) asked for a form inside the module and a list with a status per item. Comments came
  by e-mail and chat. UAT, including testers on test accounts, needs one channel.
- **Decision:**
  - A `Feedback` table in the Workbench store (schema 3), behind `POST`, `GET` and `PATCH .../workbench/feedback`.
    Any role raises an item, and everyone sees every item. Only managers (IT through `pur-admin`) change the status
    (new, in-progress, fixed, wont-fix, answered) and answer.
  - The page attaches a small JSON context: the tab, the list, the division, up to 10 line keys, and the browser. It
    is shown to the person before sending, and capped at 2,000 characters by the server. Identity comes from the
    sign-in headers, never the form.
  - The SM-Portal audit records the kind, id and status of each write. It never records the text, the context or the
    answer.
  - "Report a problem with these lines" sits on the MSP lines bulk bar, not a per-row menu, because the grid has no
    row menu and the bulk bar already acts on ticked rows.
- **Alternatives rejected:**
  - E-mail to IT support: nothing tracks the status, and the reporter can't see the answer.
  - An external tracker (GitHub issues, Jira): business users have no accounts, and test accounts couldn't use it.
  - Keeping items private to the reporter: the team is small and duplicates are useful to see.
- **Consequences:**
  - The store goes to schema 3. An older build refuses the file, so rolling back past this release restores the
    pre-deploy copy (runbook 7f.1).
  - Free text from users is stored in the Workbench store, under the same backup and access as entries.
- **Reversibility:** Yes, by fixing forward. The table is additive. Removing the feature means hiding the button and
  tab; the stored items stay.
- **Amended the same day (Hector):**
  - **Constructive wording:** Issue, Improvement, Question; statuses Done and Not planned for `fixed` and `wont-fix`.
    The stored codes are unchanged.
  - **Build versions:** every item carries the page, portal and Reporting-Service versions. Health now reports
    `version` (`BuildVersion.cs`). See SM-Portal decision 008.

## 2026-12-04: Open PO actions are folded into MSP lines; a PO line's note follows it

- **Date:** 4 December 2026
- **Context:** Ruwani's feedback (2026-12-02) asked for two tabs. A PO line on an MSP line showed in two places, each
  with its own note. Hector decided on 2026-12-02 that the Open PO actions tab goes: actions show on MSP lines, and PO
  lines on no MSP line show in the MSP tab as "PO only" rows.
- **Decision:**
  - `GET rows` takes `includePoOnly`. It adds the open PO lines (status 15–74) whose PO line is on no open MSP line,
    after the MSP lines, keyed `PO|<po>.<line>.<sub>`, with `kind` `PoOnly`. They follow the role scope by the PO
    line's buyer, and the buyer, search and category filters. Cards, OK/NG and the Type filter stay about MSP lines.
  - The open PO lines are read once per request for both uses. When they can't be read, `poOnlyIncluded` is false
    and the MSP lines still come back.
  - **Note carry:** a `PO|` note is copied to an open MSP line naming that PO line, if the MSP line has no entry row.
    It runs at every sync, in the sync's transaction, and once at start. The copy keeps the author and time; the
    history records `Workbench (carried from PO|…)`. The `PO|` entry is kept.
  - MSP lines accept the Open PO category codes as well as the MSP ones, pending Q9.
  - `poAction` carries the supplier report's remaining columns, so the portal can build that download from the MSP tab.
- **Alternatives rejected:**
  - **Moving the `PO|` note** instead of copying it: the PO line can become PO-only again when MSP reallocates it,
    and the note would be lost.
  - **Overwriting an MSP line's own note,** or filling one cleared on purpose: someone's choice on the MSP line wins.
  - **A one-off migration script:** PO-only lines get linked to MOs by later files too, so the carry has to run at
    every sync anyway.
  - **Calling `po-actions` for the download:** it would ignore the MSP tab's filters, and its notes are the `PO|` ones,
    not the MSP lines' current ones.
- **Consequences:**
  - The MSP list with PO-only rows reads every line, as with an OK/NG filter. There is no fast stored-page path.
  - The coverage count planned first (the PO-only share) wasn't run: this session cannot reach MOVEX. It shows in
    UAT as the number of PO-only rows.
- **Reversibility:** Yes. The flag is opt-in, the response fields are additive, and the carried notes are ordinary
  entries with history.

## 2026-12-04: Each entry field keeps who last changed it

- **Date:** 4 December 2026
- **Context:** Ruwani's feedback (2026-12-02) asked for "last updated" per field. A line had one stamp for all three
  fields. The weekly colours planned next (slice 7d) need the same per-field date.
- **Decision:**
  - `LineEntry` gains who and when for each of Category, Details and Planners Notes (schema 4). A save stamps only the
    fields it changes, a clear included.
  - The upgrade fills the stamps once, from each field's latest `EntryChange` row, in the same transaction as the
    version change.
  - A note carried from a `PO|` key keeps its stamps.
- **Alternatives rejected:**
  - **Reading each field's latest `EntryChange` row on every load:** the MSP list reads about 10,000 entries at a time,
    and a carried note's history row names the Workbench, not the author.
  - **Stamping Category and Details only:** Planners Notes costs the same and keeps the three columns alike.
- **Consequences:** the store goes to schema 4, so rolling back past this release restores the pre-deploy copy
  (runbook 7g.1).
- **Reversibility:** Yes, by fixing forward. The columns are additive.
