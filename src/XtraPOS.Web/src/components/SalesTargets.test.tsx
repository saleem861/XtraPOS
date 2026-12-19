import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { leaderboard, parseTargetValue, SalesTargetsGauge, SalesTargetsSettingsScreen } from "./SalesTargets";
import { ComplaintsBadge, CustomerComplaintsScreen, CustomerFeedbackDialog, feedbackProblem, OPEN_COMPLAINTS } from "./CustomerFeedback";
import { addDays, isNewComplaint, progressTone, targetWho, type ReportRow } from "../api/salesTargets";
import type { DeviceSession } from "../types/setup";

const session = { deviceId: "d1", deviceToken: "t1", branchId: "b1", branchName: "الفرع الاول" } as DeviceSession;

function reply(body: unknown, status = 200) {
  return Promise.resolve(new Response(JSON.stringify(body), { status }));
}

type Call = [string, RequestInit | undefined];

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  window.localStorage.clear();
});

describe("target rules", () => {
  it("parses values, tones, dates and who", () => {
    expect(parseTargetValue("١٢٠", "ItemQty")).toBe(120);
    expect(parseTargetValue("2.5", "ItemQty")).toBeNull();
    expect(parseTargetValue("1,500.5", "SalesTotal")).toBe(1500.5);
    expect(parseTargetValue("0", "SalesTotal")).toBeNull();
    expect(progressTone(120)).toBe("done");
    expect(progressTone(60)).toBe("mid");
    expect(progressTone(10)).toBe("low");
    expect(addDays("2026-12-19", 7)).toBe("2026-12-26");
    expect(addDays("2026-12-30", 3)).toBe("2027-01-02");
    expect(targetWho({ scopeType: "Shift", shiftKind: "All", userName: null })).toBe("كل شيفت");
    expect(targetWho({ scopeType: "Employee", shiftKind: null, userName: null })).toBe("كل موظف");
    expect(isNewComplaint("2026-12-19T10:00:00Z", "2026-12-19T09:00:00Z")).toBe(true);
    expect(isNewComplaint("2026-12-19T08:00:00Z", "2026-12-19T09:00:00Z")).toBe(false);
  });

  it("ranks employees by achieved targets", () => {
    const row = (userName: string, achieved: boolean) => ({ scopeType: "Employee", userName, achieved }) as ReportRow;
    expect(leaderboard([row("علي", true), row("علي", false), row("سامي", true), row("سامي", true), row("ليث", false)]))
      .toEqual([{ name: "سامي", done: 2, total: 2 }, { name: "علي", done: 1, total: 2 }]);
  });

  it("checks the feedback form", () => {
    expect(feedbackProblem({ kind: null, itemNumber: "1", itemName: "", price: "", issue: "" })).toMatch(/اختر نوع/);
    expect(feedbackProblem({ kind: "Price", itemNumber: "", itemName: "", price: "5", issue: "" })).toMatch(/رقم الصنف/);
    expect(feedbackProblem({ kind: "Price", itemNumber: "1", itemName: "", price: "", issue: "" })).toMatch(/السعر/);
    expect(feedbackProblem({ kind: "Quality", itemNumber: "1", itemName: "", price: "", issue: " " })).toMatch(/الجودة/);
    expect(feedbackProblem({ kind: "Quality", itemNumber: "1", itemName: "", price: "", issue: "مكسور" })).toBeNull();
  });
});

