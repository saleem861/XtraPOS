import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { FixedCostsScreen, fixedCostProblem } from "./FixedCostsScreen";
import { ProfitLossScreen, money, resultTone, type ProfitLossReport } from "./ProfitLossScreen";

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

const report: ProfitLossReport = {
  from: "2026-12-01",
  to: "2026-12-10",
  days: 10,
  branchLabel: "كل الفروع",
  saleCount: 120,
  sales: 10000,
  costOfGoods: 8000,
  grossProfit: 2000,
  grossMarginPercent: 20,
  uncostedSales: 0,
  variableExpenses: 1000,
  fixedExpenses: 1972.6,
  totalExpenses: 2972.6,
  netProfit: -972.6,
  result: "خسارة",
  salesPerDay: 1000,
  expensesPerDay: 297.26,
  netPerDay: -97.26,
  breakEvenSalesPerDay: 1486.3,
  expenses: [{ name: "إيجار", kind: "ثابتة", amount: 1972.6, perDay: 197.26, basis: "6,000 شهري" },
    { name: "رواتب ويوميات", kind: "متغيرة", amount: 1000, perDay: 100, basis: "700 ÷ 7 أيام (من 2026-12-04 إلى 2026-12-10)" }],
  branchRows: [
    { branchId: "a", branchName: "Shop1", sales: 7000, grossProfit: 1500, expenses: 2000, net: -500 },
    { branchId: "b", branchName: "Shop2", sales: 3000, grossProfit: 500, expenses: 972.6, net: -472.6 },
  ],
  reasons: ["البيع اليومي 1,000 ₪ أقل من نقطة التعادل 1,486 ₪ في اليوم."],
  recommendation: "خسارة 973 ₪. ارفع البيع اليومي إلى 1,486 ₪ على الأقل.",
  actions: ["ابدأ ببند «إيجار» لأنه الأكبر (197 ₪ في اليوم)."],
  variableBasis: "المصاريف المتغيرة = المدفوع فعلياً من 2026-12-04 إلى 2026-12-10 ÷ 7 أيام.",
  notes: [],
};

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("profit and loss report", () => {
  it("formats money and tones", () => {
    expect(money(1486.3)).toBe("1,486");
    expect(money(null)).toBe("—");
    expect(resultTone("ربح")).toBe("is-profit");
    expect(resultTone("خسارة")).toBe("is-loss");
    expect(resultTone("تعادل")).toBe("is-even");
  });

  it("loads all branches by default and shows the result, reason and recommendation", async () => {
    const fetchMock = vi.fn((_url: string) => Promise.resolve({ ok: true, json: async () => ({ report, branches: [{ branchId: "a", branchName: "Shop1" }] }) }));
    vi.stubGlobal("fetch", fetchMock);
    render(<ProfitLossScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("خسارة ₪ 973")).toBeTruthy();
    expect(String(fetchMock.mock.calls[0][0])).not.toContain("branchId");
    const day = new Date().toLocaleDateString("en-CA", { timeZone: "Asia/Hebron" });
    expect((screen.getByLabelText("من تاريخ") as HTMLInputElement).value).toBe(day);
    expect((screen.getByLabelText("إلى تاريخ") as HTMLInputElement).value).toBe(day);
    expect(screen.getByText(report.recommendation)).toBeTruthy();
    expect(screen.getByText(report.reasons[0])).toBeTruthy();
    expect(screen.getByText("700 ÷ 7 أيام")).toBeTruthy();
    expect(screen.queryByText("6,000 شهري")).toBeNull();
    expect(screen.getByText(report.variableBasis!)).toBeTruthy();
    expect(screen.getByText("حسب الفرع")).toBeTruthy();
    expect((screen.getByLabelText("الفرع") as HTMLSelectElement).value).toBe("");

    fireEvent.change(screen.getByLabelText("الفرع"), { target: { value: "a" } });
    fireEvent.click(screen.getByRole("button", { name: "عرض التقرير" }));
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2));
    expect(String(fetchMock.mock.calls[1][0])).toContain("branchId=a");
  });

  it("shows the server message when central is not reachable", async () => {
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: false, json: async () => ({ message: "تقرير الربح والخسارة يحتاج الاتصال بالمركز." }) })));
    render(<ProfitLossScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByRole("alert")).toBeTruthy();
    expect(screen.getByText("تقرير الربح والخسارة يحتاج الاتصال بالمركز.")).toBeTruthy();
  });
});

describe("fixed costs", () => {
  it("validates a new item", () => {
    expect(fixedCostProblem({ name: "", amount: "10" })).toBe("اكتب اسم البند.");
    expect(fixedCostProblem({ name: "إيجار", amount: "0" })).toBe("أدخل مبلغ البند.");
    expect(fixedCostProblem({ name: "إيجار", amount: "1750" })).toBeNull();
  });

  it("lists items with the monthly total and adds a new one", async () => {
    const fetchMock = vi.fn((_url: string, init?: RequestInit) => Promise.resolve(init?.method === "POST"
      ? { ok: true, json: async () => ({ fixedCostId: "new" }) }
      : { ok: true, json: async () => ({ items: [{ fixedCostId: "x", name: "إيجار فرع 1", amount: 1750, periodType: "Monthly", branchId: null, notes: null, isActive: true, perMonth: 1750 }], branches: [] }) }));
    vi.stubGlobal("fetch", fetchMock);
    render(<FixedCostsScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("إيجار فرع 1")).toBeTruthy();
    expect(screen.getAllByText("₪ 1,750").length).toBeGreaterThan(0);

    fireEvent.click(screen.getByRole("button", { name: "+ بند جديد" }));
    fireEvent.change(screen.getByLabelText("اسم البند"), { target: { value: "فاتورة جوال" } });
    fireEvent.change(screen.getByLabelText("المبلغ"), { target: { value: "224" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await screen.findByText("تم حفظ «فاتورة جوال».");
    const post = fetchMock.mock.calls.find((call) => call[1]?.method === "POST");
    expect(JSON.parse(String(post?.[1]?.body))).toMatchObject({ name: "فاتورة جوال", amount: 224, periodType: "Monthly", branchId: null });
  });
});

it("lists what each employee costs from attendance", async () => {
  const wages = [{ employeeName: "علي", type: "Hourly", rate: 15, days: 1, hours: 8, amount: 120 }, { employeeName: "طارق", type: "Monthly", rate: 3650, days: 1, hours: null, amount: 120 }];
  vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ report: { ...report, wages }, branches: [] }), { status: 200 })));
  render(<ProfitLossScreen session={session} onBack={() => undefined} />);
  await waitFor(() => expect(screen.getByText("الرواتب واليوميات حسب الدوام")).toBeTruthy());
  expect(screen.getByText("15 ₪ للساعة")).toBeTruthy();
  expect(screen.getByText("8 ساعة")).toBeTruthy();
  expect(screen.getByText("₪ 240")).toBeTruthy();
});
