# UAT Deployment Runbook — Reporting Service

| Field | Value |
|---|---|
| **Service** | Reporting Service (`Reporting.Api`) |
| **Server** | SRXWEBAPP1 |
| **IIS Site** | Default Web Site |
| **IIS Sub-Application** | `/reporting` |
| **Environment** | UAT (`ASPNETCORE_ENVIRONMENT=UAT`) |
| **Reviewing Agents** | developer-dotnet · validator-iis-deploy · developer-integration · architect-system-design |
| **Last Updated** | 2026-12-03 (Section 7e: live corrections to the MSP file, `CancelledStatuses`) |

---

> ⚠️ **SHARED SERVER WARNING**
>
> UAT and Production run on the **same server** (SRXWEBAPP1) at the **same IIS application path** (`/reporting`).
> The only difference between environments is `ASPNETCORE_ENVIRONMENT` in the deployed `web.config`.
> An incorrect value here will either expose Swagger to Production users or apply production rate limits to UAT.
> **Double-check Section 6.3 before starting the app pool.**

> **Deploy Order (Critical)**
>
> 1. Deploy Reporting Service **FIRST** → verify health check → proceed to step 2
> 2. Deploy SM-Portal **SECOND** → verify `/reports` route in SM-Portal
>
> SM-Portal's `ReportingController` proxies to this service. If Reporting Service is not healthy first, SM-Portal returns 502/503 during its own deployment window.
>
> The same order holds for the **Supply Chain Workbench**. SM-Portal's PPW Planned Buys and Open PO Actions views call
> `planned-buys` and `po-actions`, which exist only from this service's Workbench release (2026-11-25). A portal deployed
> ahead of it shows both views as failed (the calls answer 404). See Section 7d.

---

## Section 1: Prerequisites

Verify every item before starting. Fix any failures before proceeding.

| # | Item | How to Verify | Notes |
|---|---|---|---|
| 1 | .NET 8 **Hosting Bundle** installed (not just Runtime) | `dotnet --info` on SRXWEBAPP1 — look for `Microsoft.AspNetCore.App 8.*` | SDK is not needed on the server |
| 2 | ASP.NET Core Module v2 registered in IIS | `& "$env:windir\system32\inetsrv\appcmd.exe" list module /name:AspNetCoreModuleV2` — must return one result | Required for InProcess hosting |
| 3 | **IIS URL Rewrite Module 2.1** installed | `Get-WebGlobalModule -Name "RewriteModule"` — must return a result | Required for HTTP→HTTPS redirect in `web.config`. **SM-Portal lesson #7: install before deploying.** |
| 4 | App pool `ReportingAPI` exists | `& "$env:windir\system32\inetsrv\appcmd.exe" list apppool /name:ReportingAPI` | Must return exactly one result |
| 5 | App pool: No Managed Code, Integrated Pipeline | `& "$env:windir\system32\inetsrv\appcmd.exe" list apppool "ReportingAPI" /text:*` — check `managedRuntimeVersion=""` and `pipelineMode="Integrated"` | CLR version must be blank (not v4.0) |
| 6 | App pool idle timeout disabled | Same command — check `idleTimeout="00:00:00"` | Required for 23:00 UTC exchange rate sync timer. Default 20 min kills the running process. **Not sufficient on its own — see 6a/6b.** |
| 6a | App pool `startMode=AlwaysRunning` | Same command — check `startMode="AlwaysRunning"` | **Critical.** Default `OnDemand` means IIS only starts the worker on the first HTTP request, so the sync timer never exists until someone calls the API. Caused a 4-month silent outage (Apr–Aug 2026). Fix: `appcmd set apppool /apppool.name:"ReportingAPI" /startMode:AlwaysRunning` |
| 6b | Application preload enabled | `& "$env:windir\system32\inetsrv\appcmd.exe" list app "Default Web Site/reporting" /text:*` — check `preloadEnabled:true` | Warms the worker process on pool start. Fix: `appcmd set app "Default Web Site/reporting" /preloadEnabled:true` |
| 6c | Worker process running with no traffic | `& "$env:windir\system32\inetsrv\appcmd.exe" list wp` | **Decisive check.** `ReportingAPI` must be listed. App pool state `Started` only means "allowed to start" — it does not mean a process exists. |
| 7 | **Only one app pool** assigned to `/reporting` | `& "$env:windir\system32\inetsrv\appcmd.exe" list app "Default Web Site/reporting"` — must show `applicationPool:ReportingAPI` | **SM-Portal lesson #3:** two pools on the same app causes 500.35 errors. If this shows `DefaultAppPool`, fix it: `appcmd set app "Default Web Site/reporting" /applicationPool:"ReportingAPI"` |
| 8 | IIS sub-application `/reporting` exists and points to publish folder | IIS Manager → Default Web Site → reporting → Physical Path | Physical path must be the active publish folder |
| 9 | HTTPS binding on Default Web Site | IIS Manager → Default Web Site → Bindings → HTTPS 443 present with valid certificate | Required — WR-5 |
| 10 | Windows Authentication **disabled** on ReportingAPI | IIS Manager → /reporting → Authentication → Windows Authentication = Disabled | Reporting-Service uses API Key auth only. Enabling Windows Auth causes authentication middleware conflicts. |
| 11 | IBM i ODBC DSN `MOVEX_PROD` configured for app pool identity | On SRXWEBAPP1: ODBC Data Sources (32/64-bit) → System DSN tab → `MOVEX_PROD` present | App pool identity must have permission to use the DSN |
| 12 | Secrets file present | `Test-Path "C:\ProgramData\Scanfil\Reporting\secrets.json"` → must return `True` | If missing, run Section 5 before proceeding |
| 13 | NTFS ACLs correct on secrets file | `Get-Acl "C:\ProgramData\Scanfil\Reporting\secrets.json" \| Format-List` — expect `IIS AppPool\ReportingAPI: Read`, `Administrators: FullControl`, `SYSTEM: FullControl`, no other entries | Run Section 5 to fix if wrong |
| 14 | Outbound HTTPS to rba.gov.au:443 allowed | `Test-NetConnection rba.gov.au -Port 443` from SRXWEBAPP1 | Required for nightly exchange rate sync |
| 15 | `dotnet build` clean in Release | On developer machine: `dotnet build Reporting.Service.sln -c Release` → zero errors, zero warnings | Fix before deployment — do not deploy a dirty build |
| 16 | `dotnet test` all green | `dotnet test --collect:"XPlat Code Coverage"` → all tests pass, coverage ≥ 80% | Check `tests/Reporting.Tests/TestResults/` |

---

## Section 2: Pre-Deploy Validation

### 2.1 Governance Gates (UAT)

UAT has lighter governance gates than Production. The following gates are **NOT required for UAT**:

| Gate | Required for UAT? | Required for Production? |
|---|---|---|
| ADR-008: Architecture Team approval for DB2 CCURRA write | ❌ No | ✅ Yes — before first Production deploy |
| T21a: QuestPDF Community Edition IT/Legal review | ❌ No | ✅ Yes — before first Production deploy |
| WR-1: Audit logging Architecture Team approval | ❌ No | ✅ Yes |
| ADR-006: Azure Key Vault IT confirmation | ❌ No | ✅ Yes |

The following gates **ARE required for UAT**:

```
[ ] WR-3: README.md present with all mandatory sections
[ ] WR-5: HTTPS binding configured (verified in Prerequisites #9)
[ ] WR-6: All runbooks in docs/runbooks/ — not docs/ directly
[ ] ADR-009: NTFS-protected secrets.json in use (verified in Prerequisites #12–#13)
```

### 2.2 Route Audit

Controller routes must NOT include the IIS sub-application prefix `/reporting`.

