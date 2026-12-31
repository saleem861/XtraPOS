import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { TemporaryPasswordDialog, UserManagementScreen } from "./UserManagementScreen";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function Harness() {
  const [open, setOpen] = useState(true);
  if (!open) {
    return <p>تم الإغلاق</p>;
  }

  return (
    <TemporaryPasswordDialog
      secret={{ username: "emp.test", fullName: "مستخدم تجربة", password: "Temp-Once-6h" }}
      onClose={() => setOpen(false)}
    />
  );
}

describe("temporary password dialog", () => {
  it("shows the password once and does not store it", async () => {
    const setItem = vi.spyOn(Storage.prototype, "setItem");
    const writeText = vi.fn(async () => undefined);
    Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText } });
    render(<Harness />);

    expect(screen.getByRole("dialog", { name: "تم إنشاء كلمة مرور مؤقتة" })).toBeTruthy();
    expect(screen.getByText("emp.test")).toBeTruthy();
    expect(screen.getByText("مستخدم تجربة")).toBeTruthy();
    expect(screen.getByText("Temp-Once-6h")).toBeTruthy();

    await userEvent.click(screen.getByRole("button", { name: "نسخ كلمة المرور" }));
    expect(writeText).toHaveBeenCalledWith("Temp-Once-6h");

    await userEvent.click(screen.getByRole("button", { name: "إغلاق" }));
    expect(screen.getByText("تم الإغلاق")).toBeTruthy();
    expect(screen.queryByText("Temp-Once-6h")).toBeNull();
    expect(setItem).not.toHaveBeenCalled();
  });
});

describe("create user dialog", () => {
  it("shows the server error inside the dialog when saving fails", async () => {
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      if (url === "/api/users/catalog") {
        return new Response(JSON.stringify({
          authority: "Branch",
          canManage: true,
          canReset: true,
          roles: [{ roleCode: "User", roleName: "مستخدم" }],
          branches: [{ branchId: "11111111-1111-1111-1111-111111111111", branchName: "الفرع", branchCode: null }],
        }), { status: 200 });
      }
      if (url === "/api/users" && init?.method === "POST") {
        return new Response(JSON.stringify({ message: "يرجى إدخال رقم الموظف." }), { status: 400 });
      }
      return new Response(JSON.stringify({ authority: "Branch", count: 0, users: [] }), { status: 200 });
    });
    vi.stubGlobal("fetch", fetchMock);
    const session = { deviceId: "d", deviceToken: "t" } as unknown as DeviceSession;
    render(<UserManagementScreen session={session} onBack={() => undefined} />);

    await userEvent.click(await screen.findByRole("button", { name: "إضافة مستخدم" }));
    const dialog = screen.getByRole("dialog", { name: "إضافة مستخدم" });
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));

    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toBe("يرجى إدخال رقم الموظف.");
    expect(dialog.contains(alert)).toBe(true);
  });
});

describe("cloud company employee", () => {
  it("works only where the owner chose", async () => {
    let created: { branchIds: string[] } | null = null;
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (url === "/api/users/catalog") {
        return new Response(JSON.stringify({ authority: "Central", canManage: true, canReset: true, chooseBranches: true, roles: [{ roleCode: "User", roleName: "مستخدم" }], branches: [{ branchId: "b1", branchName: "الفرع الرئيسي", branchCode: "01" }, { branchId: "b2", branchName: "المخزن", branchCode: "02" }] }));
      }
      if (url === "/api/users" && init?.method === "POST") {
        created = JSON.parse(String(init.body));
        return new Response(JSON.stringify({ message: "توقف" }), { status: 400 });
      }
      return new Response(JSON.stringify({ authority: "Central", count: 0, users: [] }));
    }));
    render(<UserManagementScreen session={{ deviceId: "d", deviceToken: "t" } as unknown as DeviceSession} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "إضافة مستخدم" }));
    await userEvent.click(screen.getByRole("checkbox", { name: "المخزن" }));
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await screen.findByRole("alert");
    expect(created!.branchIds).toEqual(["b2"]);
    // «الكل» يختار كل الفروع، وضغطة ثانية تلغيها.
    const every = screen.getByRole("checkbox", { name: "الكل" }) as HTMLInputElement;
    expect(every.checked).toBe(false);
    await userEvent.click(every);
    expect((screen.getByRole("checkbox", { name: "الفرع الرئيسي" }) as HTMLInputElement).checked).toBe(true);
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect([...created!.branchIds].sort()).toEqual(["b1", "b2"]));
    await userEvent.click(every);
    expect((screen.getByRole("checkbox", { name: "المخزن" }) as HTMLInputElement).checked).toBe(false);
  });
});

