import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { CashDrawerReviewScreen, reviewChoices } from "./CashDrawerReviewScreen";

describe("cash drawer review choices", () => {
  it("lists each branch name and each point once", () => {
    const choices = reviewChoices({
      branches: [
        { id: "b1", name: "شمس" },
        { id: "b2", name: "شمس" },
        { id: "b3", name: "قمر" },
      ],
      stations: [
        { id: "s1", branchId: "b1", stationNumber: 1, name: "كاونتر" },
        { id: "s2", branchId: "b2", stationNumber: 1, name: "كاونتر" },
        { id: "s3", branchId: "b1", stationNumber: 2, name: "كاونتر" },
      ],
      users: [],
    }, "");

    expect(choices.branches.map((branch) => branch.name)).toEqual(["شمس", "قمر"]);
    expect(choices.stations.map((station) => `${station.stationNumber}-${station.name}`)).toEqual(["1-كاونتر", "2-كاونتر"]);
  });
});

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

describe("cash drawer review display", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("shows the second count beside the summary and keeps the keypad", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: true, addEventListener() {}, removeEventListener() {} }));
    const line = { displayName: "شيكل", unitValue: 1, quantity: 4, lineAmount: 4 };
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (String(url).includes("/reviews/count-2")) {
        return Promise.resolve({
          ok: true,
          json: async () => ({
            count: { countId: "count-2", countedAt: "2026-11-20T10:00:00Z", cashier: "أحمد", branchName: "شمس", stationNumber: 1, stationName: "كاونتر", attempt: 2, countedAmount: 10, difference: -2, status: "Shortage", justification: "نقص الصندوق", final: true, decision: null, decisionNote: null, supervisorName: null, decidedAt: null, lines: [line] },
            firstAttempt: { countId: "count-1", countedAt: "2026-11-20T09:00:00Z", cashier: "أحمد", branchName: "شمس", stationNumber: 1, stationName: "كاونتر", attempt: 1, countedAmount: 8, difference: -4, status: "Shortage", justification: null, final: false, decision: null, decisionNote: null, supervisorName: null, decidedAt: null, lines: [{ ...line, quantity: 2, lineAmount: 2 }] },
          }),
        });
      }
      return Promise.resolve({
        ok: true,
        json: async () => ({
          total: 1,
          shortageTotal: 2,
          lines: [{ countId: "count-2", countedAt: "2026-11-20T10:00:00Z", cashier: "أحمد", branchName: "شمس", stationNumber: 1, stationName: "كاونتر", attempt: 2, countedAmount: 10, difference: -2, status: "Shortage", justification: "نقص الصندوق", final: true, decision: null }],
          options: { branches: [], stations: [], users: [] },
        }),
      });
    }));

    const { container } = render(<CashDrawerReviewScreen session={session} onBack={() => undefined} />);
    const quantities = () => [...container.querySelectorAll(".drawer-view-grid b")].map((cell) => cell.textContent);
    fireEvent.click(await screen.findByRole("button", { name: "عرض" }));
    const first = await screen.findByRole("tab", { name: "فئات العد الأول" });
    const second = screen.getByRole("tab", { name: "فئات العد الثاني" });
    expect(screen.getByLabelText("لوحة المفاتيح")).toBeTruthy();
    expect(screen.getByText("عرض جرد الموظف")).toBeTruthy();
    expect(second.getAttribute("aria-selected")).toBe("true");
    expect(first.getAttribute("aria-selected")).toBe("false");
    expect(quantities()).toEqual(["4"]);
    fireEvent.click(first);
    expect(first.getAttribute("aria-selected")).toBe("true");
    expect(second.getAttribute("aria-selected")).toBe("false");
    expect(quantities()).toEqual(["2"]);
  });

  it("shows only the first count tab when there is one count", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: true, addEventListener() {}, removeEventListener() {} }));
    const only = { countId: "count-1", countedAt: "2026-11-20T09:00:00Z", cashier: "أحمد", branchName: "شمس", stationNumber: 1, stationName: "كاونتر", attempt: 1, countedAmount: 8, difference: 0, status: "Matched", justification: null, final: true, decision: null, decisionNote: null, supervisorName: null, decidedAt: null, lines: [{ displayName: "شيكل", unitValue: 1, quantity: 8, lineAmount: 8 }] };
    vi.stubGlobal("fetch", vi.fn((url: string) => Promise.resolve({
      ok: true,
      json: async () => String(url).includes("/reviews/count-1")
        ? { count: only, firstAttempt: null }
        : { total: 1, shortageTotal: 0, lines: [{ ...only }], options: { branches: [], stations: [], users: [] } },
    })));

    render(<CashDrawerReviewScreen session={session} onBack={() => undefined} />);
    fireEvent.click(await screen.findByRole("button", { name: "عرض" }));
    const tab = await screen.findByRole("tab", { name: "فئات العد الأول" });
    expect(tab.getAttribute("aria-selected")).toBe("true");
    expect(screen.queryByRole("tab", { name: "فئات العد الثاني" })).toBeNull();
  });

  it("shift receive/end counts show their type and open the shift report from the list", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const urls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      urls.push(String(url));
      if (String(url).includes("/shift-report")) {
        return Promise.resolve({
          ok: true,
          json: async () => ({
            countId: "end", countType: "ShiftEnd", countTypeLabel: "إنهاء شيفت", cashier: "أحمد", branchName: "شمس", stationNumber: 1, stationName: "كاونتر",
            countedAt: "2026-12-16T18:00:00", attempt: 1, counted: 500, cardAmount: 0, deferredAmount: 0, expected: 500, difference: 0, status: "Matched",
            justification: null, decision: null, startType: "ShiftReceive", startAt: "2026-12-16T10:00:00", startCashier: "سليم", openingAmount: 200,
            salesCount: 3, cashSales: 300, cardSales: 0, creditSales: 0, otherSales: 0, totalSales: 300, collections: 0, expenses: 0, budgets: 0,
            transfersIn: 0, transfersOut: 0, periodicCounts: [], periodicShortage: 0, periodicSurplus: 0,
          }),
        });
      }
      return Promise.resolve({
        ok: true,
        json: async () => ({
          total: 2,
          shortageTotal: 0,
          lines: [
            { countId: "end", countedAt: "2026-12-16T18:00:00", cashier: "أحمد", branchName: "شمس", stationNumber: 1, stationName: "كاونتر", attempt: 1, countedAmount: 500, difference: 0, status: "Matched", justification: null, final: true, decision: null, countType: "ShiftEnd" },
            { countId: "p", countedAt: "2026-12-16T14:00:00", cashier: "أحمد", branchName: "شمس", stationNumber: 1, stationName: "كاونتر", attempt: 1, countedAmount: 300, difference: 0, status: "Matched", justification: null, final: true, decision: null, countType: "Periodic" },
          ],
          options: { branches: [], stations: [], users: [] },
        }),
      });
    }));

    render(<CashDrawerReviewScreen session={session} onBack={() => undefined} />);
    await screen.findAllByRole("button", { name: "تقرير" });
    const rows = screen.getAllByRole("row").slice(1).map((row) => row.querySelectorAll("td")[1].textContent);
    expect(rows).toEqual(["إنهاء شيفتتقرير", "جرد طبيعي دوري"]);
    const reports = screen.getAllByRole("button", { name: "تقرير" });
    expect(reports).toHaveLength(1);
    fireEvent.click(reports[0]);
    const dialog = await screen.findByRole("dialog", { name: "تقرير الشيفت" });
    expect(await screen.findByText("قيمة الجرار عند الاستلام")).toBeTruthy();
    expect(dialog.textContent).toContain("₪ 200.00");
    expect(urls).toContain("/api/cash-drawer/counts/end/shift-report");
    expect(screen.getByRole("button", { name: "طباعة التقرير" })).toBeTruthy();
  });

  it("filters by the first or second count and clears it", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const urls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      urls.push(String(url));
      return Promise.resolve({ ok: true, json: async () => ({ total: 0, shortageTotal: 0, lines: [], options: { branches: [], stations: [], users: [] } }) });
    }));

    render(<CashDrawerReviewScreen session={session} onBack={() => undefined} />);
    await screen.findByText("لا توجد عمليات جرد.");
    const attempt = screen.getByLabelText("المحاولة") as HTMLSelectElement;
    expect([...attempt.options].map((option) => option.text)).toEqual(["الكل", "الأول", "الثاني"]);
    expect(urls.at(-1)).not.toContain("attempt=");
    for (const value of ["1", "2"]) {
      fireEvent.change(attempt, { target: { value } });
      fireEvent.click(screen.getByRole("button", { name: "تحديث" }));
      expect(urls.at(-1)).toContain(`attempt=${value}`);
    }
    fireEvent.click(screen.getByRole("button", { name: "إلغاء الفلاتر" }));
    expect(attempt.value).toBe("");
    fireEvent.click(screen.getByRole("button", { name: "تحديث" }));
    expect(urls.at(-1)).not.toContain("attempt=");
  });
});
