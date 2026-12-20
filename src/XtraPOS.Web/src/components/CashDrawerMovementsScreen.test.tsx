import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { drawerMovesQuery, emptyDrawerMovesFilters, isResentMove, moveDoneText, moveKindText, moveStatusText, signedMoney, type DrawerMoveItem } from "../api/cashDrawerMovements";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { CashDrawerMovementsScreen, receiptsNote } from "./CashDrawerMovementsScreen";

const session = { deviceId: "device", deviceToken: "token", branchName: "الفرع" } as DeviceSession;
const user = { userId: "u", displayName: "المدير", branchName: "الخليل", stationName: "الصندوق", permissions: [], roles: [] } as unknown as CurrentUser;

const out: DrawerMoveItem = {
  moveId: "t1:out",
  kind: "Transfer",
  direction: "Out",
  at: "2026-12-17T08:00:00Z",
  amount: -300,
  counted: true,
  branchName: "الخليل",
  stationNumber: 1,
  stationName: "الصندوق",
  counterpart: "إلى: المخزن — نقطة 1 المخزن",
  note: null,
  userName: "شادي",
  status: "Pending",
  reference: "TR-1",
  sourceId: "t1",
  rejectable: true,
};
const expense: DrawerMoveItem = { ...out, moveId: "e1", kind: "Expense", amount: -25, counterpart: "منظفات", status: "Active", reference: null, note: "صابون" };
const pendingIn: DrawerMoveItem = { ...out, moveId: "t2:in", direction: "In", amount: 80, counted: false, counterpart: "من: دورا — نقطة 2 الصندوق" };

