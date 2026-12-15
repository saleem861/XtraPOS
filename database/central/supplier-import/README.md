# Legacy supplier history (swstore → XtraPOS_Central)

Imports the old warehouse system's supplier data into the **normal** purchase tables on central, under branch «المخزن» (04):

| swstore | central |
|---|---|
| `Invoices` (approved, or counted in the supplier ledger) | `PurchaseInvoices` (Status Approved, `LegacySource = 'swstore'`, `InvoiceNumber` = legacy number) |
| `Inputs` of those invoices | `PurchaseInvoiceLines` (`ItemID` = central item by number, or the empty GUID when the item is not in the new catalog; `LegacyLineSerial`) |
| `ProvidersMoneyTransactions` type `I` | `SupplierLedger` Invoice (amount as in the old ledger) |
| type `P`, negative | `SupplierPayments` (Cheque / Cash / Prepaid) + `SupplierLedger` Payment + `SupplierPaymentAllocations` |
| type `P`, positive | `SupplierLedger` Adjustment («تسوية») with the old text in `Notes` |
| `ChequeBooks` bank names | `Banks` («البنك الاهلي الاردني فرع طولكرم» = the existing «البنك الأهلي الأردني») |

Rules
- No stock movement, no quantity and no cost changes: lines have no `OwnerItemID`/`PostedLineID`. The API refuses to unapprove, delete or transfer an imported invoice.
- Supplier name → key with the same normalization as `PurchaseRules.SupplierKey`; a key that already exists in the new system takes its spelling (linked to that supplier).
- `ALIASES` in make-import.py: legacy names the owner merged into a new-system supplier («محمد نمر الغول» → «محمد الغول دخان», «فحم ابو اسلام» → «فحم العلي ابو اسلام», 15 Dec 2026).
- Every row has a fixed id derived from its legacy number/serial, so running the script again adds only what is new in swstore. Allocations are added only for payments that have none yet.
- Balance per supplier of the imported rows equals the old ledger exactly (checked at the end of the script).
- `SKIP_INVOICES` in make-import.py: legacy invoices the owner had entered again in the new system (29201 وائل حمدي 4700, kept as new invoice 2; its legacy payment settles invoice 2).
- Skipped: draft invoices never approved and not in the ledger, zero-amount payments, four empty ledger rows with no supplier/amount.
- Times: legacy local time (Hebron) converted to UTC.

Run
1. `1-extract.sql` on central (read) → save the text result.
2. `python3 make-import.py <result.txt>` → `2-import.sql` (migration 070 DDL + data, one transaction over GO batches).
3. Back up central, run `2-import.sql` in write mode (XtraBridge `sql` job). For a dry run append `GO` + `THROW 50099, N'dry run', 1;`.
