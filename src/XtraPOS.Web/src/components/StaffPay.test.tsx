import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { payText } from "./StaffPayDialog";
import { UserManagementScreen } from "./UserManagementScreen";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const ali = "22222222-2222-2222-2222-222222222222";
const session = { deviceId: "d", deviceToken: "t" } as unknown as DeviceSession;
const before = { today: "2026-12-25", staff: [], attendance: [{ employeeId: ali, firstDay: "2026-12-23" }], missing: [{ employeeId: ali, employeeName: "علي"}] };
const rate = { payType: "Hourly", amount: 15, effectiveFrom: "2026-12-23" };
const after = { ...before, staff: [{ employeeId: ali, current: rate, history: [{ ...rate, savedAt: "2026-12-25T10:00:00Z", savedBy: "المدير" }] }], missing: [] };

function serve(pay: () => Response) {
  const saved: unknown[] = [];
  vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
    if (url === "/api/attendance/manage/pay") return pay();
    if (url === `/api/attendance/manage/pay/${ali}`) {
      saved.push(JSON.parse(String(init?.body)));
      return new Response(JSON.stringify(after), { status: 200 });
    }
    if (url === "/api/users/catalog") return new Response(JSON.stringify({ authority: "Central", canManage: true, canReset: true, roles: [], branches: [] }), { status: 200 });
    return new Response(JSON.stringify({ authority: "Central", count: 1, users: [{ userId: ali, fullName: "علي", employeeNumber: "7", username: "7", roleCode: "User", roleName: "مستخدم", isActive: true, mustChangePassword: false, lastLoginAt: null, branches: [] }] }), { status: 200 });
  }));
  return saved;
}

describe("«طبيعة العمل»", () => {
  it("saves an hourly rate from the first day he worked", async () => {
    const saved = serve(() => new Response(JSON.stringify(before), { status: 200 }));
    render(<UserManagementScreen session={session} onHome={() => undefined} onBack={() => undefined} />);
    await userEvent.click(within(await screen.findByRole("note")).getByRole("button", { name: "علي" }));
    const dialog = screen.getByRole("dialog", { name: "طبيعة العمل: علي" });
    await userEvent.click(within(dialog).getByRole("button", { name: "بالساعة" }));
    await userEvent.click(within(dialog).getByRole("button", { name: "حفظ" }));
    expect(within(dialog).getByRole("alert").textContent).toBe("أدخل أجر الساعة.");
    await userEvent.type(within(dialog).getByLabelText("أجر الساعة (₪)"), "15");
    await userEvent.click(within(dialog).getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(saved).toEqual([{ payType: "Hourly", amount: 15, effectiveFrom: "2026-12-23", payCycle: "Monthly" }]);
    expect(screen.getAllByText("15 ₪ للساعة").length).toBeGreaterThan(0);
    expect(screen.queryByRole("note")).toBeNull();
  });

  it("is hidden from whoever may not see pay", async () => {
    serve(() => new Response(JSON.stringify({ message: "للمدير فقط" }), { status: 403 }));
    render(<UserManagementScreen session={session} onHome={() => undefined} onBack={() => undefined} />);
    await screen.findAllByText("علي");
    expect(screen.queryByText("طبيعة العمل")).toBeNull();
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("describes each kind of pay", () => {
    expect(payText({ payType: "Monthly", amount: 2500 })).toBe("2,500 ₪ شهرياً");
    expect(payText({ payType: "Daily", amount: 150 })).toBe("150 ₪ لليوم");
    expect(payText({ payType: "None", amount: 0 })).toBe("بلا راتب");
    expect(payText(null)).toBe("غير محددة");
  });
});