describe("password reset dialog", () => {
  it("names the employee whose password will change", async () => {
    const row = (userId: string, fullName: string, isActive: boolean) => ({ userId, fullName, employeeNumber: userId, username: userId, roleCode: "User", roleName: "مستخدم", isActive, mustChangePassword: false, lastLoginAt: null, branches: [] });
    vi.stubGlobal("fetch", vi.fn(async (url: string) => new Response(JSON.stringify(url === "/api/users/catalog"
      ? { authority: "Central", canManage: true, canReset: true, roles: [], branches: [] }
      : { authority: "Central", count: 2, users: [row("1", "المدير", true), row("2", "إيناس", false)] }))));
    render(<UserManagementScreen session={{ deviceId: "d", deviceToken: "t" } as unknown as DeviceSession} onBack={() => undefined} />);
    const resets = await screen.findAllByRole("button", { name: "إعادة تعيين كلمة المرور" });
    // بطاقة واحدة لكل موظف على كل الأجهزة، بلا جدول يكرر الأزرار.
    expect(resets).toHaveLength(2);
    expect(screen.queryByRole("table")).toBeNull();
    await userEvent.click(resets[1]);
    const dialog = screen.getByRole("dialog", { name: "إعادة تعيين كلمة المرور" });
    expect(dialog.textContent).toContain("الموظف: إيناس (غير فعال)");
    expect(screen.getByRole("checkbox", { name: "أؤكد إعادة تعيين كلمة مرور إيناس" })).toBeTruthy();
  });
});

describe("employee search", () => {
  it("stays when the session is renewed", async () => {
    const lists: string[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      if (url === "/api/users/catalog") return new Response(JSON.stringify({ authority: "Central", canManage: true, canReset: true, roles: [], branches: [] }));
      if (url.startsWith("/api/users")) lists.push(decodeURIComponent(url));
      return new Response(JSON.stringify({ authority: "Central", count: 0, users: [] }));
    }));
    const session = () => ({ deviceId: "d", deviceToken: "t" }) as unknown as DeviceSession;
    const view = render(<UserManagementScreen session={session()} onBack={() => undefined} />);
    await vi.waitFor(() => expect(lists).toHaveLength(1));
    await userEvent.type(screen.getByRole("textbox", { name: "بحث" }), "المدير{Enter}");
    await vi.waitFor(() => expect(lists).toHaveLength(2));
    view.rerender(<UserManagementScreen session={session()} onBack={() => undefined} />);
    await vi.waitFor(() => expect(lists).toHaveLength(3));
    expect(lists[2]).toContain("المدير");
  });
});

describe("list after saving", () => {
  it("keeps the dialog open and the row buttons locked until the rows settle", async () => {
    const row = { userId: "1", fullName: "المدير", employeeNumber: "1", username: "1", roleCode: "Admin", roleName: "مدير", isActive: true, mustChangePassword: false, lastLoginAt: null, branches: [] };
    let finish: (() => void) | null = null;
    let saved = false;
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (url === "/api/users/catalog") return new Response(JSON.stringify({ authority: "Central", canManage: true, canReset: true, roles: [], branches: [] }));
      if (init?.method === "PUT") { saved = true; return new Response(JSON.stringify({ user: row })); }
      if (saved) await new Promise<void>((resolve) => { finish = resolve; });
      return new Response(JSON.stringify({ authority: "Central", count: 1, users: [row] }));
    }));
    render(<UserManagementScreen session={{ deviceId: "d", deviceToken: "t" } as unknown as DeviceSession} onBack={() => undefined} />);
    await userEvent.click((await screen.findAllByRole("button", { name: "تعديل" }))[0]);
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await vi.waitFor(() => expect(finish).not.toBeNull());
    expect(screen.getByRole("dialog", { name: "تعديل مستخدم" })).toBeTruthy();
    expect(screen.getAllByRole<HTMLButtonElement>("button", { name: "إعادة تعيين كلمة المرور" })[0].disabled).toBe(true);
    finish!();
    await vi.waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
  });
});

