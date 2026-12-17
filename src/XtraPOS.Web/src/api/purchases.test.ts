import { describe, expect, it } from "vitest";
import {
  balanceBefore,
  costFromTotal,
  EMPTY_LEDGER_FILTERS,
  exactSupplier,
  filterLedger,
  invoiceTotal,
  ledgerFiltersActive,
  lineError,
  matchSuppliers,
  parseAmount,
  priceWarning,
  supplierKey,
  type DraftLine,
  type LedgerEntry,
  type PurchaseItemInfo,
} from "./purchases";

const item: PurchaseItemInfo = {
  itemId: "i1", itemNumber: "100", itemName: "سكر", valid: true, ownerItemId: "i1", ownerItemNumber: "100", ownerItemName: "سكر",
  unitsPerItem: 1, currentCost: 9, onHand: 4, ownerOnHand: 4, salePrice: 10, lastCost: 9.5, lastSupplier: "الأمل", lastDate: "2026-11-01",
};

const line = (quantity: string, unitCost: string): DraftLine => ({ key: quantity + unitCost, item, quantity, unitCost });

describe("purchase rules (client)", () => {
  it("reads Arabic digits and decimal commas", () => {
    expect(parseAmount("١٢٫٥")).toBe(12.5);
    expect(parseAmount("3,25")).toBe(3.25);
    expect(parseAmount("abc")).toBeNull();
    expect(parseAmount("")).toBeNull();
  });

  it("totals lines and derives the cost from an edited total", () => {
    expect(invoiceTotal([line("2", "10.5"), line("3", "1")])).toBe(24);
    expect(costFromTotal("4", "10")).toBe("2.5");
    expect(costFromTotal("0", "10")).toBe("");
  });

  it("blocks a non-positive quantity and a negative cost but allows cost zero in a draft", () => {
    expect(lineError(line("0", "5"))).toMatch("الكمية");
    expect(lineError(line("2", "-1"))).toMatch("تكلفة");
    expect(lineError(line("2", "0"))).toBe("");
    expect(lineError(line("2", ""))).toBe("");
  });

  it("warns when the sale price is below the cost", () => {
    expect(priceWarning(line("1", "12"))).toMatch("أقل");
    expect(priceWarning(line("1", "8"))).toBe("");
  });

  it("matches suppliers without duplicates by spelling", () => {
    const suppliers = ["مؤسسة الأمل", "شركة النور"];
    expect(supplierKey(" مؤسسه  الامل ")).toBe(supplierKey("مؤسسة الأمل"));
    expect(exactSupplier(suppliers, "مؤسسه الامل")).toBe("مؤسسة الأمل");
    expect(exactSupplier(suppliers, "تاجر جديد")).toBeNull();
    expect(matchSuppliers(suppliers, "النو")).toEqual(["شركة النور"]);
  });
});