```powershell
# Run from project root — must return zero matches
Select-String -Path "src\Reporting.Api\Controllers\*.cs" -Pattern '\[Route\("reporting/'
# Expected output: (no output — zero matches)
```

**Why:** IIS strips the `/reporting` prefix before forwarding requests to ASP.NET Core. If controllers include `reporting/` in routes, all API calls return 404. This burned 8 hours on SM-Portal Issue #7.

### 2.3 Security Check

```powershell
# Verify secrets.json does not contain placeholder values on SRXWEBAPP1
$secrets = Get-Content "C:\ProgramData\Scanfil\Reporting\secrets.json" | ConvertFrom-Json
if ($secrets.ApiKeys.Primary -match "^(your-|placeholder|changeme|TODO)") {
    Write-Error "secrets.json contains placeholder API key — run Setup-ServerSecrets.ps1"
}
```

### 2.4 Build Verification

```powershell
# On developer machine — from project root
dotnet build Reporting.Service.sln -c Release
dotnet test --collect:"XPlat Code Coverage"
```

Both must succeed before proceeding to Section 4.

---

## Section 3: Understanding the UAT Environment

When `ASPNETCORE_ENVIRONMENT=UAT` is active, `appsettings.UAT.json` is merged on top of `appsettings.json`:

| Setting | Production (`appsettings.json`) | UAT override (`appsettings.UAT.json`) |
|---|---|---|
| `Swagger:EnableUI` | `false` | `true` — Swagger UI accessible at `/reporting/swagger` |
| `Serilog:MinimumLevel:Default` | `Information` | `Debug` — verbose logging |
| `RateLimiting:PermitLimit` | `60` req/min | `120` req/min |
| `ExchangeRateSync:SkipWeekends` | `true` | `false` — sync runs on weekends in UAT |
| `DataSources:Db2:DefaultCompany` | `100` (MVXCDTA) | `100` — **no override**: UAT reports read live production data (decision 2026-10-07, report users need live data). Company 300 stays selectable per report via `companyCode`. |
| Log file retention | 30 days | 7 days |

> **`appsettings.UAT.json` is git-ignored** (`.gitignore`: `**/appsettings.*.json`) — it exists only on
> the publishing machine. If you publish from a fresh clone, recreate it with every override above.
> Do NOT set `DefaultCompany: "300"` in UAT — report users need live company 100 data. All report
> access is read-only. `CompanySchemas` (in `appsettings.json`) must still map both `100` and `300`.

**Diagnostic tip:** If Swagger is not accessible after deployment, the environment variable is still `Production`. If Swagger IS accessible on a supposed Production deployment, the environment variable was not updated from UAT — fix immediately.

---

## Section 4: Build and Publish

**Publish with the release script.** The number is stamped at build time, so it cannot be changed after the deploy.
The script:
- asks for a release number when the build needs one, and refuses uncommitted work;
- publishes to `publish/`;
- checks the stamp;
- tags the commit locally.

See [release-versioning.md](release-versioning.md).

```powershell
# From project root on developer machine
.\scripts\Release.ps1 publish
# By hand, if the script can't run (set the number first, from a clean tree):
# dotnet publish src/Reporting.Api -c Release -o publish/
```

**Verify the publish output contains:**

```
publish/
├── Reporting.Api.dll          ← main assembly
├── Reporting.Api.exe          ← self-contained executable
├── web.config                 ← MUST be edited in Section 6.3 before deploy
├── appsettings.json
├── appsettings.UAT.json       ← must be present — activates UAT overrides
├── config/
│   └── report-catalog.json   ← must be present — loaded at startup
└── logs/                      ← created at runtime; may not exist yet
```

> `config/report-catalog.json` is linked into the project from the repo root and always published.
> `appsettings.UAT.json` is git-ignored, so a GitHub ZIP or fresh clone does NOT contain it — it is
> only published if it exists on the publishing machine. If it is missing, keep the copy already in
> the IIS folder (or recreate it from Section 3). Do NOT deploy UAT without it.
>
> Publish to `publish/`, never straight into the IIS folder with `-o`: that overwrites the server's
> edited `web.config` and can silently keep stale files the server has newer copies of.

---

## Section 5: Secrets Setup

