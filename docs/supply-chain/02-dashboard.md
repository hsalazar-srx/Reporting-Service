# 2. Dashboard

**Status:** Built and in `master` (Reporting-Service PR #20 for the backfill and range; SM-Portal PR #31 for the
range marker). On UAT the trend shows one point per day from the first sync until the backfill (runbook 7c.6) is run.

## Backlog per buyer

`GET /api/v1/supplychain/workbench/summary?division=` returns the card counts and, per buyer: open lines, No PO,
Overdue to order, NG, Awaiting confirmation, Not updated. Same card definitions as the Workbench
([01](01-workbench-msp-lines.md#cards-cardscs-one-definition-counts-and-lists-so-the-number-always-equals-the-lines-shown)),
scoped to what the person may see. NG and Awaiting confirmation are null when MOVEX cannot be read. Shown as a
table in the portal (not a chart, by decision).

The summary also carries `mspFile` (see [01](01-workbench-msp-lines.md), "Freshness on the page"). Gone from MSP is
counted from the morning file alone, so the portal marks it ◷ "daily". NG and Awaiting confirmation are live. No PO and
Overdue to order are partly live since 2026-12-03: they leave out lines with a PO raised since the file and take in lines
whose PO is cancelled in MOVEX (01, "Corrections to the morning file"). `newPosChecked: false` says the POs raised since
the file could not be looked for, so those two counts are the file's view. The trend keeps the figures written straight
after the morning sync.

## Trend

Each sync writes the day's figures to `DailyCount` (day, division, buyer, kind, bucket, count).
`GET .../trend?division=&weeks=` (1–52) returns the days that have figures, oldest first. The portal plots one
metric at a time (open lines or a card) on its own axis, with a table twin for screen readers. A day written while
MOVEX was unreadable has null for NG and Awaiting confirmation: a gap, never a zero.

## Trend backfill

A new install starts with one point. `POST .../backfill?division=D&weeks=26&dryRun=true&maxFiles=20` (admin key)
rebuilds past days from the MSP files still on the share:

- newest first; the earliest daily file per write date; range = today − 7 × weeks to yesterday;
- only fills days that have no figures (never overwrites a synced day);
- dry run by default; `weeks` ≤ 52, `maxFiles` ≤ 50 per call; the response says how many days remain;
- rebuilds Open lines, No PO, Overdue to order and Awaiting confirmation (`HistoricalCounts`, verified equal to the
  live summary on two real files: 0 mismatches). **NG and Not updated stay gaps**: they need MOVEX's answer or the
  edit history of that day;
- 409 `BACKFILL_RUNNING` while another run is going; 503 `MSP_OUTPUT_UNREACHABLE` when the share cannot be read
  (see TROUBLESHOOTING "Backfill or Sync Cannot Read the MSP Output Share").

Steps: runbook section 7c.6.

## MSP range marker

MSP's horizon is a setting and changed from 6 to 12 months ahead in early November 2026. The same backlog reads
about a third larger at 12 months, so the trend showed a step that was a change of scope, not more work.
Decision (Hector, 2026-11-18): keep all history, record each day's range, mark the change.

- Each day's range comes from the MSP file name (`MspOutputFileName.MonthsAhead`, which reproduces PHP's
  month-end overflow); synced days read it from `SyncRun`, backfilled days store it in `DailyScope`.
- The trend returns `rangeMonths` per day; the portal draws a dashed line where it changes, explains it in a
  notice above the chart, shows the range in the tooltip and in an "MSP range" table column.

## Open

- Whether PPW planned buys and Open PO actions get their own trend metrics once they exist.
