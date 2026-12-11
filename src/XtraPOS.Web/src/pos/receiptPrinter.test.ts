import { afterEach, describe, expect, it, vi } from "vitest";
import { CASH_DRAWER_MODE, RECEIPT_PAPER_WIDTH, RECEIPT_PRINT_ALWAYS, RECEIPT_PRINTER_ENABLED, type DeviceSettingValue } from "../api/deviceSettings";
import type { DeviceSession } from "../types/setup";
import { buildReceiptHtml, describeBehavior, drawerButtonAction, DRAWER_KICK, isNoCutNoFeed, kickCashDrawer, kickSerialDrawer, listLocalPrinters, pickLocalPrinter, printReceipt, readReceiptConfig, saleAction, type ReceiptData, type ReceiptPrinterConfig } from "./receiptPrinter";

const session = { deviceId: "d1", deviceToken: "t" } as DeviceSession;

function setting(key: string, value: boolean | string): DeviceSettingValue {
  return { key, label: key, kind: typeof value === "boolean" ? "boolean" : "choice", value, isDefault: false, updatedAtUtc: null, updatedByName: null, source: null };
}

const config = (overrides: Partial<ReceiptPrinterConfig>): ReceiptPrinterConfig => ({ enabled: true, printAlways: false, paperWidth: "80", drawerMode: "printer", drawerPrinter: "", drawerPaperSource: "", receiptPaperSource: "", ...overrides });

afterEach(() => vi.unstubAllGlobals());

describe("receipt printer algorithm", () => {
  it("reads saved values and falls back to safe defaults", () => {
    expect(readReceiptConfig(undefined)).toEqual({ enabled: false, printAlways: false, paperWidth: "80", drawerMode: "rawKick", drawerPrinter: "", drawerPaperSource: "", receiptPaperSource: "" });
    expect(readReceiptConfig([
      setting(RECEIPT_PRINTER_ENABLED, true),
      setting(RECEIPT_PRINT_ALWAYS, true),
      setting(RECEIPT_PAPER_WIDTH, "58"),
      setting(CASH_DRAWER_MODE, "serial"),
    ])).toEqual(expect.objectContaining({ enabled: true, printAlways: true, paperWidth: "58", drawerMode: "serial" }));
    expect(readReceiptConfig([setting(RECEIPT_PAPER_WIDTH, "110"), setting(CASH_DRAWER_MODE, "x")]))
      .toEqual(expect.objectContaining({ paperWidth: "80", drawerMode: "rawKick" }));
  });

  it("does nothing at sale time without a printer", () => {
    expect(saleAction(config({ enabled: false, printAlways: true, drawerMode: "serial" }))).toEqual({ print: false, kickDrawer: false });
    expect(drawerButtonAction(config({ enabled: false, drawerMode: "serial" }))).toEqual({ print: false, kickDrawer: false });
  });

  it("prints every receipt when always-print is on", () => {
    expect(saleAction(config({ printAlways: true }))).toEqual({ print: true, kickDrawer: false });
    expect(saleAction(config({ printAlways: true, drawerMode: "serial" }))).toEqual({ print: true, kickDrawer: true });
  });

  it("only opens the drawer when always-print is off", () => {
    expect(saleAction(config({ drawerMode: "serial" }))).toEqual({ print: false, kickDrawer: true });
    expect(saleAction(config({ drawerMode: "none" }))).toEqual({ print: false, kickDrawer: false });
    expect(drawerButtonAction(config({ drawerMode: "serial" }))).toEqual({ print: false, kickDrawer: true });
  });

  it("sends the legacy empty print job to open the drawer without a receipt", () => {
    expect(saleAction(config({ drawerMode: "emptyPrint" }))).toEqual({ print: false, kickDrawer: true });
    expect(saleAction(config({ drawerMode: "emptyPrint", printAlways: true }))).toEqual({ print: true, kickDrawer: false });
    expect(drawerButtonAction(config({ drawerMode: "emptyPrint" }))).toEqual({ print: false, kickDrawer: true });
    expect(describeBehavior(config({ drawerMode: "emptyPrint" }))[0]).toContain("أمر طباعة فارغ");
  });

  it("explains the behaviour in plain words", () => {
    expect(describeBehavior(config({ enabled: false }))[0]).toContain("لا يُطبع وصل ولا يُفتح الدرج");
    expect(describeBehavior(config({ printAlways: true, paperWidth: "58" }))[0]).toContain("58 ملم");
    expect(describeBehavior(config({ drawerMode: "serial" }))[0]).toContain("يُفتح الدرج فقط");
  });
});

