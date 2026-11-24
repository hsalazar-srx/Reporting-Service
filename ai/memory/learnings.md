# Agent Learnings — Reporting-Service

Accumulated lessons from working in this project.
Read this file at the start of each session. Newest-first.

---

### [2026-08-18] IIS `startMode=OnDemand` means the exchange rate sync never starts
**Type:** pitfall | **Severity:** high
The RBA sync timer is created in `Program.cs` before `app.RunAsync()`, so it only exists while the
IIS worker is alive — and with the default `startMode=OnDemand` the worker only launches on the
first HTTP request. `idleTimeout=0` (prescribed in all three deployment docs) stops IIS *killing* a
running process but never *starts* one, so the sync ran only when someone happened to call the API.
Result: CCURRA had no rates for 2026-04-02 → 2026-08-17 (8 currencies × 93 dates). Detected via
gaps in Serilog rolling-file *filenames* — a health endpoint cannot report that its own process is
dead. Fix: `startMode=AlwaysRunning` + `preloadEnabled=true` + `idleTimeout=0`; verify with
`appcmd list wp` under zero traffic. Also raised `FallbackDays` 3 → 5 (AU public holidays create
4–5 day gaps in RBA data) and corrected an inverted rate-convention comment in four places — the
stored data was always right, only the docs were backwards.
See vault: vault/learnings/reporting/2026-08-18-iis-startmode-ondemand-means-scheduler-never-starts.md
- 2026-10-01 (f774b77) [pitfall] Dapper rejects object[] as positional ODBC params; three cost reports never ran. Bind on OdbcCommand; one real run before a report enters the catalog. Vault: learnings/reporting/2026-10-01-dapper-rejects-an-object-array-as-positional-odbc-parameters-so-three-cost-reports-never-ran.md
- 2026-10-06 (d9c0684, c7d7b34) [pitfall] Catalog not published and %APPL_PHYSICAL_PATH% unexpanded on SRXWEBAPP1 - both masked by hand edits on the server. Deploy from a clean clone to an empty folder. Vault: learnings/cross-project/2026-10-07-a-hand-edited-server-masked-three-broken-release-artifacts-until-a-clean-deploy.md
- 2026-11-03 (0e0e021) [pitfall] .NET configuration binding appends to a list property that already has items: default Divisions ["D"] + appsettings ["D"] became ["D","D"]. Leave bound lists empty, apply defaults where read, and test options by binding the section. Vault: learnings/reporting/2026-11-03-net-configuration-binding-appends-to-a-list-default-instead-of-replacing-it.md
- 2026-11-19 (docs only) [pitfall] MSP's Customer column is the account name when the MO has a customer order and the product's item-group text when it has none; Ref Order is filled only on MO header rows. Identify customers by customer number + item group, count at MO level. Vault: learnings/reporting/2026-11-19-msp-customer-column-holds-item-group-text-when-an-mo-has-no-customer-order.md
- 2026-11-19 (docs only) [quirk] DBSRV names columns after MOVEX column text; CSYCAL has two "Goods receiving day" columns and the replica's is CDDDAY, proven by position, type and equal totals, then a line-by-line port check (5,518/5,518). Vault: learnings/reporting/2026-11-19-dbsrv-names-columns-after-movex-column-text-so-two-columns-with-the-same-text-must-be-told-apart-by-position-and-totals.md
