import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { StaffAuditScreen } from "./StaffAuditScreen";
import { difference } from "../api/staffAudit";
import type { CurrentUser, DeviceSession } from "../types/setup";

const session = { deviceId: "d1", deviceToken: "t1", branchId: "b1", branchName: "الفرع الاول" } as DeviceSession;
const user = { branchName: "الفرع الاول" } as CurrentUser;

const sales = {
  code: "Sales",
  name: "موظف المبيعات",
  goal: "أن تقابل كل بضاعة خرجت فاتورة صحيحة.",
  items: [
    { code: "SaleRecording", name: "تسجيل البيع", weight: 30, check: "قارني تسليم الأصناف بالفاتورة.", record: "رقم الفاتورة." },
    { code: "DrawerCustody", name: "عهدة الجرار", weight: 25, check: "قارني العد.", record: "المعدود." },
  ],
};

const setup = {
  canManageAll: true,
  canApprove: true,
  scopedBranchId: null,
  roles: [sales],
  statuses: [
    { code: "Pending", name: "قيد التدقيق" },
    { code: "Matched", name: "مطابق" },
    { code: "Inquiry", name: "بحاجة لاستفسار" },
    { code: "Mismatch", name: "غير مطابق" },
    { code: "NotApplicable", name: "لا ينطبق" },
  ],
  branches: [{ id: "b1", name: "الفرع الاول" }],
  employees: [{ id: "e1", name: "سامي", number: "07", isSelf: false }],
};

const score = {
  score: 93, grade: "جيد جداً", action: "متابعة البنود الناقصة", state: "Final", stateText: "مكتملة وجاهزة للاعتماد",
  coverage: 100, required: 25, decided: 25, matched: 23, pending: 0, severeCount: 1, shortage: 50, excess: 0, countedWeight: 100,
  items: [
    { code: "SaleRecording", name: "تسجيل البيع", weight: 30, total: 10, matched: 9, decided: 10, pending: 0, notApplicable: 0, points: 27, state: "Done" },
    { code: "DrawerCustody", name: "عهدة الجرار", weight: 25, total: 5, matched: 5, decided: 5, pending: 0, notApplicable: 0, points: 25, state: "Done" },
  ],
};

function reply(body: unknown, status = 200) {
  return Promise.resolve(new Response(JSON.stringify(body), { status }));
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("StaffAuditScreen", () => {
  it("shows the month report and opens the employee card with score, approval and a new check", async () => {
    const posted: unknown[] = [];
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (url === "/api/staff-audit/setup") return reply(setup);
      if (url.startsWith("/api/staff-audit/overview")) {
        return reply({ month: "2026-12", rows: [{ employeeId: "e1", employeeName: "سامي", role: "Sales", roleName: "موظف المبيعات", checks: 25, score, approved: false, openCases: 2, overdue: 1 }] });
      }
      if (url.startsWith("/api/staff-audit/checks?")) {
        return reply({ month: "2026-12", role: sales, score, approval: null, checks: [], isSelf: false, canApprove: true });
      }
      if (url === "/api/staff-audit/checks" && init?.method === "POST") {
        posted.push(JSON.parse(String(init.body)));
        return reply({ checkId: "c1", message: "حُفظ الفحص." });
      }
      return reply({ message: "?" }, 404);
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<StaffAuditScreen session={session} user={user} onBack={() => undefined} />);

    const row = await screen.findByText("سامي");
    expect(screen.getByText("جسيمة 1")).toBeTruthy();
    await userEvent.click(row);

    expect(await screen.findByText("93.0")).toBeTruthy();
    expect(screen.getByRole("button", { name: "اعتماد العلامة" })).toBeTruthy();
    expect(screen.getByText("27.0")).toBeTruthy();

    await userEvent.click(screen.getByRole("button", { name: "فحص جديد" }));
    const dialog = screen.getByRole("dialog", { name: "فحص جديد" });
    expect(within(dialog).getByText(/قارني تسليم الأصناف بالفاتورة/)).toBeTruthy();
    await userEvent.type(within(dialog).getByLabelText("المتوقع (مبلغ أو كمية)"), "500");
    await userEvent.type(within(dialog).getByLabelText("الفعلي الثابت"), "700");
    expect(within(dialog).getByText("200 زيادة")).toBeTruthy();

    // غير مطابق بلا ملاحظة: لا يُرسل.
    await userEvent.click(within(dialog).getByLabelText("غير مطابق"));
    await userEvent.click(within(dialog).getByRole("button", { name: "حفظ" }));
    expect(within(dialog).getByRole("alert").textContent).toContain("اكتب الملاحظة");
    expect(posted).toHaveLength(0);

    await userEvent.type(within(dialog).getByLabelText(/الملاحظة/), "بقية الدفعة غير مسجلة");
    await userEvent.click(within(dialog).getByLabelText(/ثبتت مسؤولية/));
    await userEvent.click(within(dialog).getByRole("button", { name: "حفظ" }));
    expect(await screen.findByText("حُفظ الفحص.")).toBeTruthy();
    expect(posted[0]).toMatchObject({ employeeId: "e1", role: "Sales", itemCode: "SaleRecording", expected: 500, actual: 700, status: "Mismatch", responsible: true, severe: false, branchId: "b1" });
  });

  it("computes the difference as actual minus expected", () => {
    expect(difference(2750, 2650)).toBe(-100);
    expect(difference(null, 5)).toBeNull();
  });
});
