# Payments Ledger visual direction

The customer view puts the current actor and balance before the transfer form. The review step repeats the recipient, amount and description before the visitor confirms. After posting, show the confirmed receipt and the new balance from the API. The operator view can reuse the same typography, panels and status feedback as its flows arrive.

## Tokens

Use the system sans-serif stack for reading, form labels and controls. Use tabular numerals for cents, plus a system monospace stack for transaction identifiers. Set normal text to 1 rem with a 1.5 line height, the current balance from 2 to 3.5 rem, and use a 4 px spacing base with 8, 12, 16, 24 and 32 px steps. Keep the signed-in identity legible without competing with the balance.

| Token | Light | Dark | Use |
|---|---|---|---|
| Canvas | `#EDF2F8` | `#101826` | Page background |
| Surface | `#FFFFFF` | `#192536` | Wallet and form panels |
| Text | `#111B2C` | `#EFF5FC` | Main text |
| Muted text | `#46556C` | `#B0BCD0` | Supporting labels |
| Action | `#144D91` | `#92C4FF` | Primary action and links |
| On action | `#FFFFFF` | `#0D1D34` | Text on primary action |
| Control border | `#6B7C94` | `#778DA9` | Inputs and control boundaries |
| Focus | `#6B3AC4` | `#D3B6FF` | Offset focus ring |
| Refusal | `#961C35` | `#FFADBD` | Error and refusal text |
| Success | `#1D653C` | `#9BE6BA` | Success text |

Across canvas and surface, the lowest text pair is 6.26:1 and the lowest control-border pair is 3.78:1. The lowest focus ring pair is 6.16:1 with the ring offset onto the adjacent surface. Confirm the rendered pairs, disabled states, keyboard focus and reflow in the actual interface. [WCAG 2.2](https://www.w3.org/TR/WCAG22/)

Follow the system theme on the first visit, default to light when no preference exists and offer an explicit theme control. Status always has readable text. Use a live region for asynchronous status and put field feedback beside the relevant control.

## Transfer layout

| Width | Layout |
|---|---|
| 360 px | One column with 16 px side gutters. Actor controls wrap, then balance, recipient, amount, description and actions appear in reading order. |
| 768 px | Keep the balance and form in a readable column with 24 px gutters. Review and confirmation remain in the same position as the form. |
| 1440 px | Use a grid up to 1100 px with balance and identity on one side and the form or receipt on the other. Keep the narrow-screen reading order in the DOM. |

On a stale session, clear the previous actor's balance, draft, review and receipt. Ignore any late response from that actor and keep confirmation unavailable while the new session is loaded. A session-change refusal confirms that the rejected request did not move money.

If a transfer response is lost before idempotency is available, keep the attempted recipient and amount visible with an unknown outcome. Disable confirmation for that attempt. A balance refresh updates the balance and leaves the unknown outcome visible. Block confirmation while the write is pending.

Verify light and dark theme captures at 360, 768 and 1440 px using the seeded demo accounts. Exercise signed-out, review, pending, refused, confirmed, unknown and stale-session states. At 320 CSS pixels, check wrapping with long names, amounts and transaction IDs. Keep field feedback associated with its input, announce asynchronous status and place focus on the new heading when review, receipt or session recovery replaces the form.