describe("receipt document", () => {
  it("sizes the page to the paper and escapes text", () => {
    const html = buildReceiptHtml({
      businessName: "متجر <ب>",
      branchName: "فرع",
      cashierName: "كاشير",
      saleNumber: 12,
      when: new Date("2026-12-09T10:00:00Z"),
      customerName: null,
      lines: [{ name: "خبز", quantity: "2", unitPrice: "3.00", total: "6.00" }],
      discountTotal: "0",
      total: "6.00",
      payments: [{ method: "Cash", amount: "6.00", tenderedAmount: "10.00", changeAmount: "4.00" }],
    }, "58");
    expect(html).toContain("size: 58mm auto");
    expect(html).toContain("متجر &lt;ب&gt;");
    expect(html).toContain("الباقي");
    expect(html).toContain("12");
  });
});

describe("cash drawer kick", () => {
  it("sends the ESC/POS pulse to the linked port", async () => {
    const written: Uint8Array[] = [];
    const port = {
      open: vi.fn(async () => undefined),
      close: vi.fn(async () => undefined),
      writable: { getWriter: () => ({ write: async (data: Uint8Array) => { written.push(data); }, releaseLock: () => undefined }) },
    };
    vi.stubGlobal("navigator", { serial: { getPorts: async () => [port], requestPort: async () => port } });
    const result = await kickCashDrawer(session, config({ drawerMode: "serial" }));
    expect(result.ok).toBe(true);
    expect(written).toEqual([DRAWER_KICK]);
    expect(port.close).toHaveBeenCalled();
  });

  it("explains when no port is linked or the browser lacks support", async () => {
    vi.stubGlobal("navigator", { serial: { getPorts: async () => [], requestPort: async () => { throw new Error(); } } });
    expect((await kickSerialDrawer()).ok).toBe(false);
    vi.stubGlobal("navigator", {});
    expect((await kickSerialDrawer()).message).toContain("لا يدعم");
  });

  it("asks the branch agent for the empty print job with the saved printer and paper source", async () => {
    const calls: { url: string; body: unknown }[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      calls.push({ url, body: init?.body ? JSON.parse(String(init.body)) : null });
      return { ok: true, status: 200, json: async () => ({ ok: true, message: "تم إرسال أمر الطباعة الفارغ لفتح الدرج." }) };
    }));
    const result = await kickCashDrawer(session, config({ drawerMode: "emptyPrint", drawerPrinter: "POS-80", drawerPaperSource: "Document[No Feed, No Cut]" }));
    expect(result.ok).toBe(true);
    expect(calls).toEqual([{ url: "/api/local-printer/open-drawer", body: { printerName: "POS-80", paperSource: "Document[No Feed, No Cut]", method: "emptyPrint" } }]);
  });

  it("sends the direct ESC/POS drawer command through the configured printer by default", async () => {
    const bodies: unknown[] = [];
    vi.stubGlobal("fetch", vi.fn(async (_url: string, init?: RequestInit) => {
      bodies.push(JSON.parse(String(init?.body)));
      return { ok: true, status: 200, json: async () => ({ ok: true, message: "تم." }) };
    }));
    expect(saleAction(config({ drawerMode: "rawKick" }))).toEqual({ print: false, kickDrawer: true });
    expect(saleAction(config({ drawerMode: "rawKick", printAlways: true }))).toEqual({ print: true, kickDrawer: true });
    expect((await kickCashDrawer(session, config({ drawerMode: "rawKick", drawerPrinter: "GP-U80300 Series" }))).ok).toBe(true);
    expect(bodies).toEqual([expect.objectContaining({ printerName: "GP-U80300 Series", method: "raw" })]);
  });

  it("reports when the branch agent is not reachable", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => { throw new Error("offline"); }));
    expect((await kickCashDrawer(session, config({ drawerMode: "emptyPrint" }))).ok).toBe(false);
    expect((await listLocalPrinters(session)).supported).toBe(false);
  });
});

