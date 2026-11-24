# 6. Supplier replies and MOVEX updates

**Status:** Idea, raised by purchasing in November 2026. Needs decisions before design.

## Today

Suppliers reply to the weekly action report ([04](04-open-po-actions.md)) by e-mail, adding a comment per PO line
in the report's Supplier Comments column ("Parts in stock" and similar) and new dates where they have them. Buyers then retype each reply
into MOVEX (the PO line's confirmed date) and into the Real-Time MSP and Open PO status trackers. One fact is
entered three times.

## Steps, smallest first

1. **Record replies against the PO line.** Once Open PO actions are rows ([04](04-open-po-actions.md)), a buyer
   pastes or types the supplier's reply on the row: date and comment, stored with history in the Workbench store.
   The trackers are no longer needed for this, because the Workbench is the tracker.
2. **Import replies.** Read the replies suppliers send back (format to agree: the same layout as the report, with
   the reply columns filled) and attach them to their PO lines as *proposed* updates for the buyer to accept.
3. **Write the accepted date to MOVEX.** Through movex-rest-api (an MI transaction for the PO line's confirmed
   date), never by direct SQL. This is the first time the module would change MOVEX.
4. **Supplier access.** Suppliers enter replies in a portal page themselves. External access to SM-Portal is a
   separate, larger decision (authentication, which lines each supplier sees).

## Decisions needed

- Is writing to MOVEX in scope (step 3)? It needs an ADR, the mutation checklist (concurrency, audit, rollback),
  and agreement on who may accept a date.
- The reply format suppliers would use for step 2.
- Whether supplier access (step 4) is wanted at all.
