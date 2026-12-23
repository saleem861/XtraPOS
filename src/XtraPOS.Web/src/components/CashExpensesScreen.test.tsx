import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { CashDrawerScreen } from "./CashDrawerScreen";
import { CashExpensesScreen, expenseProblem, filterDestinations } from "./CashExpensesScreen";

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

describe("cash drawer expenses and manager view", () => {
  it("validates the expense amount", () => {
    expect(expenseProblem("")).toBe("أدخل مبلغ النفقة.");
    expect(expenseProblem("0")).toBe("أدخل مبلغ النفقة.");
    expect(expenseProblem("12.5")).toBeNull();
  });

  it("filters destinations by any word, ignoring hamza and taa marbuta spelling", () => {
    const list = ["سلفة على الراتب الشهري", "إيجار مخزن", "منظفات"].map((name) => ({ destinationId: name, name, isDefault: false }));
    expect(filterDestinations(list, " ")).toHaveLength(3);
    expect(filterDestinations(list, "راتب سلفه").map((item) => item.name)).toEqual(["سلفة على الراتب الشهري"]);
    expect(filterDestinations(list, "ايجار").map((item) => item.name)).toEqual(["إيجار مخزن"]);
    expect(filterDestinations(list, "دعاية")).toEqual([]);
  });

  it("shows the drawer value to the manager and no expenses or transfer buttons in the count", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({
      ok: true,
      json: async () => ({ shiftOpen: true, denominations: [denomination], expected: 250, expensesEnabled: true, transfers: { enabled: true, incoming: 0 } }),
    })));
    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("قيمة الجرار")).toBeTruthy();
    expect(screen.getByText("₪ 250.00")).toBeTruthy();
    // النفقات والتحويل تُختار من بطاقات زر «الجرار» قبل العد، لا من شاشة العد.
    expect(screen.queryByRole("button", { name: "نفقات" })).toBeNull();
    expect(screen.queryByRole("button", { name: "تحويل" })).toBeNull();
  });

  it("hides the drawer value and expenses from a cashier and shows everything at once", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, json: async () => ({ shiftOpen: true, denominations: [denomination] }) })));
    render(<CashDrawerScreen session={session} onBack={() => undefined} />);
    expect(screen.queryByLabelText("مبلغ مؤجل (ورقي)")).toBeNull();
    await screen.findByLabelText("كمية عشرة");
    expect(screen.getByLabelText("مبلغ مؤجل (ورقي)")).toBeTruthy();
    expect(screen.queryByText("قيمة الجرار")).toBeNull();
    expect(screen.queryByRole("button", { name: "نفقات" })).toBeNull();
  });

  it("saves an expense on the default destination and adds a new destination", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const destinations = [
      { destinationId: "d1", name: "ضيافة", isDefault: false },
      { destinationId: "d2", name: "منظفات", isDefault: true },
    ];
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (init?.method === "POST" && String(url).endsWith("/destinations")) {
        destinations.push({ destinationId: "d3", name: "صيانة", isDefault: false });
        return Promise.resolve({ ok: true, json: async () => ({ destinationId: "d3", name: "صيانة", isDefault: false }) });
      }
      if (init?.method === "POST") {
        return Promise.resolve({ ok: true, json: async () => ({ expenseId: "e1", duplicate: false }) });
      }
      return Promise.resolve({ ok: true, json: async () => ({ destinations: [...destinations], expenses: [], canAddDestination: true }) });
    });
    vi.stubGlobal("fetch", fetchMock);

    render(<CashExpensesScreen session={session} desktop={false} onBack={() => undefined} />);
    const selected = await screen.findByRole("radio", { name: "منظفات" });
    expect(selected.getAttribute("aria-checked")).toBe("true");
    // البحث يخفي البلاطات فقط: الوجهة المختارة تبقى مختارة، ويُفرَّغ بعد الحفظ.
    const search = screen.getByLabelText("بحث في وجهات الإنفاق") as HTMLInputElement;
    fireEvent.change(search, { target: { value: "ضياف" } });
    expect(screen.queryByRole("radio", { name: "منظفات" })).toBeNull();
    expect(screen.getByRole("radio", { name: "ضيافة" })).toBeTruthy();
    fireEvent.change(search, { target: { value: "xyz" } });
    expect(screen.getByText("لا توجد وجهة بهذا الاسم.")).toBeTruthy();
    fireEvent.change(screen.getByLabelText("مبلغ النفقة"), { target: { value: "15" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ النفقة" }));
    expect((await screen.findByRole("status")).textContent).toContain("منظفات");
    expect(search.value).toBe("");
    const body = JSON.parse(String(fetchMock.mock.calls.find((call) => call[1]?.method === "POST")![1]!.body));
    expect(body.destinationId).toBe("d2");
    expect(body.amount).toBe(15);

    fireEvent.click(screen.getByRole("button", { name: "+ وجهة جديدة" }));
    fireEvent.change(screen.getByLabelText("اسم الوجهة الجديدة"), { target: { value: "صيانة" } });
    fireEvent.click(screen.getByRole("button", { name: "إضافة" }));
    const added = await screen.findByRole("radio", { name: "صيانة" });
    await vi.waitFor(() => expect(added.getAttribute("aria-checked")).toBe("true"));
  });

  it("hides adding a destination from an employee who is not a manager or supervisor", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, json: async () => ({ destinations: [{ destinationId: "d1", name: "ضيافة", isDefault: true }], expenses: [], canAddDestination: false }) })));
    render(<CashExpensesScreen session={session} desktop={false} onBack={() => undefined} />);
    await screen.findByRole("radio", { name: "ضيافة" });
    expect(screen.queryByRole("button", { name: "+ وجهة جديدة" })).toBeNull();
    expect(screen.getByLabelText("بحث في وجهات الإنفاق")).toBeTruthy();
  });
});
