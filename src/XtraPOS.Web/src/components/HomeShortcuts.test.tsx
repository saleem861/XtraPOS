import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { HomeScreen } from "./HomeScreen";

const session = { deviceId: "d1", deviceToken: "t1" } as unknown as DeviceSession;
const user: CurrentUser = {
  userId: "u-shortcuts",
  username: "admin",
  displayName: "سليم",
  roles: [{ roleCode: "Admin", roleName: "مدير النظام" }] as CurrentUser["roles"],
  permissions: ["System.Administer"],
  businessName: "شربل",
  branchName: "الفرع 1",
  stationName: "كاونتر 1",
  deviceName: "PC1",
};

describe("home shortcuts", () => {
  beforeEach(() => {
    localStorage.clear();
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, status: 200, json: async () => ({}) })));
  });
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("shows no shortcuts bar until a card is chosen in «تنظيم الواجهة», then opens the sheet and the screen", async () => {
    render(<HomeScreen session={session} user={user} pending={false} onLogout={() => {}} onReset={() => {}} />);
    expect(screen.queryByRole("button", { name: /اختصارات/ })).toBeNull();

    await userEvent.click(screen.getByRole("button", { name: /الإعدادات/ }));
    await userEvent.click(screen.getByRole("button", { name: /تنظيم الواجهة/ }));
    await userEvent.click(screen.getByRole("checkbox", { name: "عد الجرار" }));
    await userEvent.click(screen.getByRole("checkbox", { name: "الأصناف السريعة" }));
    expect(JSON.parse(localStorage.getItem("xtrapos.homeShortcuts.v1.u-shortcuts") ?? "[]")).toEqual(["items.quick", "drawer.count"]);

    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));

    const bar = screen.getByRole("button", { name: /اختصارات/ });
    expect(bar.getAttribute("aria-expanded")).toBe("false");
    await userEvent.click(bar);
    expect(bar.getAttribute("aria-expanded")).toBe("true");
    const sheet = screen.getByRole("dialog", { name: "اختصارات" });
    expect(within(sheet).getAllByRole("button").filter((button) => button.classList.contains("shortcuts-card")).map((button) => button.textContent)).toEqual([
      expect.stringContaining("الأصناف السريعة"),
      expect.stringContaining("عد الجرار"),
    ]);
    await userEvent.click(bar);
    expect(bar.getAttribute("aria-expanded")).toBe("false");
  });

  it("offers inner actions of the sale, drawer, purchases and transfers screens", async () => {
    render(<HomeScreen session={session} user={user} pending={false} onLogout={() => {}} onReset={() => {}} />);
    await userEvent.click(screen.getByRole("button", { name: /الإعدادات/ }));
    await userEvent.click(screen.getByRole("button", { name: /تنظيم الواجهة/ }));
    for (const name of ["الجرار", "عد الجرار", "إرسال مبلغ", "استقبال مبلغ", "إضافة فاتورة", "دفع التجار", "تحويل بضاعة جديد", "استعراض التحويلات"]) {
      expect(screen.getByRole("checkbox", { name })).toBeTruthy();
    }
  });

  it("opens «تنظيم الواجهة» from the edit button of the shortcuts sheet", async () => {
    localStorage.setItem("xtrapos.homeShortcuts.v1.u-shortcuts", JSON.stringify(["home.pos"]));
    render(<HomeScreen session={session} user={user} pending={false} onLogout={() => {}} onReset={() => {}} />);
    await userEvent.click(screen.getByRole("button", { name: /اختصارات/ }));
    await userEvent.click(within(screen.getByRole("dialog", { name: "اختصارات" })).getByRole("button", { name: /تعديل/ }));
    expect(screen.getByRole("checkbox", { name: "نقطة البيع" })).toBeTruthy();
  });

  it("opens the drawer cards from the home «الجرار» card and returns home on close", async () => {
    render(<HomeScreen session={session} user={user} pending={false} onLogout={() => {}} onReset={() => {}} />);
    await userEvent.click(screen.getByRole("button", { name: /^الجرار/ }));
    const menu = screen.getByRole("dialog", { name: "الجرار" });
    for (const name of [/عد الجرار/, /إرسال/, /استقبال/, /ميزانية/, /نفقات/]) {
      expect(within(menu).getByRole("button", { name })).toBeTruthy();
    }
    await userEvent.click(within(menu).getByRole("button", { name: "رجوع" }));
    expect(screen.queryByRole("dialog", { name: "الجرار" })).toBeNull();
    expect(screen.getByRole("button", { name: /^نقطة البيع/ })).toBeTruthy();
  });

  it("names only the drawer operations the employee may do", () => {
    render(<HomeScreen session={session} user={{ ...user, roles: [], permissions: ["Items.View", "CashDrawer.Transfer"] }} pending={false} onLogout={() => {}} onReset={() => {}} />);
    expect(screen.getByRole("button", { name: /^الجرار/ }).textContent).toBe("الجرارالعد والإرسال والاستقبال");
  });
});
