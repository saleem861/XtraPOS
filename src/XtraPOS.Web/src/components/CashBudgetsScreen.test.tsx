import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { CashBudgetsScreen, budgetProblem } from "./CashBudgetsScreen";
import { CashDrawerScreen } from "./CashDrawerScreen";

const session = {
  deviceId: "device",
  businessId: "business",
  branchId: "branch",
  stationId: "station",
  deviceName: "صندوق",
  deviceType: "POS",
  deviceToken: "token",
  registeredAt: "2026-11-20T00:00:00Z",
  businessName: "المحل",
  branchName: "الفرع",
  branchType: "Retail",
  stationName: "الصندوق",
  stationNumber: 1,
} as DeviceSession;

const denomination = { denominationId: "coin", unitValue: 10, displayName: "عشرة", sortOrder: 1 };

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("cash drawer budget (ميزانية)", () => {
  it("validates the budget amount", () => {
    expect(budgetProblem("")).toBe("أدخل مبلغ الميزانية.");
    expect(budgetProblem("-1")).toBe("أدخل مبلغ الميزانية.");
    expect(budgetProblem("300")).toBeNull();
    expect(budgetProblem("", "120")).toBeNull();
    expect(budgetProblem("", "")).toBe("أدخل مبلغ الميزانية.");
  });

  it("the count screen has no transfer, expense or budget buttons; the budget card opens its screen directly", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({
      ok: true,
      json: async () => ({ shiftOpen: true, denominations: [denomination], expensesEnabled: true, budgetsEnabled: true, transfers: { enabled: true, incoming: 1 } }),
    })));
    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    await screen.findByLabelText("كمية عشرة");
    for (const name of ["ميزانية", "نفقات", "تحويل", "استقبال"]) expect(screen.queryByRole("button", { name })).toBeNull();
    cleanup();

    const onBack = vi.fn();
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, json: async () => ({ destinations: [], budgets: [] }) })));
    render(<CashDrawerScreen session={session} start="budget" onBack={onBack} />);
    expect(screen.queryByLabelText("كمية عشرة")).toBeNull();
  });

  it("saves a budget to the default destination and lets the manager audit a row", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const rows = [
      { budgetId: "b1", destination: "البنك", amount: 400, note: null, userName: "أحمد", paidAt: "2026-12-14T08:00:00Z", approved: false, approvedBy: null },
    ];
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (init?.method === "POST" && String(url).endsWith("/approve")) {
        rows[0] = { ...rows[0], approved: true, approvedBy: "المدير" };
        return Promise.resolve({ ok: true, json: async () => ({ budgetId: "b1", approved: true }) });
      }
      if (init?.method === "POST") {
        return Promise.resolve({ ok: true, json: async () => ({ budgetId: "b2", duplicate: false }) });
      }
      return Promise.resolve({
        ok: true,
        json: async () => ({
          destinations: [{ destinationId: "bank", name: "البنك", isDefault: true }, { destinationId: "flat", name: "الشقة", isDefault: false }],
          budgets: rows.map((row) => ({ ...row })),
          canApprove: true,
        }),
      });
    });
    vi.stubGlobal("fetch", fetchMock);

    render(<CashBudgetsScreen session={session} desktop={false} onBack={() => undefined} />);
    const bank = await screen.findByRole("radio", { name: "البنك" });
    expect(bank.getAttribute("aria-checked")).toBe("true");
    fireEvent.change(screen.getByLabelText("مبلغ الميزانية"), { target: { value: "250" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ الميزانية" }));
    expect((await screen.findByRole("status")).textContent).toContain("البنك");
    const body = JSON.parse(String(fetchMock.mock.calls.find((call) => call[1]?.method === "POST")![1]!.body));
    expect(body.destinationId).toBe("bank");
    expect(body.amount).toBe(250);
    expect(body.receiptsAmount).toBe(0);

    fireEvent.click(screen.getByRole("button", { name: "تدقيق" }));
    await vi.waitFor(() => expect(screen.queryByRole("button", { name: "تدقيق" })).toBeNull());
    expect(screen.getByText(/مدققة/)).toBeTruthy();
  });

  it("records the receipts part of a budget apart from the cash", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const fetchMock = vi.fn((_url: string, init?: RequestInit) => {
      if (init?.method === "POST") return Promise.resolve({ ok: true, json: async () => ({ budgetId: "b3", duplicate: false }) });
      return Promise.resolve({
        ok: true,
        json: async () => ({
          destinations: [{ destinationId: "bank", name: "البنك", isDefault: true }],
          budgets: [{ budgetId: "b0", destination: "البنك", amount: 1250, receiptsAmount: 1250, note: null, userName: "طارق", paidAt: "2026-12-20T08:00:00Z", approved: false, approvedBy: null }],
          canApprove: false,
        }),
      });
    });
    vi.stubGlobal("fetch", fetchMock);

    render(<CashBudgetsScreen session={session} desktop={false} onBack={() => undefined} />);
    expect(await screen.findByText(/منها وصولات ₪ 1,250.00/)).toBeTruthy();
    fireEvent.change(screen.getByLabelText("وصولات الميزانية"), { target: { value: "300" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ الميزانية" }));
    expect((await screen.findByRole("status")).textContent).toContain("وصولات ₪ 300.00");
    const body = JSON.parse(String(fetchMock.mock.calls.find((call) => call[1]?.method === "POST")![1]!.body));
    expect(body).toMatchObject({ amount: 0, receiptsAmount: 300 });
  });
});
