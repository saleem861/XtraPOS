import { afterEach, describe, expect, it, vi } from "vitest";
import { CASH_DRAWER_MODE, RECEIPT_PAPER_WIDTH, RECEIPT_PRINT_ALWAYS, RECEIPT_PRINTER_ENABLED, type DeviceSettingValue } from "../api/deviceSettings";
import { buildReceiptHtml, describeBehavior, drawerButtonAction, DRAWER_KICK, kickCashDrawer, readReceiptConfig, saleAction, type ReceiptPrinterConfig } from "./receiptPrinter";

function setting(key: string, value: boolean | string): DeviceSettingValue {
  return { key, label: key, kind: typeof value === "boolean" ? "boolean" : "choice", value, isDefault: false, updatedAtUtc: null, updatedByName: null, source: null };
}

const config = (overrides: Partial<ReceiptPrinterConfig>): ReceiptPrinterConfig => ({ enabled: true, printAlways: false, paperWidth: "80", drawerMode: "printer", ...overrides });

afterEach(() => vi.unstubAllGlobals());

describe("receipt printer algorithm", () => {
  it("reads saved values and falls back to safe defaults", () => {
    expect(readReceiptConfig(undefined)).toEqual({ enabled: false, printAlways: false, paperWidth: "80", drawerMode: "printer" });
    expect(readReceiptConfig([
      setting(RECEIPT_PRINTER_ENABLED, true),
      setting(RECEIPT_PRINT_ALWAYS, true),
      setting(RECEIPT_PAPER_WIDTH, "58"),
      setting(CASH_DRAWER_MODE, "serial"),
    ])).toEqual({ enabled: true, printAlways: true, paperWidth: "58", drawerMode: "serial" });
    expect(readReceiptConfig([setting(RECEIPT_PAPER_WIDTH, "110"), setting(CASH_DRAWER_MODE, "x")]))
      .toEqual(expect.objectContaining({ paperWidth: "80", drawerMode: "printer" }));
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
    const result = await kickCashDrawer();
    expect(result.ok).toBe(true);
    expect(written).toEqual([DRAWER_KICK]);
    expect(port.close).toHaveBeenCalled();
  });

  it("explains when no port is linked or the browser lacks support", async () => {
    vi.stubGlobal("navigator", { serial: { getPorts: async () => [], requestPort: async () => { throw new Error(); } } });
    expect((await kickCashDrawer()).ok).toBe(false);
    vi.stubGlobal("navigator", {});
    expect((await kickCashDrawer()).message).toContain("لا يدعم");
  });
});