describe("employee permissions dialog", () => {
  it("shows «مشاهدة الأرباح» and toggles it for one employee", async () => {
    const userId = "22222222-2222-2222-2222-222222222222";
    const user = {
      userId,
      fullName: "كاشير تجربة",
      employeeNumber: "77",
      username: "77",
      roleCode: "User",
      roleName: "مستخدم",
      isActive: true,
      mustChangePassword: false,
      lastLoginAt: null,
      branches: [],
    };
    let granted = false;
    const permissions = () => ({
      userId,
      fullName: user.fullName,
      roleName: user.roleName,
      permissions: [{ permissionCode: "Sales.ViewProfit", permissionName: "مشاهدة الأرباح", granted, roleDefault: false, locked: false }],
    });
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      if (url === "/api/users/catalog") {
        return new Response(JSON.stringify({ authority: "Central", canManage: true, canReset: true, roles: [], branches: [] }), { status: 200 });
      }
      if (url === `/api/users/${userId}/permissions` && init?.method === "PUT") {
        const body = JSON.parse(String(init.body)) as { permissionCode: string; isGranted: boolean };
        expect(body.permissionCode).toBe("Sales.ViewProfit");
        granted = body.isGranted;
        return new Response(JSON.stringify(permissions()), { status: 200 });
      }
      if (url === `/api/users/${userId}/permissions`) {
        return new Response(JSON.stringify(permissions()), { status: 200 });
      }
      return new Response(JSON.stringify({ authority: "Central", count: 1, users: [user] }), { status: 200 });
    });
    vi.stubGlobal("fetch", fetchMock);
    const session = { deviceId: "d", deviceToken: "t" } as unknown as DeviceSession;
    render(<UserManagementScreen session={session} onBack={() => undefined} />);

    await userEvent.click((await screen.findAllByRole("button", { name: "صلاحيات" }))[0]);
    const dialog = screen.getByRole("dialog", { name: "صلاحيات كاشير تجربة" });
    expect(await screen.findByText("مشاهدة الأرباح")).toBeTruthy();
    expect(dialog.textContent).toContain("غير مفعّلة");

    await userEvent.click(screen.getByRole("button", { name: "تفعيل" }));
    expect(await screen.findByRole("button", { name: "إلغاء التفعيل" })).toBeTruthy();
    expect(dialog.textContent).toContain("مخصص لهذا الموظف");
    expect(granted).toBe(true);
  });
});

describe("employee mobile", () => {
  it("is edited on the central only, and sent only when changed", async () => {
    const saved: Array<Record<string, unknown>> = [];
    const employee = { userId: "u1", fullName: "يزن", employeeNumber: "555", username: "555", roleCode: "User", roleName: "مستخدم", isActive: true, mustChangePassword: false, lastLoginAt: null, branches: [], mobilePhone: "0591111111" };
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (url === "/api/users/catalog") return new Response(JSON.stringify({ authority: "Central", canManage: true, canReset: true, roles: [{ roleCode: "User", roleName: "مستخدم" }], branches: [] }));
      if (url === "/api/users/u1") saved.push(JSON.parse(String(init?.body)) as Record<string, unknown>);
      if (url.startsWith("/api/users")) return new Response(JSON.stringify({ authority: "Central", count: 1, users: [employee] }));
      return new Response("{}", { status: 403 });
    }));
    render(<UserManagementScreen session={{ deviceId: "d", deviceToken: "t" } as DeviceSession} onHome={() => undefined} onBack={() => undefined} />);
    const edit = async () => userEvent.click((await screen.findAllByRole("button", { name: /تعديل/ }))[0]);
    await edit();
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await vi.waitFor(() => expect(saved).toHaveLength(1));
    expect(saved[0]).not.toHaveProperty("mobilePhone");
    await vi.waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    await edit();
    const field = screen.getByLabelText(/رقم الموبايل/);
    await userEvent.clear(field);
    await userEvent.type(field, "0592222222");
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await vi.waitFor(() => expect(saved).toHaveLength(2));
    expect(saved[1].mobilePhone).toBe("0592222222");
  });
});