**Skip this section if** `secrets.json` already exists and has correct values (Prerequisites #12–#13 passed).

Run this section if: first-time deployment, secrets rotation needed, or ACLs were found incorrect.

### 5.1 Generate API Keys

Run on the developer machine (not the server):

```powershell
.\scripts\generate-api-key-simple.ps1
# Copy the generated key values — you will enter them in Step 5.2
```

### 5.2 Create or Update Secrets File on SRXWEBAPP1

```powershell
# Run as Administrator on SRXWEBAPP1 — from the project root or publish folder
.\scripts\Setup-ServerSecrets.ps1
```

The script will:
1. Create `C:\ProgramData\Scanfil\Reporting\` if it does not exist
2. Prompt for `ApiKeys:Primary`, `ApiKeys:Admin`, and `DataSources:Db2:ConnectionString`
3. Write the JSON secrets file
4. Apply NTFS ACLs: `IIS AppPool\ReportingAPI` (Read), `Administrators` (FullControl), `SYSTEM` (FullControl) — all other accounts denied

The secrets file structure it creates:

```json
{
  "ApiKeys": {
    "Primary": "<generated-key>",
    "Admin": "<generated-admin-key>"
  },
  "DataSources": {
    "Db2": {
      "ConnectionString": "<odbc-connection-string>"
    }
  }
}
```

> **Note:** The SQL Server connection string is NOT in the secrets file — it is in `appsettings.json`
> under `DataSources:SqlServer:ConnectionString` with the server address `150.3.20.116`. Only the
> DB2 connection string contains credentials.

### 5.3 Verify ACLs After Setup

```powershell
Get-Acl "C:\ProgramData\Scanfil\Reporting\secrets.json" | Format-List

# Expected output — only these three entries:
# IIS AppPool\ReportingAPI  Allow  Read, ReadAndExecute, Synchronize
# BUILTIN\Administrators        Allow  FullControl
# NT AUTHORITY\SYSTEM           Allow  FullControl
```

If any other account appears (e.g., `Everyone`, `NETWORK SERVICE`, `Domain Users`), re-run the setup script.

---

## Section 6: Deploy to IIS

### 6.1 Confirm and Stop the App Pool

**First, confirm which pool is assigned to the application.** Do not skip this — stopping the wrong pool leaves the DLL locked.

```powershell
# Confirm the correct pool name
& "$env:windir\system32\inetsrv\appcmd.exe" list app "Default Web Site/reporting"
# Expected: APP "Default Web Site/reporting" (applicationPool:ReportingAPI)
# If it shows DefaultAppPool — fix the assignment first (see Prerequisites #7)

# Now stop it
& "$env:windir\system32\inetsrv\appcmd.exe" stop apppool /apppool.name:"ReportingAPI"
```

> ⚠️ **DLL File Lock:** .NET InProcess hosting holds a file lock on `Reporting.Api.dll` while running.
> Copying files while the app pool is running causes `Access Denied` errors.
> **Always stop the pool before copying.** SM-Portal wasted time on this exact issue (Lesson #3).

### 6.2 Backup and Copy Publish Output

```powershell
# Name the backup folder with a timestamp for easy rollback identification
$timestamp = Get-Date -Format "yyyyMMdd_HHmm"
$iisPath = "C:\inetpub\wwwroot\Reporting-Api"       # ← adjust to actual IIS physical path
$backupPath = "C:\Deployments\Reporting\ReportingService_$timestamp"

# Backup current deployment (keep for 1 week minimum)
if (Test-Path $iisPath) {
    Copy-Item -Path $iisPath -Destination $backupPath -Recurse
    Write-Host "Backup created at: $backupPath"
}

# Copy the Workbench data file too. It lives outside the IIS folder (E:\data, Section 7c), so the folder backup
# above does not include it. A new build may upgrade it on start (Section 7d.1), and an older build then refuses
# to open it; this copy is what a rollback restores. The pool is stopped (6.1), so the file is closed.
$dbPath = "E:\data\supplychain.db"                    # ← WorkbenchSync:DatabasePath
if (Test-Path $dbPath) {
    Copy-Item -Path "$dbPath*" -Destination $backupPath   # the .db, and any -wal / -shm beside it
    Write-Host "Workbench data file copied to: $backupPath"
}

# Copy new publish output
Copy-Item -Path "publish\*" -Destination $iisPath -Recurse -Force
Write-Host "Deployment files copied to: $iisPath"
```

### 6.3 Edit web.config for UAT

> ⚠️ **This is the critical UAT-specific step.** The `web.config` committed to source control has
> `ASPNETCORE_ENVIRONMENT=Production`. For UAT, you must manually edit the deployed copy on the server.

Open `web.config` in the IIS physical path and verify it contains:

```xml
<environmentVariables>
  <!-- FOR UAT: value="UAT"  |  FOR PRODUCTION: value="Production" -->
  <environmentVariable name="ASPNETCORE_ENVIRONMENT" value="UAT" />

  <!-- ALWAYS PRESENT — do NOT remove. Without this, app cannot find config/report-catalog.json -->
  <!-- (ContentRoot defaults to C:\Windows\System32 under IIS — SM-Portal Issue #1) -->
  <!-- Hardcoded: %APPL_PHYSICAL_PATH% is NOT expanded by the ANCM version on SRXWEBAPP1 -->
  <environmentVariable name="ASPNETCORE_CONTENTROOT" value="C:\inetpub\wwwroot\Reporting-Api" />

  <!-- Path to protected secrets file. File is outside deployment folder — survives redeployments. -->
  <environmentVariable name="REPORTING_SECRETS_PATH"
                       value="C:\ProgramData\Scanfil\Reporting\secrets.json" />
</environmentVariables>
```

**Critical rules for `web.config`:**

| Rule | Reason |
|---|---|
| Do NOT set `ASPNETCORE_URLS` | Under InProcess hosting, IIS controls port binding. Setting this causes Kestrel to try binding independently → `SocketException: address already in use` (SM-Portal Issue #4) |
| Do NOT remove `ASPNETCORE_CONTENTROOT` | Without it, ContentRootPath resolves to `C:\Windows\System32` → `FileNotFoundException` on `config/report-catalog.json` (SM-Portal Issue #1) |
| Do NOT use `%APPL_PHYSICAL_PATH%` for `ASPNETCORE_CONTENTROOT` | The ANCM version on SRXWEBAPP1 passes it through unexpanded → `DirectoryNotFoundException: ...\Reporting-Api\%APPL_PHYSICAL_PATH%\` and the app exits at startup (500, empty body) |
| Keep `stdoutLogEnabled="false"` | Enabling this writes unbounded log files to `logs\stdout*.log`. Enable only temporarily for startup debugging, always revert. |
| Do NOT add `<remove name="aspNetCore" />` | Reporting-Service's `web.config` does not use the `<remove>` handler pattern. If you see duplicate handler errors in the Windows Event Log, add `<remove name="aspNetCore" />` immediately before the `<add>` handler — but only then. |

### 6.4 Verify App Pool Configuration

```powershell
& "$env:windir\system32\inetsrv\appcmd.exe" list apppool "ReportingAPI" /text:*
```

Confirm all three:
- `managedRuntimeVersion:` → must be **empty** (No Managed Code). If it shows `v4.0`, fix: `appcmd set apppool /apppool.name:"ReportingAPI" /managedRuntimeVersion:""`
- `idleTimeout:` → must be **`00:00:00`** (disabled). If it shows `00:20:00`, fix: `appcmd set apppool /apppool.name:"ReportingAPI" /processModel.idleTimeout:00:00:00`
- `pipelineMode:` → must be **`Integrated`**

### 6.5 Start the App Pool

```powershell
& "$env:windir\system32\inetsrv\appcmd.exe" start apppool /apppool.name:"ReportingAPI"

# Allow ~5 seconds for the app to initialise, then proceed to Section 7
Start-Sleep -Seconds 5
```

---

## Section 7: Post-Deploy Verification (Smoke Tests)

Run in order. Diagnose failures using the table at the end of this section before proceeding.

Replace `<primary-key>` with the `ApiKeys:Primary` value from `secrets.json`.

**Step 1 — Health check** (no API key required)

```powershell
curl -s https://srxwebapp1/reporting/api/v1/health
# Expected: {"status":"Healthy", ...}
```

**Step 2 — Data sources** (confirms DB2 and SQL Server reachable)

```powershell
curl -s -H "X-API-Key: <primary-key>" https://srxwebapp1/reporting/api/v1/health/data-sources
# Expected: both "IBM i DB2" and "SQL Server DW" show status "Healthy"
```

**Step 3 — Swagger UI** (confirms UAT environment is active)

```
Browse to: https://srxwebapp1/reporting/swagger
Expected: Swagger UI loads with full API documentation.
If Swagger returns 404 or 401: web.config still has ASPNETCORE_ENVIRONMENT=Production.
Stop pool → fix web.config → start pool → retry.
```

**Step 4 — Report catalog**

```powershell
curl -s -H "X-API-Key: <primary-key>" "https://srxwebapp1/reporting/api/v1/reports?domain=CostManagement"
# Expected: JSON array with exactly 3 report definitions
```

**Step 5 — Rate limit verification**

UAT rate limit is **120 req/min** for everything except the Supply Chain Workbench. If the 429 fires at ~61 requests, Production config is active (Swagger may have loaded but SkipWeekends and rate limit config are wrong).

(The Workbench is counted separately, per signed-in person: `RateLimiting:WorkbenchPermitLimit`, default 300 a minute each. It is not part of this test; see Section 7c.)

```powershell
$hitAt = $null
1..125 | ForEach-Object {
    $r = Invoke-WebRequest -Uri "https://srxwebapp1/reporting/api/v1/reports" `
         -Headers @{"X-API-Key"="<primary-key>"} -UseBasicParsing -ErrorAction SilentlyContinue
    if ($r.StatusCode -eq 429 -and -not $hitAt) { $hitAt = $_; Write-Host "429 at request $_ (expected ~121)" }
}
if (-not $hitAt) { Write-Host "No 429 received in 125 requests — rate limit may be misconfigured" }
```

**Step 6 — Notify SM-Portal team**

Once all 5 smoke tests pass: notify the SM-Portal team that Reporting Service is healthy and they may proceed with their deployment.

**Step 7 — SM-Portal verification (after SM-Portal deploys)**

Verify the `/reports` route in SM-Portal loads report data proxied from this service.

---

### Smoke Test Failure Diagnostics

| HTTP Status | Meaning | First action |
|---|---|---|
| **502 Bad Gateway** | App pool not running, or app crashed at startup | Check Windows Event Log → Application → Source: "IIS ANCM Web Server". Do NOT chase API key issues — 502 means the app never started. |
| **404 on /api/v1/health** | `ASPNETCORE_CONTENTROOT` wrong, or app not routing correctly | Check Windows Event Log. Enable `stdoutLogEnabled="true"` temporarily, restart pool, check `logs\stdout*.log`, then revert. |
| **401 on /api/v1/reports** | API key rejected | Verify `X-API-Key` header value matches `ApiKeys:Primary` in `secrets.json`. 401 ≠ 502. If you're getting 502, see row above. |
| **503 Degraded** | App is up but data source unhealthy | Run `/api/v1/health/data-sources` to identify which source is failing. Check IBM i ODBC DSN and SQL Server 150.3.20.116 connectivity. |
| **429 firing at ~61** | Production rate limit active (60/min) | `ASPNETCORE_ENVIRONMENT` is `Production`, not `UAT`. Fix `web.config`. |
| **Swagger 404** | `ASPNETCORE_ENVIRONMENT=Production` | Fix `web.config` → set to `UAT` → restart pool. |
| **503 on `/supplychain/workbench/...` while `/reports` is 200** | `WORKBENCH_NOT_CONFIGURED`: the Workbench database path is not set. Not a health problem. | Section 7c. |

---

## Section 7b: Register the Exchange Rate Sync Scheduled Task

**Required on every server. Skipping this has already caused one silent four-month outage.**

The RBA exchange rate sync runs on an in-process timer at 23:00 UTC. That timer only ticks while
the IIS worker process is alive — and this service receives no traffic of its own overnight. If
the worker is stopped (app pool set to `OnDemand`, a deployment, a manual stop), the timer stops
with it and **nothing restarts it**. Rates then silently stop updating: the API keeps answering
queries, it just serves increasingly stale data.

That is exactly what happened in 2026 — a misconfigured app pool left the sync dead for four
months with no error anywhere.

The scheduled task is the backstop. It POSTs to `/api/v1/exchange-rates/sync`, and because the
inbound HTTP request itself starts the worker, it does not depend on IIS keeping anything alive.
It survives an app-pool configuration regression, which the in-process timer cannot.

```powershell
# On the server, elevated
cd C:\Projects\Reporting-Service\scripts

# Scripts extracted from a downloaded zip carry a mark-of-the-web and are blocked.
# Clear it BEFORE running, or the next command fails with "is not digitally signed".
Get-ChildItem .\*.ps1 | Unblock-File

.\Register-ExchangeRateSyncTask.ps1 -ApiKey '<ApiKeys:Primary>'
```

> **"cannot be loaded ... is not digitally signed"** — the server's execution policy is
> `RemoteSigned` or `AllSigned` and the file is marked as downloaded. `Unblock-File` is the correct
> fix; do not weaken the machine policy. Under `AllSigned`, unblocking is not enough — bypass for
> that single process only:
> ```powershell
> Get-ExecutionPolicy -List     # check what you are dealing with
> powershell.exe -ExecutionPolicy Bypass -NoProfile -File ".\Register-ExchangeRateSyncTask.ps1" -ApiKey '<key>'
> ```
> The **registered task is unaffected** either way — it already runs with
> `-ExecutionPolicy Bypass` in its action. This only blocks the one-time registration.

> **The API key goes into your shell history.** After registering, clear it and consider the key
> compromised if the session was shared or recorded:
> ```powershell
> Clear-History
> Remove-Item (Get-PSReadlineOption).HistorySavePath -ErrorAction SilentlyContinue
> ```
> The script deliberately stores the key as a machine environment variable rather than in the task
> definition, so it does not appear in `schtasks /query /xml`.

Verify:

```powershell
Get-ScheduledTask     -TaskName "ReportingService-ExchangeRateSync" | Select-Object TaskName, State
Get-ScheduledTaskInfo -TaskName "ReportingService-ExchangeRateSync" |
    Select-Object LastRunTime, LastTaskResult, NextRunTime
```

- `State` = `Ready`
- `LastTaskResult` = `0` (success). Non-zero means the sync endpoint returned an error — the
  endpoint deliberately returns **503** when sync is disabled or failed, so the task's result code
  surfaces it rather than reporting a false success.

Force a run to confirm end to end:

```powershell
Start-ScheduledTask -TaskName "ReportingService-ExchangeRateSync"
Start-Sleep -Seconds 20
Get-ScheduledTaskInfo -TaskName "ReportingService-ExchangeRateSync" |
    Select-Object LastRunTime, LastTaskResult
```

A weekend run reports `Skipped` and is still a success — `SkipWeekends` means there is genuinely
no RBA rate to fetch.

> **Why both a timer and a task?** They fail differently. The timer is precise but dies with the
> worker; the task is external but coarser. The sync is idempotent — `Db2ExchangeRateWriter` skips
> dates already present — so in the normal case the 23:30 task call is a no-op confirming the
> 23:00 timer already ran.

### Backfilling rates missed during an outage

**The sync endpoint cannot backfill.** `RbaApiClient.FetchLatestRateAsync` returns only the most
recent rate, so `POST /api/v1/exchange-rates/sync` inserts *one date per currency* no matter how
many are missing. Calling it repeatedly does not walk backwards through a gap.

Use the generator in `tools/` to produce INSERT statements from RBA's published history:

```powershell
cd C:\Projects\Reporting-Service\tools
python generate-historical-rates-sql.py --csv --from-year 2026 --output rates-2026.sql
```

`--csv` with no filename downloads live from RBA. Granularity is per-year, so trim the output to
the missing dates before running it — the whole-year file is safe (every statement carries a
`NOT EXISTS` guard) but is hard to review and mostly redundant.

Existing backfill files, each continuing where the previous ends:

| File | Period | Cause |
|---|---|---|
| `ccurra-backfill-gap-2026-04-02-to-2026-08-17.sql` | Apr 2 – Aug 17 2026 | App pool `startMode=OnDemand`; worker never started |
| `ccurra-backfill-gap-2026-08-18-to-2026-09-17.sql` | Aug 18 – Sep 17 2026 | Fix not yet deployed; timer still not running |

**Every statement is idempotent** — a `NOT EXISTS` guard on the primary key
`(CUCONO,CUDIVI,CUCUCD,CUCRTP,CUCUTD)`. Re-running inserts nothing, and dates the sync has already
written are skipped. Check what is genuinely missing before running:

```sql
SELECT COUNT(*) FROM mvxcdta.CCURRA
 WHERE CUCONO=100 AND CUDIVI='D' AND CUCRTP='99'
   AND CUCUTD BETWEEN 20260818 AND 20260917;
-- Each file's header states the expected total; the difference is what will be inserted.
```

Verify afterwards with the per-currency query in the file header — expect the same row count for
every currency, with weekends and AU public holidays legitimately absent (RBA does not publish on
those days; `FallbackDays=5` covers them at query time).

### Detecting a stalled sync

Neither mechanism alerts if both fail. Check rate freshness directly:

```powershell
$r = curl -s -H "X-API-Key: <primary-key>" `
    "https://srxwebapp1/reporting/api/v1/exchange-rates/USD/$(Get-Date -Format 'yyyy-MM-dd')" |
    ConvertFrom-Json
$r | Select-Object currency, requestedDate, effectiveDate, rate, usedFallback, lastSyncUtc
```

`lastSyncUtc` older than ~48 hours on a weekday means the sync has stalled — check the worker
process first (`Get-Process w3wp`), then the scheduled task's `LastTaskResult`.

> **Related:** MyInvois-Service hit the same class of failure on the same server in September 2026
> — an in-process `BackgroundService` scheduler that stopped and could not restart because IIS
> Application Initialization was not installed, so `AlwaysRunning` was silently ignored. Any
> service on this box that does work on a timer rather than in response to requests needs an
> external trigger. See `MyInvois-Service/docs/TROUBLESHOOTING.md`.

---

## Section 7c: Supply Chain Workbench (data file, MSP share, first sync)

**Required before SM-Portal's Supply Chain page can show anything.** Deploying the code is not enough: the
Workbench is off until the settings below exist. Without them every Workbench call answers
**503 `WORKBENCH_NOT_CONFIGURED`** ("The Workbench database is not configured on this server"), while `/reports`
keeps working, because reports need none of this. SM-Portal shows that message in the red "Could not load the
lines" banner on the Workbench tab.

What the Workbench needs, and where each piece goes:

| Piece | What it is | Where it is set |
|---|---|---|
| **Data file** | One SQLite file, the only thing this service writes. Holds the MSP lines, buyers' entries, the Category menu and the daily figures behind the Dashboard trend. | `WorkbenchSync:DatabasePath` in the environment's appsettings file |
| **Sync settings** | Turn the daily sync on; where MSP writes its files; which division and company. | `WorkbenchSync:Enabled`, `OutputFolder`, `Divisions`, `Company` in the same appsettings file |
| **Share account** | The account the service connects to the MSP Output share as. SRXAPP03 is in the untrusted CORP domain, so the app pool's own identity cannot read it. | `WorkbenchSync:ShareUser` and `SharePassword` in the **secrets file** (never in appsettings) |

### 7c.1 Create the data folder

The file goes on a backed-up path (`E:\data\` was confirmed as backed up on 2026-11-04). The app pool identity
needs **Modify** on the folder, not just on the file: SQLite creates `-wal` and `-shm` files beside it.

```powershell
# On SRXWEBAPP1, elevated
New-Item -ItemType Directory -Force E:\data | Out-Null
icacls E:\data /grant "IIS AppPool\ReportingAPI:(OI)(CI)M"
```

The file itself (`E:\data\supplychain.db`) is created by the first sync. Do not create it by hand.

### 7c.2 Add the share account to the secrets file

`Setup-ServerSecrets.ps1` asks for two optional values at the end: `WorkbenchSync:ShareUser`
(`SRXAPP03\svc-msp-read`) and `WorkbenchSync:SharePassword`. Pressing **Enter keeps every value that is already
set**, so re-running it to add these two does not disturb the API keys or the DB2 connection string.

```powershell
# Run in an elevated PowerShell (Windows PowerShell 5.1 is fine)
cd C:\Projects\Reporting-Service\scripts
.\Setup-ServerSecrets.ps1
```

> ⚠️ If you see `[WARN] Could not parse existing file - will overwrite`, stop (Ctrl+C): continuing means
> re-entering every key. The secrets file now lives at `C:\ProgramData\Scanfil\Reporting\secrets.json`
> (same parent folder as SM-Portal); a file left at the old `C:\ProgramData\SRX\Reporting\` path is not read.
>
> Keep server scripts ASCII-only (or save them as UTF-8 **with BOM**). Windows PowerShell 5.1 reads a BOM-less
> UTF-8 file as Windows-1252, so an em dash inside a string becomes `â€”` and breaks the parse.

The account `SRXAPP03\svc-msp-read` must exist with **read** on `\\SRXAPP03\MSPOutput$`. That is arranged with
whoever runs SRXAPP03, not by this service. Check it before blaming the config (see 7c.5).

### 7c.3 Add the section to the environment's appsettings file

Put it in a file the pool actually loads, in the **deployed** folder (`C:\inetpub\wwwroot\Reporting-Api`):

- `appsettings.json` is loaded in every environment. This is the safe choice, and the one that worked on UAT on
  2026-11-16 (the pool was running as `Production`, so `appsettings.UAT.json` was never read).
- `appsettings.UAT.json` is read **only** when `ASPNETCORE_ENVIRONMENT=UAT` in the deployed `web.config`, which
  every deploy resets to `Production` (Section 6.3). The repository has no Production file.

**How to tell which environment the pool runs as:** a UAT pool logs Debug and Microsoft Information lines
("Request starting …"); a Production one logs only warnings and above from Microsoft. A block put in a file the pool
does not load produces exactly this symptom: the startup line shows `Enabled` but `from ` with an empty folder, and
every Workbench call answers 503.

A redeploy that copies the publish output over the folder replaces these files. Keep the `WorkbenchSync` block
somewhere you can re-apply it, and re-check it after each deploy.

```json
"WorkbenchSync": {
  "Enabled": true,
  "OutputFolder": "\\\\SRXAPP03\\MSPOutput$",
  "DatabasePath": "E:\\data\\supplychain.db",
  "Divisions": [ "D" ],
  "Company": "100"
}
```

- `ShareUser` and `SharePassword` are **not** here: they come from the secrets file. `appsettings.json` ships a
  `{{FROM_SECRETS_FILE}}` placeholder for the password.
- `Divisions`: `D` is Melbourne. `L` (Johor Bahru) follows once the module is proven.
- Leave `WindowStart`, `WindowEnd`, `CheckIntervalMinutes`, `MinFileAgeMinutes` and `MinRowRatio` at their
  defaults unless there is a reason. MSP's run starts at 05:30 and its files land about 05:50–05:57; the timer
  checks every 15 minutes between 05:45 and 09:30 Melbourne time.
- **`DatabasePath` alone** is enough to stop the 503: the Workbench then loads but is empty. The sync needs
  `Enabled` and the share settings as well.

Restart the app pool after changing any of this (settings are read at startup).

### 7c.4 Check it started, then run the first sync

**Startup log.** After the restart, `logs\reporting-service-YYYYMMDD.log` must contain:

```
[WorkbenchSync] Enabled: divisions D, every 15 min between 05:45 and 09:30, from \\SRXAPP03\MSPOutput$
```

`[WorkbenchSync] Disabled via configuration (WorkbenchSync:Enabled=false)` means the settings were not picked up
(wrong file for the environment, or the pool was not restarted).

**First sync.** Do not wait for tomorrow's window. Run it now (an API key is required; replace `<primary-key>`):

```powershell
Invoke-RestMethod -Method Post -Headers @{ "X-API-Key" = "<primary-key>" } `
    https://srxwebapp1/reporting/api/v1/supplychain/workbench/sync | ConvertTo-Json -Depth 5
# Expected: state "Completed"; results[0].result "Applied"; rowsRead in the thousands; linesNew above zero on a first run
```

A file already applied is skipped (`"Skipped"`, "Already applied."), so running it again is harmless.
`GET` on the same URL shows the last result without running one.

**Read the lines back** (the Workbench identifies the caller by two headers that SM-Portal sets from the sign-in;
here they are set by hand):

```powershell
Invoke-RestMethod -Headers @{ "X-API-Key" = "<primary-key>"; "X-SC-User" = 'SRXGLOBAL\<your-account>'; "X-SC-Role" = "manager" } `
    "https://srxwebapp1/reporting/api/v1/supplychain/workbench/rows?division=D&pageSize=5"
# Expected: total in the thousands; rows with moOrder, item, buyer, buyStatus; liveAvailable true
```

Then open SM-Portal → Supply Chain: the Workbench lists lines, and the Dashboard shows the cards and the backlog per
buyer. The **trend** starts with the single day just synced and builds up one point per working day. The sync also
writes that day's figures, so it is correct from the first morning.

### 7c.5 If something is wrong

| What you see | Meaning | First action |
|---|---|---|
| `503 WORKBENCH_NOT_CONFIGURED` on any Workbench call | `WorkbenchSync:DatabasePath` is empty. | 7c.3. Check the setting is in the file for this environment, then restart the pool. |
| `POST …/sync` answers 503, `state` "Disabled" | `WorkbenchSync:Enabled` is false. | 7c.3, then restart the pool. |
| Sync `state` "Failed", message about the path, the network or access denied | The service could not read `\\SRXAPP03\MSPOutput$`. | From SRXWEBAPP1 check the share is reachable and that `ShareUser`/`SharePassword` in `secrets.json` are right and the account can read it. |
| Sync result "Failed", message starts "Refused: N rows against M" | The file has under half the rows of the last applied one (a broken MSP run). The refusal is deliberate. | Look at the file on SRXAPP03. Fix MSP's run; the next check applies the good file. |
| Sync result "Skipped", "No daily MSP file found" | No `MSP…D100.xlsx` daily file in the folder yet, or it was written under 5 minutes ago. | Check the time (MSP's files land about 05:50) and that `Divisions` and `Company` match the file names. |
| Workbench loads but is empty | Configured, but no sync has applied a file. | 7c.4, first sync. |
| PO status, ETA and OK/NG show `?`, or the NG card is a dash | MOVEX could not be read for the live fields. | `/api/v1/health/data-sources`; check the IBM i DSN (Prerequisites #11). The lines themselves are unaffected. |
| 403 or "No access to the Workbench" in SM-Portal | The person is in none of the Supply Chain AD groups (`pur-buyer`, `pur-manager`, `pur-admin`). | A group question for SM-Portal's side; see its `config/rbac-config.json`. |
| 429 on a big Excel download or bulk edit | The person used up their request budget for the minute. | Workbench requests are counted **per signed-in person** (300 a minute each); SM-Portal waits and retries by itself. See TROUBLESHOOTING.md. |
| Log: `Workbench database … is schema version 2; this build knows only up to 1` | The data file was upgraded by a newer build, and an older build is now running (a rollback, or the wrong publish output). | Deploy the current build, or restore the data file copied in 6.2 (Section 8). |
| PPW Planned Buys or Open PO Actions fail in SM-Portal; the other Workbench views work | This service predates the Workbench release of 2026-11-25 (`planned-buys` / `po-actions` answer 404). | Section 7d. |

> **No scheduled-task backstop exists for the Workbench sync yet.** Unlike the exchange rate sync (Section 7b),
> the Workbench sync relies on its in-process timer, which only ticks while the worker process is alive. The
> prerequisites 6a–6c (`AlwaysRunning`, preload, worker listed with no traffic) therefore matter just as much
> here. `POST …/workbench/sync` is built for a scheduled task to call it, but no registration script has been
> written. A day on which the service is down all morning has no figures for the trend.

### 7c.6 Fill the trend's history (once, after the first sync)

The Dashboard trend has one point per day the sync has run, so a new install starts with a single point. The
**backfill** rebuilds the days before that from the daily MSP files already in `\\SRXAPP03\MSPOutput$`, so the trend is
useful straight away. It needs the same settings as the sync (`DatabasePath` and `OutputFolder`); without both,
`POST …/backfill` answers 503 `WORKBENCH_NOT_CONFIGURED`.

**What it fills, and what it leaves empty.** Open lines, No PO, Overdue to order and Awaiting confirmation, from
the file's own columns, with the same card definitions as the live cards (checked against the live summary on the
real 9,164- and 10,938-line D100 files: identical figures). **NG** and **Not updated** stay gaps, never zeros: NG
needs the PO's confirmed date from MOVEX and Not updated needs when each line's entry last changed, and a past
file holds neither. The trend chart shows them as gaps for those days.

**The MSP range changed in Nov 2026, so history is not comparable across it.** A daily MSP file holds the MOs
whose start date falls within its range, and the range is a setting: `ToDateMonths` in the mailer's
`MailerConfig\MSPMelb.conf` on SRXAPP03 (`MSPMailer.php:75-83`). It was **+6** months until early Nov 2026 and is
**+12** now (live file read 2026-11-18: `+12`, last edited 2026-11-10; the first 12-month file is 4 Nov 19:43, the
first scheduled one 6 Nov 06:01). The same backlog therefore reads about 6,400 lines under 6 months and about 9,500
under 12, a jump that is a scope change, not growth. The backfill keeps every day, and records each day's range
(`rangeMonths` in the answer, worked out from the to date in the file name; null when the name does not give a whole
number of months). The trend returns it per day and the Dashboard marks where it changes, so the step is read as a
change of scope. If someone edits `ToDateMonths` again, the next sync's file carries the new range and the chart
flags it with no further work. Who asked for the change is not recorded in the files; ask whoever edits that conf.

**Safe to repeat.** It only fills gaps: a day that already has figures (from the sync or an earlier backfill) is
never read or changed, and today is left to the sync. Newest days first, at most 20 files a call (each file is read
over the network, and IIS cuts a request off at about 2 minutes); `remaining` says how many are left. It is an
operator call (API key); SM-Portal does not use it.

```powershell
$h   = @{ "X-API-Key" = "<primary-key>" }
$url = "https://srxwebapp1/reporting/api/v1/supplychain/workbench/backfill"

# 1. Look first. A dry run is the default and writes nothing.
Invoke-RestMethod -Method Post -Headers $h "$url`?division=D&weeks=26" | ConvertTo-Json -Depth 5
# Expect: days[] with outcome "WouldWrite", openLines in the thousands, remaining = days still to do.
# rangeMonths is 6 on the older days and 12 from about 4-6 Nov (that step in openLines is the range, not the backlog).

# 2. Write. Repeat until remaining is 0 (about 7 calls for 26 weeks); stops if a call writes nothing.
do {
    $r = Invoke-RestMethod -Method Post -Headers $h "$url`?division=D&weeks=26&dryRun=false"
    $written = @($r.days | Where-Object outcome -eq "Written").Count
    "{0} written, {1} left, {2} already had figures" -f $written, $r.remaining, $r.alreadyHadFigures
} while ($written -gt 0 -and $r.remaining -gt 0)
```

In Windows PowerShell 5.1 a failed call shows only the status line (for example `(503) Server Unavailable`). To see the
service's own words, wrap the call: `try { $r = Invoke-RestMethod ... } catch { $_.ErrorDetails.Message }`.

Reading the answer: each day has `outcome` **Written** (or **WouldWrite** on a dry run), **Failed** (the `message` says
why: a file that cannot be read or has no lines) or **Skipped** (figures for that day appeared meanwhile). A Failed day
is not written and is retried by the next call, so if the same days keep failing, look at those files first.

| What you see | Meaning | First action |
|---|---|---|
| 503 `MSP_OUTPUT_UNREACHABLE` | The service could not read the Output share. The body's `message` and the service log give the Windows error: "The user name or password is incorrect" means the login was rejected (wrong or expired `ShareUser`/`SharePassword` on UAT; a lapsed stored login on a dev PC). | Same checks as a failed sync. Each message and its fix is in [TROUBLESHOOTING.md: Backfill or Sync Cannot Read the MSP Output Share](TROUBLESHOOTING.md#backfill-or-sync-cannot-read-the-msp-output-share). |
| 409 `BACKFILL_RUNNING` | Another backfill call is still working. | Wait for it; do not start a second. |
| 400 `INVALID_REQUEST` | `weeks` is not 1 to 52, `maxFiles` is not 1 to 50, or the division is not one of `WorkbenchSync:Divisions`. | Fix the query string. |
| `days` empty, `remaining` 0, `alreadyHadFigures` > 0 | Everything in range is already filled. | Nothing to do. |
| `days` empty, `alreadyHadFigures` 0 | No daily MSP file in that range for the division and company. | Check `Divisions`, `Company` and how far back the folder goes. |

The day a figure belongs to is the file's **write date**, as for the sync. A day with no file (a weekend, or a day
MSP did not run) gets no figures.

---

## Section 7d: PPW planned buys, Open PO actions and Workbench schema 2 (release of 2026-11-25)

This release adds two Workbench lists read live from MOVEX: **PPW planned buys** (`GET …/workbench/planned-buys`) and
**Open PO actions** (`GET …/workbench/po-actions`). The lists and the MSP rows also accept `all=true`, which SM-Portal
uses to load a whole list at once. Section 7c must already be in place. Design and evidence:
[docs/supply-chain/03](../supply-chain/03-ppw-planned-buys.md), [04](../supply-chain/04-open-po-actions.md) and
[07](../supply-chain/07-spreadsheet-lists-and-shared-columns.md).

| What | Done by | Where |
|---|---|---|
| Workbench data file upgraded to schema 2 | The service, on its first start | 7d.1 |
| `PlannedBuys` settings, with the long-window customers | You, in the deployed appsettings file | 7d.2 |
| Read access to `COMCDTA100.ZPOPEXTN` | Whoever administers IBM i users | 7d.3 |
| Check both lists answer | You, after the pool starts | 7d.4 |

### 7d.1 The data file upgrades itself

On the first start, the service upgrades `supplychain.db` from schema 1 to schema 2 in one transaction. Each Category
menu entry gains the lists it is offered on (MSP, PPW, Open PO); entries already on the menu are kept, and the PPW
and Open PO reasons are added. Nothing to run by hand. The startup log shows:

```
Workbench entry API ready (N categories on the menu)
```

N is at least 36 on an upgraded file.

**One way only.** Once upgraded, a build older than this release refuses the file and logs
`Workbench database … is schema version 2; this build knows only up to 1`; reports still work, the Workbench does
not. Rolling back past this release therefore means restoring the data file copied in 6.2 (Section 8), and buyers'
entries made since the deploy are lost. Prefer fixing forward.

### 7d.2 Add the `PlannedBuys` section

Put it in the same deployed file as `WorkbenchSync` (7c.3); a redeploy replaces that file, so keep this block with
the other one and re-apply both.

```json
"PlannedBuys": {
  "WindowDays": { "D": 14, "L": 7 },
  "LongWindowDays": 730,
  "LongWindowCustomers": [
    { "Name": "<customer>", "CustomerNumbers": [ "<OKCUNO>" ], "ItemGroups": [ "<MMITGR>" ] }
  ]
}
```

- `WindowDays`: how far ahead a planned buy's release date is shown per division, as Stargile's PPW (D 14, L 7). A
  division missing here answers 400 for planned buys.
- `LongWindowCustomers`: the three long-lead customers, shown up to `LongWindowDays` ahead. The values are **not in
  the repository**; the confirmed list comes from `MSP/context/DBSRV-discovery/12-ppw-long-window-checks.sql`
  (queries 0a and 0b), as explained in [03](../supply-chain/03-ppw-planned-buys.md#long-window-customers). Left
  empty, the list still works but shows those customers only within the division window.
- **A malformed block stops the whole service from starting**, reports included: a window outside 1 to 3650 days,
  `LongWindowDays` shorter than a division's window, a customer with an empty `Name`, or one with neither customer
  numbers nor item groups. The Windows Event Log (IIS ANCM) and the startup log name the setting.

Restart the app pool after changing it.

### 7d.3 DB2 access for planned buys

PPW reads the MPN and text from Stargile's own table `COMCDTA100.ZPOPEXTN`, outside the MOVEX libraries the service
already reads. The IBM i user behind the service's DSN must have read on it. Check by running query 1 of
`MSP/context/DBSRV-discovery/12-ppw-long-window-checks.sql` as that user (verified so far only for Hector's account).

Without it, planned buys answer `liveAvailable: false` with no rows, and the log shows
`[PlannedBuys] MOVEX could not be read for division D` followed by the DB2 error. Open PO actions read only MOVEX
tables and need nothing new.

### 7d.4 Check both lists

```powershell
$h = @{ "X-API-Key" = "<primary-key>"; "X-SC-User" = 'SRXGLOBAL\<your-account>'; "X-SC-Role" = "manager" }
$base = "https://srxwebapp1/reporting/api/v1/supplychain/workbench"

Invoke-RestMethod -Headers $h "$base/planned-buys?division=D&pageSize=5"
# Expected: liveAvailable True; windowDays 14; total in the hundreds or more; rows with item, releaseDate, mpn, customers

Invoke-RestMethod -Headers $h "$base/po-actions?division=D&pageSize=5"
# Expected: liveAvailable True; total in the thousands; rows with poLine, action, actionName, supplier, supplierName

Invoke-RestMethod -Headers $h "$base/categories" | Select-Object -First 3 name, views
# Expected: each entry has views (msp, ppw, po)
```

Then, **after SM-Portal is deployed**, open Supply Chain → Workbench and switch between MSP lines, PPW planned buys
and Open PO actions: each loads its whole list, and the Category dropdown offers each list's own reasons.

| What you see | Meaning | First action |
|---|---|---|
| `liveAvailable: false` on planned buys only | DB2 read refused, most likely `ZPOPEXTN`. | 7d.3. |
| `liveAvailable: false` on both | MOVEX cannot be read at all. | `/api/v1/health/data-sources`; the IBM i DSN. |
| 400 "Division L has no PPW window configured" | `PlannedBuys:WindowDays` lacks that division. | 7d.2. |
| Long-lead customers' buys missing beyond 14 days | `LongWindowCustomers` is empty or not in a file the pool loads. | 7d.2; check which file (7c.3). |
| Workbench calls fail and the log has the schema-version line | An older build is running against the upgraded file. | 7d.1. |

---

## Section 7e: Live corrections to the MSP file (release of 2026-12-03)

The MSP lines now show a PO cancelled in MOVEX, a PO raised since the morning file, and POs not yet sent (status 15).
See `docs/supply-chain/01-workbench-msp-lines.md`, "Corrections to the morning file". No schema change.

### 7e.1 Add `CancelledStatuses` to the environment's appsettings file

In the same file as `SupplyChainRules` today (7c.3 explains which file the pool loads), next to `NoEtaStatuses`:

```json
"SupplyChainRules": {
  "OkCategory": "Received",
  "NoEtaStatuses": [ "20" ],
  "CancelledStatuses": [ "99" ],
  "ManagerOnlyBuyerCodes": [ "PRGMGRD01", "PRGMGRL01" ]
}
```

Without it a cancelled PO is not recognised: the line keeps the old confirmed date and can show OK. Nothing fails, so
check it is there.

### 7e.2 Check

```powershell
Invoke-RestMethod -Headers $h "$base/rows?division=D&pageSize=5" | Select-Object liveAvailable, newPosChecked, mspFile
# Expected: liveAvailable True; newPosChecked True; mspFile with this morning's file

Invoke-RestMethod -Headers $h "$base/po-actions?division=D&actions=NOT_SENT&pageSize=5" | Select-Object total
# Expected: a small number (released POs B2B has not sent yet); 0 is possible
```

| What you see | Meaning | First action |
|---|---|---|
| `newPosChecked: False`, `liveAvailable: True` | The open PO lines read failed while the PO line read worked. | The log line "Open PO lines could not be read"; 7d.3. |
| A line whose PO is cancelled still shows OK | `CancelledStatuses` is missing from the file the pool loads. | 7e.1. |

---

## Section 7f: Feedback and bugs, Workbench schema 3 (release of 2026-12-04)

A Feedback button and tab in the Supply Chain module (`docs/supply-chain/08-feedback.md`). No new settings.

### 7f.1 The data file upgrades itself

On the first start, the service upgrades `supplychain.db` from schema 2 to schema 3 by adding an empty `Feedback`
table. Nothing else changes, and there is nothing to run by hand. Take the 6.2 copy of the file first as usual: an
older build refuses a schema-3 file and logs `… is schema version 3; this build knows only up to 2`. Rolling back past
this release therefore means restoring that copy (Section 8, Step 2b), and feedback raised since the deploy is lost.

### 7f.2 Check

```powershell
Invoke-RestMethod -Headers $h "$base/feedback" | Select-Object @{n='items';e={$_.items.Count}}, statuses
# Expected: items 0 on the first deploy; statuses new, in-progress, fixed, wont-fix, answered

Invoke-RestMethod "https://srxwebapp1/reporting/api/v1/health" | Select-Object status, version
# Expected: version "1.0.0+<commit>", the commit of the build you deployed (git log -1 --format=%h)
```

The SM-Portal footer shows the page's build, for example `v0.2.0 (4af23a7)`. **"local changes" there means the
frontend was built from uncommitted work;** rebuild from a clean tree before UAT. The feedback panel's "Sent with it"
lists the page, portal and Reporting-Service builds side by side.

Then, **after SM-Portal is deployed**, open Supply Chain. Click **Feedback or a problem**, send a test item, and
check it appears in the Feedback tab. As a manager, set it to `answered` with a short answer. The SM-Portal audit log
shows two `supplychain/feedback` events, with the kind and id but no text.

| What you see | Meaning | First action |
|---|---|---|
| 503 `WORKBENCH_NOT_CONFIGURED` on feedback only | The pool runs a build without the feedback controller's registration. | Check the deployed build. |
| Workbench calls fail and the log has the schema-version line | An older build is running against the upgraded file. | 7f.1. |

---

## Section 7g: Two tabs and per-field "last updated", Workbench schema 4 (release of 2026-12-04)

The Open PO actions are folded into MSP lines (`docs/supply-chain/09-two-tabs.md`), and each entry field keeps who last
changed it. No new settings.

### 7g.1 What the first start does

1. **Schema 3 → 4.** `LineEntry` gains six columns, two per field (Category, Details, Planners Notes): who last changed
   it and when. They are filled once from `EntryChange`, each field's latest change. An older build refuses a schema-4
   file (`… is schema version 4; this build knows only up to 3`), so a rollback past this release restores the 6.2
   copy (Section 8, Step 2b).
2. **Notes carried to MSP lines.** A note written on the Open PO actions tab is copied to the open MSP line that names
   its PO line, when that MSP line has no entry. The start-up log line says how many:
   `Workbench entry API ready (… categories on the menu, N PO notes carried to MSP lines)`. Each sync does the same for
   lines the morning file links later. The history records each copy as `Workbench (carried from PO|…)`.

### 7g.2 Check

```powershell
$r = Invoke-RestMethod -Headers $h "$base/rows?division=D&all=true&includePoOnly=true"
$r | Select-Object total, poOnlyIncluded
($r.rows | Group-Object kind | Select-Object Name, Count)
# Expected: poOnlyIncluded True; kinds Msp and PoOnly. The PoOnly count is the coverage figure for doc 09; note it.
($r.rows | Where-Object { $_.entry.category } | Select-Object -First 3).entry | Select-Object category, categoryUpdated
# Expected: a by and utc on each categorised line that has history
```

| What you see | Meaning | First action |
|---|---|---|
| `poOnlyIncluded: False` | The open PO lines could not be read. | Same as `newPosChecked: False` (7e). |
| No `kind` on rows | The pool runs an older build. | Check the deployed build. |

---

## Section 8: Rollback Procedure

Use this procedure if smoke tests fail and the issue cannot be resolved quickly.

**Step 1 — Stop the app pool**

```powershell
& "$env:windir\system32\inetsrv\appcmd.exe" stop apppool /apppool.name:"ReportingAPI"
```

**Step 2 — Swap physical path to previous backup**

```powershell
# Replace with the actual backup path created in Section 6.2
$backupPath = "C:\Deployments\Reporting\ReportingService_YYYYMMDD_HHmm"

& "$env:windir\system32\inetsrv\appcmd.exe" set app "Default Web Site/reporting" `
    /physicalPath:"$backupPath"

Write-Host "IIS physical path swapped to: $backupPath"
```

**Step 2b — Only when rolling back past a Workbench schema upgrade (releases of 2026-11-25 and 2026-12-04): restore the data file**

Those releases upgrade `supplychain.db` to schema 2 (Section 7d.1), schema 3 (Section 7f.1) and schema 4 (Section
7g.1), which older builds refuse. Put back the copy taken in 6.2. Buyers' Workbench entries and feedback made since the deploy are lost, so
prefer fixing forward when you can.

```powershell
$dbPath = "E:\data\supplychain.db"                    # ← WorkbenchSync:DatabasePath
Remove-Item "$dbPath-wal", "$dbPath-shm" -ErrorAction SilentlyContinue
Copy-Item -Path (Join-Path $backupPath "supplychain.db") -Destination $dbPath -Force
```

**Step 3 — Start the pool and re-run smoke tests**

```powershell
& "$env:windir\system32\inetsrv\appcmd.exe" start apppool /apppool.name:"ReportingAPI"
Start-Sleep -Seconds 5
# Re-run Section 7 smoke tests
```

**Retention policy:** Keep all deployment backup folders for a minimum of **1 week**. After that, clean up folders older than 1 week unless an active rollback is in progress.

**Naming convention:** `ReportingService_YYYYMMDD_HHmm` (e.g., `ReportingService_20260320_1430`)

---

## Section 9: Agent Sign-Off

Complete before marking UAT deployment as done.

| Agent | Responsibility in This Deployment | Sign-Off |
|---|---|---|
| **developer-dotnet** | Build clean (zero warnings), `web.config` ASPNETCORE_ENVIRONMENT=UAT verified, `appsettings.UAT.json` present in publish output | [ ] |
| **developer-dotnet** | `/api/v1/health` `version` is the release number and commit you meant to deploy; `.\scripts\Release.ps1 confirm` passed and pushed the tag `v<number>` ([release-versioning.md](release-versioning.md)) | [ ] |
| **validator-iis-deploy** | App pool No Managed Code + idle timeout=0, only one pool assigned to `/reporting`, CONTENTROOT present, smoke tests Steps 1–5 passed | [ ] |
| **validator-iis-deploy** | `ReportingService-ExchangeRateSync` scheduled task registered, `State=Ready`, forced run returned `LastTaskResult=0` (Section 7b) | [ ] |
| **developer-integration** | `/api/v1/health/data-sources` shows both IBM i DB2 and SQL Server DW healthy | [ ] |
| **developer-integration** | Workbench: `planned-buys` and `po-actions` answer `liveAvailable: true`, categories carry `views` (Section 7d.4) | [ ] |
| **architect-system-design** | ADR-009 (secrets file) in place and verified; ADR-008 not required for UAT (confirmed) | [ ] |

---

## Reference: Key Paths and Commands

| Item | Value |
|---|---|
| IIS physical path | Configured in IIS Manager — verify before copying |
| Secrets file | `C:\ProgramData\Scanfil\Reporting\secrets.json` |
| Workbench data file | `E:\data\supplychain.db` (set by `WorkbenchSync:DatabasePath`; Section 7c) |
| MSP output share (read-only) | `\\SRXAPP03\MSPOutput$`, read as `SRXAPP03\svc-msp-read` (credentials in the secrets file) |
| Workbench first sync | `POST https://srxwebapp1/reporting/api/v1/supplychain/workbench/sync` (X-API-Key) |
| Workbench data file copy | In each deployment backup folder (Section 6.2); restored only by Section 8 Step 2b |
| PPW settings | `PlannedBuys` in the deployed appsettings file (Section 7d.2); long-window customers not in the repository |
| Extra DB2 read for PPW | `COMCDTA100.ZPOPEXTN` (Section 7d.3) |
| Backup folder root | `C:\Deployments\Reporting\` (recommended) |
| App pool name | `ReportingAPI` |
| Health check URL | `https://srxwebapp1/reporting/api/v1/health` |
| Swagger URL (UAT only) | `https://srxwebapp1/reporting/swagger` |
| Windows Event Log | Event Viewer → Windows Logs → Application → Source: "IIS ANCM Web Server" |
| Serilog logs | `<publish-path>\logs\reporting-service-YYYYMMDD.log` |

---

*For runtime troubleshooting see [TROUBLESHOOTING.md](TROUBLESHOOTING.md). For Production deployment additional gates see [ai/checklists/pre-deployment.md](../../ai/checklists/pre-deployment.md).*
