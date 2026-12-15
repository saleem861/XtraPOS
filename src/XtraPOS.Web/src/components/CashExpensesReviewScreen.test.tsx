import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { canReverseItem, emptyExpenseFilters, expenseReviewQuery, expenseStateText, type ExpenseReviewItem } from "../api/cashExpenseReview";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { CashExpensesReviewScreen } from "./CashExpensesReviewScreen";

const session = { deviceId: "device", deviceToken: "token", branchName: "الفرع" } as DeviceSession;
const user = { userId: "u", displayName: "المدير", branchName: "الفرع", permissions: [], roles: [] } as unknown as CurrentUser;

const base: ExpenseReviewItem = {
  expenseId: "e1",
  branchId: "b1",
  branchName: "الفرع الأول",
  stationNumber: 1,
  stationName: "الصندوق",
  destinationId: "d1",
  destination: "منظفات",
  amount: 40,
  note: "صابون",
  userId: "u1",
  userName: "شادي",
  spentAt: "2026-12-15T08:00:00Z",
  relayed: true,
  reversalOf: null,
  reversedBy: null,
  reversedAt: null,
  reversedByName: null,
};

function list(items: ExpenseReviewItem[], canReverse = true) {
  return {
    source: "central",
    notice: null,
    canManageAll: true,
    canReverse,
    scopedBranchId: null,
    scopedBranchName: null,
    truncated: false,
    summary: { count: 1, total: 40, reversedCount: 0, reversed: 0, net: 40 },
    items,
    options: { destinations: [{ id: "d1", name: "منظفات" }], lists: { branches: [], stations: [], users: [] } },
  };
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("expenses review (التدقيق والمراجعة ← النفقات)", () => {
  it("defaults to today → today and sends only the filters that are set", () => {
    const filters = emptyExpenseFilters(new Date(2026, 11, 15, 10));
    expect(filters.from).toBe("2026-12-15");
    expect(filters.to).toBe("2026-12-15");
    expect(expenseReviewQuery(filters).toString()).toBe("from=2026-12-15&to=2026-12-15");
    expect(expenseReviewQuery({ ...filters, status: "Reversed", search: " صابون " }).get("search")).toBe("صابون");
  });

  it("offers reversal only for an active expense", () => {
    expect(canReverseItem(base)).toBe(true);
    expect(canReverseItem({ ...base, reversedBy: "r1" })).toBe(false);
    expect(canReverseItem({ ...base, expenseId: "r1", amount: -40, reversalOf: "e1" })).toBe(false);
    expect(expenseStateText({ ...base, reversedBy: "r1" })).toBe("معكوسة");
    expect(expenseStateText({ ...base, amount: -40, reversalOf: "e1" })).toBe("قيد عكس");
  });

  it("reverses an expense from its row, with no delete button", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const calls: { url: string; init?: RequestInit }[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      calls.push({ url, init });
      if (url.includes("/reverse")) {
        return Promise.resolve({ ok: true, status: 200, json: async () => ({ reversalId: "r1", amount: -40, onCentral: false, message: "تم عكس النفقة وأُعيد المبلغ إلى الجرار." }) });
      }
      const reversed = calls.some((call) => call.url.includes("/reverse"));
      const items = reversed
        ? [{ ...base, expenseId: "r1", amount: -40, reversalOf: "e1", note: "عكس نفقة: خطأ" }, { ...base, reversedBy: "r1", reversedByName: "المدير" }]
        : [base];
      return Promise.resolve({ ok: true, status: 200, json: async () => list(items) });
    }));

    render(<CashExpensesReviewScreen session={session} user={user} onBack={() => undefined} />);
    const button = await screen.findByRole("button", { name: "عكس نفقة منظفات 40.00" });
    expect(calls[0].url).toContain("/api/cash-expenses/review?from=");
    expect(screen.queryByRole("button", { name: /حذف/ })).toBeNull();

    fireEvent.click(button);
    expect(screen.getByRole("dialog", { name: "عكس النفقة" })).toBeTruthy();
    expect(screen.getByText("-40.00", { selector: "strong" })).toBeTruthy();
    fireEvent.change(screen.getByLabelText("سبب العكس (اختياري)"), { target: { value: "خطأ" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العكس" }));

    expect(await screen.findByText("تم عكس النفقة وأُعيد المبلغ إلى الجرار.")).toBeTruthy();
    const post = calls.find((call) => call.url.includes("/reverse"))!;
    expect(post.url).toBe("/api/cash-expenses/e1/reverse");
    expect(JSON.parse(String(post.init?.body))).toEqual({ reason: "خطأ" });
    await waitFor(() => expect(screen.getByText("قيد عكس", { selector: "span" })).toBeTruthy());
    expect(screen.getByText("معكوسة", { selector: "span" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: /^عكس نفقة/ })).toBeNull();
  });

  it("hides the reverse button when the user may only view", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, status: 200, json: async () => list([base], false) })));
    render(<CashExpensesReviewScreen session={session} user={user} onBack={() => undefined} />);
    expect(await screen.findByText("صابون")).toBeTruthy();
    expect(screen.queryByRole("button", { name: /^عكس نفقة/ })).toBeNull();
  });
});