const receipt: ReceiptData = {
  businessName: "متجر", branchName: "فرع", cashierName: "كاشير", saleNumber: 7, when: new Date("2026-12-11T10:00:00Z"),
  customerName: null, lines: [{ name: "خبز", quantity: "1", unitPrice: "3.00", total: "3.00" }], discountTotal: "0", total: "3.00", payments: [],
};

describe("direct receipt printing", () => {
  it("sends the receipt to the configured printer and paper source through the branch agent", async () => {
    const calls: { url: string; body: Record<string, unknown> }[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      calls.push({ url, body: JSON.parse(String(init?.body)) });
      return { ok: true, status: 200, json: async () => ({ ok: true, message: "أُرسل الوصل إلى الطابعة." }) };
    }));
    const result = await printReceipt(session, config({ drawerPrinter: "POS-80", receiptPaperSource: "Document[Cut]", paperWidth: "58" }), receipt);
    expect(result.ok).toBe(true);
    expect(calls[0].url).toBe("/api/local-printer/print-receipt");
    expect(calls[0].body).toEqual(expect.objectContaining({ printerName: "POS-80", paperSource: "Document[Cut]", paperWidth: "58", saleNumber: 7 }));
  });

  it("falls back to the browser when this computer has no branch agent", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: true, status: 200, json: async () => ({ ok: false, message: "x", unsupported: true }) })));
    const print = vi.fn();
    const append = vi.spyOn(document.body, "appendChild").mockImplementation((node) => {
      Object.defineProperty(node, "contentWindow", { value: { document: { open() {}, write() {}, close() {} }, focus() {}, print } });
      return node;
    });
    const result = await printReceipt(session, config({}), receipt);
    append.mockRestore();
    expect(result.ok).toBe(true);
    expect(print).toHaveBeenCalled();
  });

  it("picks the same printer as the branch agent when set to automatic", () => {
    const office = { name: "PDF", isDefault: true, paperSources: ["Auto"] };
    const pos = { name: "POS-80", isDefault: false, paperSources: ["Document[Cut]", "Document[NoFeed, NoCut]"] };
    expect(isNoCutNoFeed("Document[NoFeed, NoCut]")).toBe(true);
    expect(pickLocalPrinter([office, pos], "")?.name).toBe("POS-80");
    expect(pickLocalPrinter([office, pos], "pdf")?.name).toBe("PDF");
    expect(pickLocalPrinter([office], "")?.name).toBe("PDF");
  });

  it("marks a returned line and the cash paid back on the receipt", () => {
    const html = buildReceiptHtml({
      businessName: "متجر",
      branchName: "فرع",
      cashierName: "كاشير",
      saleNumber: 13,
      when: new Date("2026-12-11T10:00:00Z"),
      customerName: null,
      lines: [{ name: "خبز", quantity: "-2", unitPrice: "3.00", total: "-6.00" }],
      discountTotal: "0",
      total: "-6.00",
      payments: [{ method: "Cash", amount: "-6.00", tenderedAmount: "-6.00", changeAmount: "0" }],
    }, "80");
    expect(html).toContain("خبز (مرتجع)");
    expect(html).toContain("2 × 3.00");
    expect(html).toContain('<bdi dir="ltr">-6.00</bdi>');
    expect(html).toContain("مُرجع للزبون نقداً");
    expect(html).not.toContain("المستلم");
  });
});