describe("SalesTargetsSettingsScreen", () => {
  it("defaults to shift, today to a week later, and saves an item quantity target", async () => {
    const config = { today: "2026-12-19", eveningStart: "16:00", targets: [], employees: [{ userId: "u1", name: "علي", employeeNumber: "7" }] };
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (url.startsWith("/api/seller-targets/items")) return reply({ items: [{ itemId: "i1", itemNumber: "1001", itemName: "عطر" }] });
      if (init?.method === "POST") {
        return reply({ ...config, targets: [{ targetId: "t1", scopeType: "Shift", shiftKind: "All", userId: null, userName: null, metric: "ItemQty", metricLabel: "كمية مبيعات صنف", itemId: "i1", itemNumber: "1001", itemName: "عطر", targetValue: 12, startDate: "2026-12-19", endDate: "2026-12-26" }] });
      }
      return reply(config);
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<SalesTargetsSettingsScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByLabelText("تاريخ البداية")).toHaveProperty("value", "2026-12-19");
    expect(screen.getByLabelText("تاريخ النهاية")).toHaveProperty("value", "2026-12-26");
    expect(screen.getByRole("radio", { name: /حسب الشيفت/ }).getAttribute("aria-checked")).toBe("true");

    await userEvent.click(screen.getByRole("radio", { name: "كمية مبيعات صنف" }));
    await userEvent.type(screen.getByLabelText("بحث الصنف"), "1001{Enter}");
    expect(await screen.findByText("عطر")).toBeTruthy();
    await userEvent.type(screen.getByLabelText("قيمة الهدف"), "12");
    await userEvent.click(screen.getByRole("button", { name: "حفظ الهدف" }));
    expect(await screen.findByText(/تم حفظ الهدف/)).toBeTruthy();
    const post = (fetchMock.mock.calls as unknown as Call[]).find(([, init]) => init?.method === "POST")!;
    expect(JSON.parse(String(post[1]!.body))).toMatchObject({ scopeType: "Shift", shiftKind: "All", metric: "ItemQty", itemId: "i1", targetValue: 12, startDate: "2026-12-19", endDate: "2026-12-26" });
    expect(screen.getByText(/كل شيفت · الهدف 12/)).toBeTruthy();
  });

  it("offers employees with «الكل» first when the target is by employee", async () => {
    vi.stubGlobal("fetch", vi.fn(() => reply({ today: "2026-12-19", eveningStart: "16:00", targets: [], employees: [{ userId: "u1", name: "علي", employeeNumber: null }] })));
    render(<SalesTargetsSettingsScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("radio", { name: /حسب الموظف/ }));
    const select = screen.getByLabelText("الموظف") as HTMLSelectElement;
    expect([...select.options].map((option) => option.textContent)).toEqual(["الكل (كل موظف على حدة)", "علي"]);
  });
});

describe("SalesTargetsGauge", () => {
  it("shows coloured progress above the number pad and nothing without targets", async () => {
    vi.stubGlobal("fetch", vi.fn(() => reply({
      available: true,
      shift: "الشيفت الصباحي",
      items: [
        { targetId: "a", metric: "SalesTotal", label: "مجموع المبيعات", scope: "الشيفت الصباحي", target: 1000, actual: 1200, percent: 120 },
        { targetId: "b", metric: "MemberLink", label: "ربط عضوية زبائن", scope: "هدفك اليوم", target: 4, actual: 1, percent: 25 },
      ],
    })));
    render(<SalesTargetsGauge session={session} />);
    const gauge = await screen.findByRole("region", { name: "التقدم نحو الأهداف" });
    expect(gauge.className).toContain("is-mid");
    const bars = within(gauge).getAllByRole("progressbar");
    expect(bars[0].getAttribute("aria-valuenow")).toBe("100");
    expect(bars[1].getAttribute("aria-valuenow")).toBe("25");
    expect(within(gauge).getByText("1 / 4")).toBeTruthy();
    cleanup();

    vi.stubGlobal("fetch", vi.fn(() => reply({ available: true, shift: "x", items: [] })));
    const { container } = render(<SalesTargetsGauge session={session} />);
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(container.innerHTML).toBe("");
  });
});

