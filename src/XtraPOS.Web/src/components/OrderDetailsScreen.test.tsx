import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { OrderDetailsScreen, toReceipt } from "./OrderDetailsScreen";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const session = {
  deviceId: "d1", businessId: "b", branchId: "br", stationId: "s", deviceName: "صندوق 1", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "Labtop", branchType: "Retail", stationName: "كاونتر 1", stationNumber: 1,
} as DeviceSession;

const sale = {
  saleNumber: "1001", customerName: "سعاد", customerNumber: "55", branchName: "الفرع الأول", cashier: "أمين", when: "2026-12-19T10:00:00Z",
  subtotal: 12, discount: 2, total: 10, immediate: 10, deferred: 0,
  lines: [{ number: 1, itemNumber: "77", name: "سكر", quantity: 2, unitPrice: 6, discount: 2, total: 10 }],
};

describe("OrderDetailsScreen receipt", () => {
  it("prints the receipt straight to the device printer without the print dialog", async () => {
    const calls: Array<{ url: string; body?: string }> = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      calls.push({ url, body: init?.body as string | undefined });
      if (url.includes("/api/device-settings/current")) return Promise.resolve({ ok: true, status: 200, json: async () => ({ settings: [] }) });
      return Promise.resolve({ ok: true, status: 200, json: async () => ({ ok: true, message: "" }) });
    }));
    const dialog = vi.fn();
    vi.stubGlobal("print", dialog);

    render(<OrderDetailsScreen session={session} title="تفاصيل الفاتورة" document={sale} onClose={() => {}} />);
    fireEvent.click(screen.getByRole("button", { name: /طباعة وصل/ }));
    expect(await screen.findByText("أُرسل الوصل إلى الطابعة.")).toBeTruthy();
    const printed = calls.find((call) => call.url === "/api/local-printer/print-receipt");
    expect(printed).toBeTruthy();
    const body = JSON.parse(printed!.body!);
    expect(body.saleNumber).toBe(1001);
    expect(body.lines[0]).toEqual({ name: "سكر", quantity: "2", unitPrice: "6.00", total: "10.00" });
    expect(dialog).not.toHaveBeenCalled();
  });

  it("builds receipt data with cash and deferred parts", () => {
    const data = toReceipt({ ...sale, immediate: 4, deferred: 6 }, session);
    expect(data.businessName).toBe("المتجر");
    expect(data.branchName).toBe("الفرع الأول");
    expect(data.payments.map((payment) => [payment.method, payment.amount])).toEqual([["Cash", "4.00"], ["Credit", "6.00"]]);
    expect(data.total).toBe("10.00");
  });
});