function list(branchId = "b1", stationId = "s1", canReject = true) {
  return {
    source: "central",
    notice: null,
    canManageAll: true,
    canReject,
    branchId,
    stationId,
    branchName: "الخليل",
    stationNumber: 1,
    stationName: "الصندوق",
    truncated: false,
    summary: { count: 3, transfersIn: 0, transfersOut: 300, expenses: 25, budgets: 0, totalIn: 0, totalOut: 325, net: -325, pending: 1 },
    items: [out, expense, pendingIn],
    options: {
      branches: [{ id: "b1", name: "الخليل" }, { id: "b2", name: "دورا" }],
      stations: [{ id: "s1", branchId: "b1", stationNumber: 1, name: "الصندوق" }, { id: "s2", branchId: "b2", stationNumber: 2, name: "الصندوق" }],
    },
  };
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("drawer movements (التدقيق والمراجعة ← حركات الجرار)", () => {
  it("defaults to today and to this device's point (server decides)", () => {
    const filters = emptyDrawerMovesFilters(new Date(2026, 11, 17, 10));
    expect(drawerMovesQuery(filters).toString()).toBe("from=2026-12-17&to=2026-12-17");
    expect(drawerMovesQuery({ ...filters, branchId: "b1", stationId: "s1", kind: "Expense" }).toString())
      .toBe("from=2026-12-17&to=2026-12-17&branchId=b1&stationId=s1&kind=Expense");
  });

  it("shows supplier cash payments as their own type, cancelled from the supplier ledger", () => {
    const payment: DrawerMoveItem = { ...expense, moveId: "p1", kind: "SupplierPayment", amount: -250, counterpart: "دفع تاجر", rejectable: false, note: "دفعة نقدية للتاجر متفرقات" };
    expect(moveKindText(payment)).toBe("دفعة تاجر");
    expect(moveKindText(expense)).toBe("نفقة");
    expect(moveDoneText(payment)).toBe("تُلغى من «رصيد التاجر»");
    expect(moveDoneText({ ...payment, status: "Reversed" })).toBe("تم رفض الحركة وعكسها");
    expect(drawerMovesQuery({ ...emptyDrawerMovesFilters(new Date(2026, 11, 20)), kind: "SupplierPayment" }).get("kind")).toBe("SupplierPayment");
  });

  it("names statuses and signs amounts by their effect on the drawer", () => {
    expect(moveStatusText(out)).toBe("بانتظار الاستقبال");
    expect(moveStatusText(pendingIn)).toBe("لم يُستلم بعد");
    expect(moveStatusText({ ...expense, status: "Reversal" })).toBe("قيد عكس");
    expect(signedMoney(-300)).toBe("−300.00");
    expect(signedMoney(40)).toBe("+40.00");
  });

  it("selects the device's point, lists moves, and a branch change picks that branch's point", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const urls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      urls.push(url);
      const query = new URLSearchParams(url.split("?")[1]);
      return Promise.resolve({ ok: true, status: 200, json: async () => list(query.get("branchId") ?? "b1", query.get("stationId") ?? "s1") });
    }));
    render(<CashDrawerMovementsScreen session={session} user={user} onBack={() => {}} />);
    await waitFor(() => expect(screen.getAllByText("منظفات").length).toBeGreaterThan(0));
    expect(urls[0]).not.toContain("stationId");
    expect((screen.getByLabelText("الفرع") as HTMLSelectElement).value).toBe("b1");
    expect((screen.getByLabelText("النقطة") as HTMLSelectElement).value).toBe("s1");
    expect(screen.getAllByText("−300.00").length).toBeGreaterThan(0);
    expect(screen.queryByText(/مبيعات/)).toBeNull();
    // لا تحميل ثانٍ بعد ضبط القوائم على نقطة الجهاز.
    await new Promise((resolve) => setTimeout(resolve, 400));
    expect(urls).toHaveLength(1);

    fireEvent.change(screen.getByLabelText("الفرع"), { target: { value: "b2" } });
    await waitFor(() => expect(urls.some((url) => url.includes("branchId=b2") && url.includes("stationId=s2"))).toBe(true));
  });

  it("lets the manager reject a row with a reason; others see no reject button", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const calls: { url: string; init?: RequestInit }[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      calls.push({ url, init });
      if (url.endsWith("/reject")) {
        return Promise.resolve({ ok: true, status: 200, json: async () => ({ message: "تم رفض التحويل." }) });
      }
      return Promise.resolve({ ok: true, status: 200, json: async () => list() });
    }));
    render(<CashDrawerMovementsScreen session={session} user={user} onBack={() => {}} />);
    await waitFor(() => expect(screen.getAllByText("منظفات").length).toBeGreaterThan(0));
    const buttons = screen.getAllByRole("button", { name: /^رفض تحويل صادر 300.00/ });
    fireEvent.click(buttons[0]);
    fireEvent.click(screen.getByRole("button", { name: /تأكيد الرفض/ }));
    expect(await screen.findByText("اكتب سبب الرفض.")).toBeTruthy();
    fireEvent.change(screen.getByLabelText("سبب الرفض"), { target: { value: "خطأ" } });
    fireEvent.click(screen.getByRole("button", { name: /تأكيد الرفض/ }));
    await waitFor(() => expect(screen.getByText("تم رفض التحويل.")).toBeTruthy());
    const post = calls.find((call) => call.url.endsWith("/reject"));
    expect(JSON.parse(String(post?.init?.body))).toEqual({ kind: "Transfer", id: "t1", reason: "خطأ" });
    cleanup();

    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, status: 200, json: async () => list("b1", "s1", false) })));
    render(<CashDrawerMovementsScreen session={session} user={user} onBack={() => {}} />);
    await waitFor(() => expect(screen.getAllByText("منظفات").length).toBeGreaterThan(0));
    expect(screen.queryByRole("button", { name: /^رفض / })).toBeNull();
  });

  it("shows «تم رفض الحركة وعكسها» instead of the reject button on rows already rejected or reversed", async () => {
    const rejected: DrawerMoveItem = { ...out, moveId: "t3:out", sourceId: "t3", status: "Rejected", counted: true, rejectable: false };
    const reversed: DrawerMoveItem = { ...expense, moveId: "e2", sourceId: "e2", status: "Reversed", rejectable: false };
    const returned: DrawerMoveItem = { ...out, moveId: "r1:out", sourceId: "r1", status: "ReturnSent", counted: false, rejectable: false };
    const resent: DrawerMoveItem = { ...out, moveId: "t4:out", sourceId: "t4", note: "إرجاع تحويل مرفوض: رفض المدير: اعد ارسالها" };
    expect(moveDoneText(rejected)).toBe("تم رفض الحركة وعكسها");
    expect(moveDoneText(reversed)).toBe("تم رفض الحركة وعكسها");
    expect(moveDoneText(returned)).toContain("لا يُرفض");
    expect(moveDoneText(out)).toBeNull();
    expect(isResentMove(resent)).toBe(true);
    expect(isResentMove(out)).toBe(false);

    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, status: 200, json: async () => ({ ...list(), items: [rejected, reversed, resent] }) })));
    render(<CashDrawerMovementsScreen session={session} user={user} onBack={() => {}} />);
    await waitFor(() => expect(screen.getAllByText("تم رفض الحركة وعكسها").length).toBeGreaterThan(0));
    // زر واحد فقط (في الجدول والبطاقات): للتحويل الجديد المعاد إرساله، لا للمرفوض ولا للمعكوسة.
    const buttons = screen.getAllByRole("button", { name: /^رفض / });
    expect(buttons).toHaveLength(2);
    expect(screen.getAllByText("تحويل جديد أُعيد إرساله بعد رفض سابق").length).toBe(2);
  });

  it("notes the receipts part under the amount, info only", () => {
    expect(receiptsNote({})).toBeNull();
    expect(receiptsNote({ receipts: 0 })).toBeNull();
    expect(receiptsNote({ receipts: -400 })).toBe("منها وصولات 400.00");
  });
});
