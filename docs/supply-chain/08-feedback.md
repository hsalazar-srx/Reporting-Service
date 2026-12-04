# 8. Feedback and bugs

**Status:** Built 2026-12-04 (branch `feat/workbench-feedback` in both repos). Store schema 3.

## Why

Hector, 2026-11-30: a form inside the module, and a list with a status per item. Without one, comments on the Workbench
arrive by e-mail and chat, scattered and easy to lose. The UAT testers also need a single channel for their findings.
That includes testers who sign in with a test account (`UAT\<name>`, see the README's Roles section).

## What a person does

| Where | What |
|---|---|
| **Share feedback** button, in the context bar on every tab | Opens a side panel. The person picks **Issue**, **Improvement** or **Question**, writes it, and sees **what is sent with it** before sending. |
| **Give feedback on these lines**, in the MSP lines bulk bar (shown when lines are ticked) | The same panel, with the ticked lines attached (up to 10 listed; any more are counted). |
| **Feedback** tab | Every item, newest first, from everyone, with a status filter and an **Only mine** box. Managers get a status select and an answer box on each item. |

**Wording (2026-12-04).** People read constructive words; the stored codes don't change:

| Stored code | Shown as |
|---|---|
| `bug` | Issue: something isn't working, is missing or looks wrong |
| `idea` | Improvement: a change that would make your work easier |
| `question` | Question |
| `fixed` | Done |
| `wont-fix` | Not planned |

"Change request" was avoided because it suggests a formal approval process, and "enhancement" because it is IT
jargon.

Everyone with a Workbench role sees every item. The team is small, so a duplicate gets spotted, and nobody has to
wonder whether their report arrived. Only managers change an item's status or answer it; IT counts as a manager,
through `pur-admin`.

**Deviation from the 2026-11-30 plan:** the plan had a per-row menu entry. The Workbench has no row menu, so the entry
is on the bulk bar, which already acts on ticked rows. Ticking one line and clicking it does the same job.

## What is stored

A `Feedback` table in the Workbench store (`WorkbenchStore.cs`):

| Column | Meaning |
|---|---|
| `Id` | The item number shown to people ("Item 7") |
| `CreatedUtc`, `CreatedBy`, `Role` | When it was raised, the signed-in user (`X-SC-User`), and the role at the time |
| `Kind` | `bug`, `idea` or `question` |
| `Text` | What the person wrote. Trimmed, 1 to 4,000 characters. |
| `Context` | A JSON object of at most 2,000 characters: `tab`, and optionally `view` (`msp`, `ppw`, `po`), `division`, `rows` (line keys), `moreRows`; the builds `app` (the page, `0.2.0+4af23a7`), `portal` and `reporting` (`1.0.0+<commit>`, when known); and `browser` (user agent, cut to 200 characters). Optional. |
| `Status` | `new`, `in-progress`, `fixed`, `wont-fix` or `answered`. Starts at `new`. |
| `StatusBy`, `StatusUtc` | The manager who last changed the item, and when |
| `Response` | The manager's answer, shown to everyone. At most 2,000 characters. |

Times are UTC, stored to the second.

The context holds no row data, only keys. The panel shows exactly what will be sent, and the person's name and role
come from the sign-in, not the form.

## API (Reporting-Service)

`WorkbenchFeedbackController`, under `api/v1/supplychain/workbench/feedback`. It uses the same X-API-Key and
`X-SC-User` / `X-SC-Role` headers as every Workbench endpoint.

| Call | Who | Answer |
|---|---|---|
| `POST feedback` `{ kind, text, context? }` | any role | 201 `{ item, correlationId }` |
| `GET feedback?status=&mine=` | any role | 200 `{ items, kinds, statuses, correlationId }`, newest first. `mine=true` filters by the caller's own `X-SC-User`. |
| `PATCH feedback/{id}` `{ status, response? }` | manager | 200 `{ item, correlationId }`. Leaving `response` out keeps the earlier answer. |

**Refusals:**

| Status | Code | When |
|---|---|---|
| 400 | `IDENTITY_REQUIRED` | Identity headers missing |
| 400 | `PARAMETER_VALIDATION_FAILED` | Unknown kind or status, no text, or a context that is not a JSON object |
| 400 | `TEXT_TOO_LONG` | Text, answer or context over its limit |
| 403 | `FEEDBACK_MANAGERS_ONLY` | A non-manager tried to change an item |
| 404 | `FEEDBACK_NOT_FOUND` | No such item |
| 503 | `STORE_BUSY` | The store is busy; comes with Retry-After |
| 503 | `WORKBENCH_NOT_CONFIGURED` | No Workbench store on this server |

## Portal (SM-Portal)

`SupplyChainController` proxies the three calls, following the same pattern as the entry edit:
- the role comes from AD (or the test account), never from the browser;
- only `status` and `mine` are forwarded on the list;
- Reporting-Service's own refusals pass through.

**Audit.** Both writes are audited under resource `supplychain/feedback`, with event type `execute`, `error` or
`denied`:
- **raising an item:** action `submit`, the kind, and the new item's id;
- **changing one:** action `status`, the id and the new status.

**The text, the context and the answer are never audited.** Reporting-Service holds them.

## Build versions

Every item records which builds it was seen on (SM-Portal decision 008):
- **the page,** stamped by Vite;
- **the portal,** from SM-Portal's `GET /version`;
- **this service,** from `version` in `GET /api/v1/health` (`BuildVersion.cs`).

The .NET SDK stamps each assembly with `<release>+<commit>`, and `BuildVersion` shortens the commit to 7 characters.
The release number is set in `Directory.Build.props` once per release; see
[release-versioning.md](../runbooks/release-versioning.md). So a
report says what it was seen on, and a portal and a service deployed from different commits show up side by side.

## Deploying

- **The store upgrades itself.** Schema 2 becomes 3 on the first start of the new build, which adds the `Feedback`
  table and changes nothing else.
- **An older build refuses a version-3 file.** Rolling back past this release means restoring the copy of
  `supplychain.db` taken before the deploy (runbook 6.2 takes it; Section 8 Step 2b restores it). Items raised since
  the deploy are lost.
- **No new settings.** Steps and checks: runbook Section 7f.

## Tests

- **Reporting-Service:** `FeedbackServiceTests`, `WorkbenchFeedbackControllerTests`, and the migration test
  `AVersion2Store_IsUpgradedTo3_WithAFeedbackTable_AndKeepsWhatItHeld`.
- **SM-Portal:** the feedback cases in `SupplyChainControllerTests` and `SupplyChainApiClientTests`, plus the frontend
  tests `feedback.test.ts`, `supplyChainTabs.test.ts` and `supplyChainService.test.ts`.
