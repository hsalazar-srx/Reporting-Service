# Changelog

What each Reporting-Service release brings, newest first. Add a line under **Unreleased** with each change;
`scripts/Release.ps1 prepare` files them under the release number when one is cut
(`docs/runbooks/release-versioning.md`).

Each release lists **One-way** changes (an older build refuses the result) and **new settings** the deploy needs,
when they apply.

## Unreleased

## 1.1.0 - 2026-12-04

Supply Chain Workbench, wave 1 (branches `feat/workbench-msp-freshness`, `feat/workbench-live-corrections`,
`feat/workbench-feedback`, `feat/workbench-two-tabs`, `feat/workbench-field-updated`).

- **Rows and summary name the MSP file they come from** (`mspFile`).
- **Live corrections to the morning file:**
  - a cancelled PO line (status 99) is NG and counts in No PO;
  - POs raised since the file are reported (`poRaisedSinceFile`, `newPosChecked`);
  - open PO lines include status 15 as `NOT_SENT`.
- **Feedback endpoints:** `POST`, `GET` and `PATCH .../workbench/feedback`.
- **Two tabs:**
  - `GET rows?includePoOnly=true` adds PO-only rows (`kind`, `poOnlyIncluded`);
  - `poAction` carries the supplier report's columns;
  - MSP lines accept the Open PO category codes;
  - a PO line's note is carried to the MSP line that names it, at each sync and at start.
- **Health reports the build:** `version`, as `1.0.0+<commit>`.
- **New setting:** `SupplyChainRules:CancelledStatuses ["99"]` in the deployed appsettings (runbook 7e.1).
- **Who last changed each field:** every `entry` carries `categoryUpdated`, `detailsUpdated` and
  `plannersNotesUpdated` (`{ by, utc }`).
- **One-way:** the Workbench store is upgraded to schema 3 (runbook 7f.1), then schema 4 (7g.1).

## 1.0.0

The release number the .NET SDK reported by default before it was set explicitly on 2026-12-04; no record of its
contents.
