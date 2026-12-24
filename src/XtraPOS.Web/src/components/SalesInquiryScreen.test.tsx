import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { resetPhoneUi } from "../centralHost/mobile";
import type { DeviceSession } from "../types/setup";
import { SalesInquiryScreen } from "./SalesInquiryScreen";

const session = {
  deviceId: "d1", businessId: "b", branchId: "br", stationId: "s", deviceName: "صندوق 1", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "الفرع", branchType: "Retail", stationName: "كاونتر 1", stationNumber: 1,
} as DeviceSession;

let calls: URL[] = [];

function stubSales(seeEarns: boolean) {
  vi.stubGlobal("fetch", vi.fn((url: string) => {
    calls.push(new URL(url, "http://local"));
    const line = {
      saleId: "s1", saleNumber: 7, itemNumber: "10", itemName: "تفاح", quantity: 1, originalPrice: 5, customerPrice: 5, executedPrice: 5, total: 5,
      completedAt: "2026-12-05T08:00:00Z", customerName: null, customerNumber: null, cashier: "أمين", stationNumber: 1, modified: false,
    };
    const body = { total: 120, salesTotal: 5, earnTotal: null, seeEarns, lines: [line], options: { stations: [], users: [], classes: [], branches: [] } };
    return Promise.resolve({ ok: true, status: 200, json: async () => body, blob: async () => new Blob(), headers: new Headers() });
  }));
}

const last = () => calls[calls.length - 1].searchParams;

beforeEach(() => {
  calls = [];
  vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
});

afterEach(() => {
  cleanup();
  resetPhoneUi();
  vi.unstubAllGlobals();
});

describe("SalesInquiryScreen sorting", () => {
  it("sorts by the header, flips on the second click and returns to the first page", async () => {
    stubSales(false);
    render(<SalesInquiryScreen session={session} onBack={() => {}} />);
    await screen.findByText("تفاح");
    expect(last().has("sortBy")).toBe(false);
    expect(screen.getByRole("columnheader", { name: "التاريخ والوقت" }).getAttribute("aria-sort")).toBe("descending");
    expect(screen.queryByRole("columnheader", { name: "ربح الكمية" })).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "التالي" }));
    await waitFor(() => expect(last().get("skip")).toBe("50"));

    const total = screen.getByRole("columnheader", { name: "الإجمالي" });
    fireEvent.click(within(total).getByRole("button"));
    await waitFor(() => expect(last().get("sortBy")).toBe("total"));
    expect(last().get("sortDescending")).toBe("false");
    expect(last().get("skip")).toBe("0");
    expect(total.getAttribute("aria-sort")).toBe("ascending");

    fireEvent.click(within(total).getByRole("button"));
    await waitFor(() => expect(last().get("sortDescending")).toBe("true"));
    expect(total.getAttribute("aria-sort")).toBe("descending");
  });

  it("offers the same sorting above the table on the phone", async () => {
    resetPhoneUi(true);
    stubSales(true);
    render(<SalesInquiryScreen session={session} onBack={() => {}} />);
    await screen.findByText("تفاح");
    fireEvent.change(screen.getByLabelText("ترتيب حسب"), { target: { value: "earn" } });
    await waitFor(() => expect(last().get("sortBy")).toBe("earn"));
    expect(last().get("sortDescending")).toBe("true");
    fireEvent.click(screen.getByRole("button", { name: "تنازلي" }));
    await waitFor(() => expect(last().get("sortDescending")).toBe("false"));
  });
});
