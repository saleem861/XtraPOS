import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { canReverseItem, emptyBudgetFilters, budgetReviewQuery, budgetStateText, type BudgetReviewItem } from "../api/cashBudgetReview";
import { resetPhoneUi } from "../centralHost/mobile";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { CashBudgetsReviewScreen } from "./CashBudgetsReviewScreen";

const session = { deviceId: "device", deviceToken: "token", branchName: "الفرع" } as DeviceSession;
const user = { userId: "u", displayName: "المدير", branchName: "الفرع", permissions: [], roles: [] } as unknown as CurrentUser;

const base: BudgetReviewItem = {
  budgetId: "e1",
  branchId: "b1",
  branchName: "الفرع الأول",
  stationNumber: 1,
  stationName: "الصندوق",
  destinationId: "d1",
  destination: "البنك",
  amount: 40,
  note: "إيداع",
  userId: "u1",
  userName: "شادي",
  paidAt: "2026-12-15T08:00:00Z",
  relayed: true,
  reversalOf: null,
  reversedBy: null,
  reversedAt: null,
  reversedByName: null,
};

function list(items: BudgetReviewItem[], canReverse = true) {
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
    options: { destinations: [{ id: "d1", name: "البنك" }], lists: { branches: [], stations: [], users: [] } },
  };
}

afterEach(() => {
  cleanup();
  resetPhoneUi();
  vi.unstubAllGlobals();
});

describe("budgets review (التدقيق والمراجعة ← الميزانيات)", () => {
  it("defaults to today → today and sends only the filters that are set", () => {
    const filters = emptyBudgetFilters(new Date(2026, 11, 15, 10));
    expect(filters.from).toBe("2026-12-15");
    expect(filters.to).toBe("2026-12-15");
    expect(budgetReviewQuery(filters).toString()).toBe("from=2026-12-15&to=2026-12-15");
    expect(budgetReviewQuery({ ...filters, status: "Reversed", search: " إيداع " }).get("search")).toBe("إيداع");
  });

  it("offers reversal only for an active budget", () => {
    expect(canReverseItem(base)).toBe(true);
    expect(canReverseItem({ ...base, reversedBy: "r1" })).toBe(false);
    expect(canReverseItem({ ...base, budgetId: "r1", amount: -40, reversalOf: "e1" })).toBe(false);
    expect(budgetStateText({ ...base, reversedBy: "r1" })).toBe("معكوسة");
    expect(budgetStateText({ ...base, amount: -40, reversalOf: "e1" })).toBe("قيد عكس");
  });

  it("reverses an budget from its row, with no delete button", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    const calls: { url: string; init?: RequestInit }[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      calls.push({ url, init });
      if (url.includes("/reverse")) {
        return Promise.resolve({ ok: true, status: 200, json: async () => ({ reversalId: "r1", amount: -40, onCentral: false, message: "تم عكس الميزانية وأُعيد المبلغ إلى الجرار." }) });
      }
      const reversed = calls.some((call) => call.url.includes("/reverse"));
      const items = reversed
        ? [{ ...base, budgetId: "r1", amount: -40, reversalOf: "e1", note: "عكس ميزانية: خطأ" }, { ...base, reversedBy: "r1", reversedByName: "المدير" }]
        : [base];
      return Promise.resolve({ ok: true, status: 200, json: async () => list(items) });
    }));

    render(<CashBudgetsReviewScreen session={session} user={user} onBack={() => undefined} />);
    const button = await screen.findByRole("button", { name: "عكس ميزانية البنك 40.00" });
    expect(calls[0].url).toContain("/api/cash-budgets/review?from=");
    expect(screen.queryByRole("button", { name: /حذف/ })).toBeNull();

    fireEvent.click(button);
    expect(screen.getByRole("dialog", { name: "عكس الميزانية" })).toBeTruthy();
    expect(screen.getByText("-40.00", { selector: "strong" })).toBeTruthy();
    fireEvent.change(screen.getByLabelText("سبب العكس (اختياري)"), { target: { value: "خطأ" } });
    fireEvent.click(screen.getByRole("button", { name: "تأكيد العكس" }));

    expect(await screen.findByText("تم عكس الميزانية وأُعيد المبلغ إلى الجرار.")).toBeTruthy();
    const post = calls.find((call) => call.url.includes("/reverse"))!;
    expect(post.url).toBe("/api/cash-budgets/e1/reverse");
    expect(JSON.parse(String(post.init?.body))).toEqual({ reason: "خطأ" });
    await waitFor(() => expect(screen.getByText("قيد عكس", { selector: "span" })).toBeTruthy());
    expect(screen.getByText("معكوسة", { selector: "span" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: /^عكس ميزانية/ })).toBeNull();
  });

  it("on the phone keeps the branch on top and folds the rest behind «فلاتر» with a summary", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    resetPhoneUi(true);
    const urls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      urls.push(url);
      const body = list([base]);
      body.options.lists.branches = [{ id: "b1", name: "الفرع الأول" }, { id: "b2", name: "الفرع الثاني" }] as never;
      return Promise.resolve({ ok: true, status: 200, json: async () => body });
    }));
    render(<CashBudgetsReviewScreen session={{ ...session, branchId: "b1" }} user={user} onBack={() => undefined} />);
    expect(await screen.findByText(/^اليوم/, { selector: "small" })).toBeTruthy();
    await waitFor(() => expect(urls[0]).toContain("branchId=b1"));
    const toggle = screen.getByRole("button", { name: /فلاتر/, expanded: false });
    expect(toggle.classList.contains("is-active")).toBe(false);
    fireEvent.click(toggle);
    expect(toggle.getAttribute("aria-expanded")).toBe("true");
    expect(toggle.closest(".floating-filters")?.classList.contains("is-open")).toBe(true);
    expect(screen.getByLabelText("من تاريخ").closest(".floating-filters-fields")).toBeTruthy();
    expect(screen.getByLabelText(/الفرع/, { selector: "select" }).closest(".floating-filters-main")).toBeTruthy();

    fireEvent.change(screen.getByLabelText(/الفرع/, { selector: "select" }), { target: { value: "" } });
    await waitFor(() => expect(urls.at(-1)).not.toContain("branchId="));
    expect(toggle.classList.contains("is-active")).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: /إلغاء الفلاتر/ }));
    await waitFor(() => expect(urls.at(-1)).toContain("branchId=b1"));
  });

  it("hides the reverse button when the user may only view", async () => {
    vi.stubGlobal("matchMedia", () => ({ matches: false, addEventListener() {}, removeEventListener() {} }));
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, status: 200, json: async () => list([base], false) })));
    render(<CashBudgetsReviewScreen session={session} user={user} onBack={() => undefined} />);
    expect(await screen.findByText("إيداع")).toBeTruthy();
    expect(screen.queryByRole("button", { name: /^عكس ميزانية/ })).toBeNull();
  });
});