describe("CustomerFeedbackDialog", () => {
  it("fills the sale customer, finds the item by number and saves a price note", async () => {
    const fetchMock = vi.fn((url: string) => url.startsWith("/api/seller-targets/items")
      ? reply({ items: [{ itemId: "i9", itemNumber: "55", itemName: "شامبو" }] })
      : reply({ feedbackId: "f1" }));
    vi.stubGlobal("fetch", fetchMock);
    render(<CustomerFeedbackDialog session={session} customer={{ customerId: "c1", customerNumber: "340", name: "عاهد" }} onClose={() => undefined} />);
    const dialog = screen.getByRole("dialog", { name: "ملاحظات الزبائن" });
    expect(within(dialog).getByText("عاهد")).toBeTruthy();
    expect(within(dialog).queryByLabelText("رقم أو اسم الزبون")).toBeNull();
    await userEvent.click(within(dialog).getByRole("radio", { name: /السعر/ }));
    await userEvent.type(within(dialog).getByLabelText("رقم الصنف"), "55{Enter}");
    expect(await within(dialog).findByDisplayValue("شامبو")).toBeTruthy();
    await userEvent.type(within(dialog).getByLabelText("السعر المطلوب"), "12.5");
    await userEvent.click(within(dialog).getByRole("button", { name: "حفظ" }));
    expect(await within(dialog).findByText(/تم حفظ ملاحظة السعر/)).toBeTruthy();
    const post = (fetchMock.mock.calls as unknown as Call[]).find(([url]) => url === "/api/customer-feedback")!;
    expect(JSON.parse(String(post[1]!.body))).toMatchObject({ kind: "Price", itemId: "i9", itemNumber: "55", itemName: "شامبو", requestedPrice: 12.5, customerId: "c1", customerNumber: "340", customerName: "عاهد" });
  });

  it("offers a free customer field when no customer is in the sale, and saves a quality note", async () => {
    const fetchMock = vi.fn((url: string) => url.startsWith("/api/seller-targets/items") ? reply({ items: [] }) : reply({ feedbackId: "f2" }));
    vi.stubGlobal("fetch", fetchMock);
    render(<CustomerFeedbackDialog session={session} customer={null} onClose={() => undefined} />);
    await userEvent.click(screen.getByRole("radio", { name: /الجودة/ }));
    await userEvent.type(screen.getByLabelText("اسم الصنف"), "صابون");
    await userEvent.type(screen.getByLabelText("مشكلة الجودة"), "رائحة ضعيفة");
    await userEvent.type(screen.getByLabelText("رقم أو اسم الزبون"), "أبو محمد");
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    expect(await screen.findByText(/تم حفظ ملاحظة الجودة/)).toBeTruthy();
    const post = (fetchMock.mock.calls as unknown as Call[]).find(([url]) => url === "/api/customer-feedback")!;
    expect(JSON.parse(String(post[1]!.body))).toMatchObject({ kind: "Quality", itemName: "صابون", qualityIssue: "رائحة ضعيفة", customerId: null, customerName: "أبو محمد", customerNumber: "" });
  });
});

describe("complaints", () => {
  it("header badge is red for quality, pulses when new, and opens the list", async () => {
    vi.stubGlobal("fetch", vi.fn(() => reply({ available: true, open: 3, quality: 1, price: 2, latestAt: "2026-12-19T10:00:00Z" })));
    const opened = vi.fn();
    window.addEventListener(OPEN_COMPLAINTS, opened);
    render(<ComplaintsBadge session={session} />);
    const badge = await screen.findByRole("button", { name: /شكاوى الزبائن: 3 مفتوحة/ });
    expect(badge.className).toContain("is-quality");
    expect(badge.className).toContain("is-new");
    await userEvent.click(badge);
    expect(opened).toHaveBeenCalled();
    window.removeEventListener(OPEN_COMPLAINTS, opened);
  });

  it("badge is amber for price only and hidden with none open", async () => {
    vi.stubGlobal("fetch", vi.fn(() => reply({ available: true, open: 1, quality: 0, price: 1, latestAt: null })));
    render(<ComplaintsBadge session={session} />);
    expect((await screen.findByRole("button", { name: /شكاوى الزبائن/ })).className).toContain("is-price");
    cleanup();
    vi.stubGlobal("fetch", vi.fn(() => reply({ available: true, open: 0, quality: 0, price: 0, latestAt: null })));
    const { container } = render(<ComplaintsBadge session={session} />);
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(container.innerHTML).toBe("");
  });

  it("manager records the action taken", async () => {
    const open = { feedbackId: "f1", branchName: "الفرع الاول", userName: "علي", kind: "Quality", itemNumber: "55", itemName: "شامبو", requestedPrice: null, qualityIssue: "مكسور", customerNumber: "340", customerName: "عاهد", status: "Open", actionTaken: null, actionByName: null, actionAt: null, createdAt: "2026-12-19T10:00:00Z" };
    const fetchMock = vi.fn((_url: string, init?: RequestInit) => init?.method === "POST"
      ? reply({ allBranches: true, rows: [{ ...open, status: "Done", actionTaken: "استبدلناه", actionByName: "المدير", actionAt: "2026-12-19T11:00:00Z" }] })
      : reply({ allBranches: true, rows: [open] }));
    vi.stubGlobal("fetch", fetchMock);
    render(<CustomerComplaintsScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("مكسور")).toBeTruthy();
    await userEvent.type(screen.getByLabelText(/الإجراء المنفذ/), "استبدلناه");
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    const post = (fetchMock.mock.calls as unknown as Call[]).find(([, init]) => init?.method === "POST")!;
    expect(post[0]).toBe("/api/customer-feedback/f1/resolve");
    expect(JSON.parse(String(post[1]!.body))).toEqual({ action: "استبدلناه" });
  });
});