describe("supplier balance filters", () => {
  const entry = (patch: Partial<LedgerEntry>): LedgerEntry => ({
    entryId: patch.entryId ?? "e",
    entryType: "Invoice",
    amount: 100,
    balance: 100,
    invoiceId: null,
    invoiceNumber: null,
    supplierInvoiceNumber: null,
    paymentMethod: null,
    entryDate: "2026-12-05",
    createdByName: null,
    createdAt: "2026-12-05T10:00:00Z",
    branchName: null,
    ...patch,
  });
  const entries = [
    entry({ entryId: "a", entryType: "Invoice", invoiceNumber: 15, supplierInvoiceNumber: "4581", entryDate: "2026-12-01" }),
    entry({ entryId: "b", entryType: "Payment", amount: -50, entryDate: "2026-12-03" }),
    entry({ entryId: "c", entryType: "InvoiceReversal", amount: -100, invoiceNumber: 15, entryDate: "2026-12-04T00:00:00" }),
    entry({ entryId: "d", entryType: "OpeningBalance", amount: 30, entryDate: "2026-11-01" }),
  ];
  const ids = (list: LedgerEntry[]) => list.map((item) => item.entryId).join("");

  it("keeps everything without filters", () => {
    expect(ledgerFiltersActive(EMPTY_LEDGER_FILTERS)).toBe(false);
    expect(ids(filterLedger(entries, EMPTY_LEDGER_FILTERS))).toBe("abcd");
  });

  it("filters by inclusive date range", () => {
    expect(ids(filterLedger(entries, { ...EMPTY_LEDGER_FILTERS, from: "2026-12-01", to: "2026-12-03" }))).toBe("ab");
    expect(ids(filterLedger(entries, { ...EMPTY_LEDGER_FILTERS, to: "2026-12-04" }))).toBe("abcd");
  });

  it("filters payments by method and an optional cheque number", () => {
    const pay = (id: string, method: string, cheque: string | null) => entry({
      entryId: id, entryType: "Payment", amount: -10,
      payment: { paymentId: id, method, bankName: null, chequeNumber: cheque, dueDate: null, receiverName: null, status: "Active", reverseReason: null, invoices: [] },
    });
    const list = [...entries, pay("x", "Cash", null), pay("y", "Cheque", "1002"), pay("z", "Cheque", "1003"), pay("w", "ExternalCheque", "A-7"), pay("v", "Prepaid", null)];
    expect(ids(filterLedger(list, { ...EMPTY_LEDGER_FILTERS, method: "Cash" }))).toBe("xv");
    expect(ids(filterLedger(list, { ...EMPTY_LEDGER_FILTERS, method: "Cheque" }))).toBe("yz");
    expect(ids(filterLedger(list, { ...EMPTY_LEDGER_FILTERS, method: "Cheque", cheque: "١٠٠٣" }))).toBe("z");
    expect(ids(filterLedger(list, { ...EMPTY_LEDGER_FILTERS, method: "ExternalCheque" }))).toBe("w");
    expect(ledgerFiltersActive({ ...EMPTY_LEDGER_FILTERS, method: "Cash" })).toBe(true);
  });

  it("filters by entry kind", () => {
    expect(ids(filterLedger(entries, { ...EMPTY_LEDGER_FILTERS, kind: "invoices" }))).toBe("ac");
    expect(ids(filterLedger(entries, { ...EMPTY_LEDGER_FILTERS, kind: "payments" }))).toBe("b");
    expect(ids(filterLedger(entries, { ...EMPTY_LEDGER_FILTERS, kind: "opening" }))).toBe("d");
  });

  it("matches our invoice number or the supplier's, Arabic digits included", () => {
    expect(ids(filterLedger(entries, { ...EMPTY_LEDGER_FILTERS, invoice: "15" }))).toBe("ac");
    expect(ids(filterLedger(entries, { ...EMPTY_LEDGER_FILTERS, invoice: "٤٥٨١" }))).toBe("a");
    expect(ids(filterLedger(entries, { ...EMPTY_LEDGER_FILTERS, invoice: "1" }))).toBe("");
    expect(ledgerFiltersActive({ ...EMPTY_LEDGER_FILTERS, invoice: " 15 " })).toBe(true);
  });

  it("shows the payments that covered the invoice with it", () => {
    const payment = (paymentId: string, invoices: { number: number; theirs: string | null }[]) => ({
      paymentId,
      method: "Cheque",
      bankName: "بنك فلسطين",
      chequeNumber: "1045",
      dueDate: "2027-01-15",
      receiverName: null,
      status: "Active" as const,
      reverseReason: null,
      invoices: invoices.map((line, index) => ({ invoiceId: `i${index}`, invoiceNumber: line.number, supplierInvoiceNumber: line.theirs, amount: 25 })),
    });
    const withPayments = [
      ...entries,
      entry({ entryId: "p", entryType: "Payment", amount: -50, payment: payment("x", [{ number: 15, theirs: "4581" }, { number: 16, theirs: null }]) }),
      entry({ entryId: "r", entryType: "PaymentReversal", amount: 50, payment: payment("x", [{ number: 15, theirs: "4581" }, { number: 16, theirs: null }]) }),
      entry({ entryId: "q", entryType: "Payment", amount: -20, payment: payment("y", [{ number: 17, theirs: null }]) }),
    ];
    expect(ids(filterLedger(withPayments, { ...EMPTY_LEDGER_FILTERS, invoice: "15" }))).toBe("acpr");
    expect(ids(filterLedger(withPayments, { ...EMPTY_LEDGER_FILTERS, invoice: "٤٥٨١" }))).toBe("apr");
    expect(ids(filterLedger(withPayments, { ...EMPTY_LEDGER_FILTERS, invoice: "16" }))).toBe("pr");
    expect(ids(filterLedger(withPayments, { ...EMPTY_LEDGER_FILTERS, invoice: "16", kind: "invoices" }))).toBe("");
  });
});

describe("balanceBefore", () => {
  const entry = (invoiceId: string | null, entryType: "Invoice" | "InvoiceReversal" | "Payment", amount: number) =>
    ({ entryId: `${invoiceId}-${entryType}-${amount}`, entryType, amount, balance: 0, invoiceId, invoiceNumber: null, supplierInvoiceNumber: null,
      paymentMethod: null, entryDate: "2026-12-01", createdByName: null, createdAt: "2026-12-01T00:00:00Z", branchName: null });

  it("adds what has not reached central yet and leaves out this invoice's own entries", () => {
    const data = {
      balance: 900,
      pendingTotal: 70,
      entries: [entry("a", "Invoice", 500), entry("me", "Invoice", 300), entry("me", "InvoiceReversal", -300), entry("me", "Invoice", 400), entry(null, "Payment", -200)],
      pending: [{ invoiceId: "b", invoiceNumber: 9, amount: 70, entryDate: "2026-12-02", createdAt: "2026-12-02T00:00:00Z", error: null }],
    };
    expect(balanceBefore(data, null)).toBe(970);
    expect(balanceBefore(data, "me")).toBe(570);
    expect(balanceBefore(data, "b")).toBe(900);
  });

  it("treats a missing ledger as zero", () => {
    expect(balanceBefore({ balance: undefined as unknown as number, pendingTotal: 0, entries: undefined as never, pending: undefined as never }, "x")).toBe(0);
  });
});
