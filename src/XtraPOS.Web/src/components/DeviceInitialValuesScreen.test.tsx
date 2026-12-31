import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { CASH_DRAWER_MODE, CASH_DRAWER_PAPER_SOURCE, CASH_DRAWER_PRINTER, CUSTOMER_DISPLAY_ENABLED, RECEIPT_PAPER_SOURCE, RECEIPT_PAPER_WIDTH, RECEIPT_PRINT_ALWAYS, RECEIPT_PRINTER_ENABLED, type DeviceSettingValue, type PointSettings, type PointsList } from "../api/deviceSettings";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { DeviceInitialValuesScreen } from "./DeviceInitialValuesScreen";
import { HomeScreen } from "./HomeScreen";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const session = {
  deviceId: "d1",
  businessId: "b",
  branchId: "br",
  stationId: "s",
  deviceName: "صندوق 1",
  deviceType: "POS",
  deviceToken: "token",
  registeredAt: "2026-01-01",
  businessName: "المتجر",
  branchName: "فرع نابلس",
  branchType: "Retail",
  stationName: "كاونتر 1",
  stationNumber: 1,
} as DeviceSession;

function makeUser(permissions: string[]): CurrentUser {
  return {
    userId: "u",
    username: "sup",
    displayName: "مشرف",
    roles: [],
    permissions,
    businessName: "المتجر",
    branchName: "فرع نابلس",
    stationName: "كاونتر 1",
    deviceName: "صندوق 1",
  } as CurrentUser;
}

function point(deviceId: string, branchName: string, posNumber: number, enabled: boolean, isCurrent = false): PointSettings {
  return {
    deviceId,
    branchId: `branch-${branchName}`,
    branchName,
    posNumber,
    deviceName: `كاونتر ${posNumber}`,
    isCurrent,
    settings: [{ key: CUSTOMER_DISPLAY_ENABLED, label: "تفعيل شاشة الزبون", kind: "boolean", value: enabled, isDefault: !enabled, updatedAtUtc: null, updatedByName: null, source: null }],
    centralVersion: 0,
    syncedAtUtc: null,
    updatedSource: null,
  };
}

function stubServer(list: PointsList) {
  const saved: unknown[] = [];
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    const reply = (body: unknown, status = 200) => Promise.resolve({ ok: status < 400, status, json: async () => body });
    if (url === "/api/device-settings/points") return reply(list);
    if (url === "/api/device-settings" && init?.method === "PUT") {
      const body = JSON.parse(String(init.body));
      saved.push(body);
      return reply({ operationId: "op", points: body.scope === "All" ? list.points.length : 1, message: "تم حفظ القيم الأولية لهذه النقطة، وأُضيفت إلى سجل الترحيل." });
    }
    return reply({});
  }));
  return saved;
}

async function openSection(name: RegExp) {
  await userEvent.click(await screen.findByRole("button", { name }));
}

describe("DeviceInitialValuesScreen", () => {
  it("opens on one card per setting, each opening its own screen, and back returns to the cards", async () => {
    stubServer({ points: [point("d1", "فرع نابلس", 1, false, true)], canManageAll: false, notice: null });
    render(<DeviceInitialValuesScreen session={session} user={makeUser(["Devices.ConfigureCurrent"])} onBack={() => {}} />);

    expect(screen.getByRole("button", { name: /^شاشة الزبون/ })).toBeTruthy();
    expect(screen.getByRole("button", { name: /^طابعة الوصولات ودرج النقود/ })).toBeTruthy();
    expect(screen.getByRole("button", { name: /^إعدادات الشركة/ })).toBeTruthy();
    expect(screen.queryByRole("combobox")).toBeNull();
    expect(screen.queryByRole("checkbox")).toBeNull();

    await openSection(/^شاشة الزبون/);
    const display = await screen.findByRole("checkbox", { name: "تفعيل شاشة الزبون" }) as HTMLInputElement;
    expect(screen.queryByRole("radio", { name: "نعم" })).toBeNull();
    expect(screen.queryByRole("checkbox", { name: "تأكيد استلام التحويل بين الفروع" })).toBeNull();

    // الرجوع يلغي ما لم يُحفظ ويعيد البطاقات.
    await userEvent.click(display);
    expect(screen.getByText("تغييرات غير محفوظة: 1")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));
    expect(screen.getByRole("button", { name: /^طابعة الوصولات ودرج النقود/ })).toBeTruthy();
    await openSection(/^شاشة الزبون/);
    expect((screen.getByRole("checkbox", { name: "تفعيل شاشة الزبون" }) as HTMLInputElement).checked).toBe(false);
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));

    await openSection(/^طابعة الوصولات ودرج النقود/);
    expect(await screen.findByRole("radio", { name: "لا" })).toBeTruthy();
    expect(screen.queryByRole("checkbox", { name: "تفعيل شاشة الزبون" })).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));

    await openSection(/^إعدادات الشركة/);
    expect(screen.getByRole("checkbox", { name: "تأكيد استلام التحويل بين الفروع" })).toBeTruthy();
    expect(screen.queryByRole("combobox")).toBeNull();
    expect(screen.queryByRole("button", { name: "حفظ" })).toBeNull();
  });

  it("opens on the current point and saves it through the relay log", async () => {
    const saved = stubServer({ points: [point("d1", "فرع نابلس", 1, false, true)], canManageAll: false, notice: null });
    render(<DeviceInitialValuesScreen session={session} user={makeUser(["Devices.ConfigureCurrent"])} onBack={() => {}} />);
    await openSection(/^شاشة الزبون/);

    const picker = await screen.findByRole("combobox");
    await waitFor(() => expect((picker as HTMLSelectElement).value).toBe("d1"));
    expect((picker as HTMLSelectElement).disabled).toBe(true);
    expect(screen.queryByRole("option", { name: "جميع النقاط في كل الفروع" })).toBeNull();

    const save = screen.getByRole("button", { name: "حفظ" }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);
    await userEvent.click(screen.getByRole("checkbox", { name: "تفعيل شاشة الزبون" }));
    await userEvent.click(save);

    expect(await screen.findByText(/أُضيفت إلى سجل الترحيل/)).toBeTruthy();
    expect(screen.queryByRole("table")).toBeNull();
    expect(saved).toEqual([expect.objectContaining({ scope: "Device", deviceId: "d1", values: { [CUSTOMER_DISPLAY_ENABLED]: true } })]);
  });

  it("lets the manager pick a point in another branch or all points", async () => {
    const saved = stubServer({
      points: [point("d1", "فرع نابلس", 1, false, true), point("d9", "فرع رام الله", 4, true)],
      canManageAll: true,
      notice: null,
    });
    render(<DeviceInitialValuesScreen session={session} user={makeUser(["Devices.ManageAll"])} onBack={() => {}} />);
    await openSection(/^شاشة الزبون/);

    const picker = await screen.findByRole("combobox") as HTMLSelectElement;
    await waitFor(() => expect(picker.value).toBe("d1"));
    expect(picker.disabled).toBe(false);
    expect(screen.getByRole("option", { name: "كاونتر 1 - فرع نابلس — النقطة الحالية" })).toBeTruthy();
    expect(screen.getByRole("option", { name: "كاونتر 4 - فرع رام الله" })).toBeTruthy();

    fireEvent.change(picker, { target: { value: "d9" } });
    const checkbox = screen.getByRole("checkbox", { name: "تفعيل شاشة الزبون" }) as HTMLInputElement;
    expect(checkbox.checked).toBe(true);
    await userEvent.click(checkbox);
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(saved).toHaveLength(1));
    expect(saved[0]).toEqual(expect.objectContaining({ scope: "Device", deviceId: "d9", point: expect.objectContaining({ branchName: "فرع رام الله" }) }));

    fireEvent.change(picker, { target: { value: "all" } });
    await userEvent.click(screen.getByRole("checkbox", { name: "تفعيل شاشة الزبون" }));
    await userEvent.click(screen.getByRole("button", { name: "حفظ لجميع النقاط" }));
    await waitFor(() => expect(saved).toHaveLength(2));
    expect(saved[1]).toEqual({ scope: "All", values: { [CUSTOMER_DISPLAY_ENABLED]: true } });
  });

  it("shows the saved printer values on open and saves only what changed", async () => {
    const current = point("d1", "فرع نابلس", 1, false, true);
    const saved: DeviceSettingValue[] = [
      { key: RECEIPT_PRINTER_ENABLED, label: "", kind: "boolean", value: true, isDefault: false, updatedAtUtc: "2026-12-01T10:00:00.000Z", updatedByName: "مدير", source: "Branch" },
      { key: RECEIPT_PRINT_ALWAYS, label: "", kind: "boolean", value: true, isDefault: false, updatedAtUtc: "2026-12-01T10:00:00.000Z", updatedByName: "مدير", source: "Branch" },
      { key: RECEIPT_PAPER_WIDTH, label: "", kind: "choice", value: "58", isDefault: false, updatedAtUtc: null, updatedByName: null, source: null },
    ];
    current.settings = [...current.settings, ...saved];
    const requests = stubServer({ points: [current], canManageAll: false, notice: null });
    render(<DeviceInitialValuesScreen session={session} user={makeUser(["Devices.ConfigureCurrent"])} onBack={() => {}} />);
    await openSection(/^طابعة الوصولات ودرج النقود/);

    await screen.findByRole("combobox");
    expect((await screen.findByRole("radio", { name: "نعم" })).getAttribute("aria-checked")).toBe("true");
    expect((screen.getByRole("checkbox", { name: "طباعة وصل لكل زبون تلقائياً" }) as HTMLInputElement).checked).toBe(true);
    expect(screen.getByRole("radio", { name: "58 ملم" }).getAttribute("aria-checked")).toBe("true");
    expect(screen.getByText(/يُطبع وصل بعرض 58 ملم/)).toBeTruthy();

    await userEvent.click(screen.getByRole("radio", { name: /عبر منفذ الطابعة/ }));
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(requests).toHaveLength(1));
    expect(requests[0]).toEqual(expect.objectContaining({ values: { [CASH_DRAWER_MODE]: "serial" } }));
  });

  it("hides printer options on No and resets always-print when Yes is chosen", async () => {
    const requests = stubServer({ points: [point("d1", "فرع نابلس", 1, false, true)], canManageAll: false, notice: null });
    render(<DeviceInitialValuesScreen session={session} user={makeUser(["Devices.ConfigureCurrent"])} onBack={() => {}} />);
    await openSection(/^طابعة الوصولات ودرج النقود/);

    expect((await screen.findByRole("radio", { name: "لا" })).getAttribute("aria-checked")).toBe("true");
    expect(screen.queryByRole("checkbox", { name: "طباعة وصل لكل زبون تلقائياً" })).toBeNull();

    await userEvent.click(screen.getByRole("radio", { name: "نعم" }));
    const always = screen.getByRole("checkbox", { name: "طباعة وصل لكل زبون تلقائياً" }) as HTMLInputElement;
    expect(always.checked).toBe(false);
    expect(screen.getByRole("button", { name: "طباعة وصل تجريبي" })).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(requests).toHaveLength(1));
    expect(requests[0]).toEqual(expect.objectContaining({ values: { [RECEIPT_PRINTER_ENABLED]: true } }));
  });

  it("offers direct printing on a Windows PC that has no branch program", async () => {
    const agent = vi.spyOn(navigator, "userAgent", "get").mockReturnValue("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/145");
    const click = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
    vi.stubGlobal("URL", Object.assign(URL, { createObjectURL: () => "blob:x", revokeObjectURL: () => {} }));
    const current = point("d1", "فرع نابلس", 1, false, true);
    current.settings = [...current.settings, { key: RECEIPT_PRINTER_ENABLED, label: "", kind: "boolean", value: true, isDefault: false, updatedAtUtc: null, updatedByName: null, source: null }];
    const tickets: unknown[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => Promise.resolve({ ok: true, status: 200, json: async () =>
      url === "/api/device-settings/points" ? { points: [current], canManageAll: false, notice: null }
        : url === "/api/labels/tickets" ? (tickets.push(JSON.parse(String(init?.body))), { ticket: "AB12" })
          : url.endsWith("/state") ? { state: "done", result: { ok: true, message: null, printer: "TSC", printers: [{ name: "TSC", isDefault: true }, { name: "Receipt", isDefault: false }] } }
            : { supported: false, message: "x", printers: [] } })));
    render(<DeviceInitialValuesScreen session={session} user={makeUser(["Devices.ConfigureCurrent"])} onBack={() => {}} />);
    await openSection(/^طابعة الوصولات ودرج النقود/);
    await userEvent.click(await screen.findByRole("button", { name: "تفعيل الطباعة المباشرة" }));
    await waitFor(() => expect(screen.getByRole("status").textContent).toContain("نزل الملف"));
    expect(click).toHaveBeenCalled();
    window.dispatchEvent(new Event("focus"));
    await userEvent.selectOptions(await screen.findByLabelText("طابعة الوصولات على هذا الجهاز"), "Receipt");
    await userEvent.click(screen.getByRole("button", { name: "تثبيت طابعة الوصولات" }));
    await waitFor(() => expect(tickets).toContainEqual({ kind: "default", printer: "Receipt" }));
    await waitFor(() => expect(screen.getByRole("status").textContent).toContain("ثُبّتت طابعة الوصولات: Receipt"), { timeout: 3000 });
    expect(screen.getByLabelText<HTMLSelectElement>("طابعة الباركود على هذا الجهاز").value).toBe("TSC");
    localStorage.clear();
    agent.mockRestore();
    click.mockRestore();
  });

  it("lists this computer's printers and paper sources for the empty print job", async () => {
    const current = point("d1", "فرع نابلس", 1, false, true);
    current.settings = [...current.settings, { key: RECEIPT_PRINTER_ENABLED, label: "", kind: "boolean", value: true, isDefault: false, updatedAtUtc: null, updatedByName: null, source: null }];
    const saved: unknown[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      const reply = (body: unknown) => Promise.resolve({ ok: true, status: 200, json: async () => body });
      if (url === "/api/device-settings/points") return reply({ points: [current], canManageAll: false, notice: null });
      if (url === "/api/local-printer/printers") {
        return reply({ supported: true, message: null, printers: [
          { name: "Microsoft Print to PDF", isDefault: true, paperSources: ["Automatically Select"] },
          { name: "POS-80", isDefault: false, paperSources: ["Document[Feed, Cut]", "Document[No Feed, No Cut]"] },
        ] });
      }
      if (url === "/api/device-settings" && init?.method === "PUT") {
        saved.push(JSON.parse(String(init.body)));
        return reply({ operationId: "op", points: 1, message: "تم الحفظ." });
      }
      return reply({});
    }));
    render(<DeviceInitialValuesScreen session={session} user={makeUser(["Devices.ConfigureCurrent"])} onBack={() => {}} />);
    await openSection(/^طابعة الوصولات ودرج النقود/);

    expect((await screen.findByRole("radio", { name: /ESC\/POS/ }) as HTMLInputElement).checked).toBe(true);
    await userEvent.click(screen.getByRole("radio", { name: /أمر طباعة فارغ/ }));
    const printer = await screen.findByRole("combobox", { name: "طابعة الوصولات" }) as HTMLSelectElement;
    // «تلقائي» يعرض مصادر الطابعة التي سيختارها برنامج الفرع (التي فيها No Cut No Feed).
    expect(screen.getAllByRole("option", { name: "Document[No Feed, No Cut]" })).toHaveLength(2);
    fireEvent.change(printer, { target: { value: "POS-80" } });
    fireEvent.change(screen.getByRole("combobox", { name: "مصدر الورق لطباعة الوصل وقصه" }), { target: { value: "Document[Feed, Cut]" } });
    fireEvent.change(screen.getByRole("combobox", { name: "مصدر الورق لفتح الدرج" }), { target: { value: "Document[No Feed, No Cut]" } });
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(saved).toHaveLength(1));
    expect(saved[0]).toEqual(expect.objectContaining({ values: {
      [CASH_DRAWER_MODE]: "emptyPrint",
      [CASH_DRAWER_PRINTER]: "POS-80",
      [RECEIPT_PAPER_SOURCE]: "Document[Feed, Cut]",
      [CASH_DRAWER_PAPER_SOURCE]: "Document[No Feed, No Cut]",
    } }));
  });

  it("fills the point picker with distinct entries", async () => {
    stubServer({
      points: [
        point("old", "Labtop", 1, false),
        point("d1", "Labtop", 1, false, true),
        point("older", "Labtop", 1, false),
        point("s1", "Sharbel", 1, false),
      ],
      canManageAll: true,
      notice: null,
    });
    render(<DeviceInitialValuesScreen session={session} user={makeUser(["Devices.ManageAll"])} onBack={() => {}} />);
    await openSection(/^شاشة الزبون/);

    const picker = await screen.findByRole("combobox") as HTMLSelectElement;
    await waitFor(() => expect(picker.value).toBe("d1"));
    expect(screen.getAllByRole("option", { name: /كاونتر 1 - Labtop/ })).toHaveLength(1);
    expect(screen.getByRole("option", { name: "كاونتر 1 - Labtop — النقطة الحالية" })).toBeTruthy();
    expect(screen.getByRole("option", { name: "كاونتر 1 - Sharbel" })).toBeTruthy();
  });
});

describe("HomeScreen settings menu", () => {
  it("shows one initial values entry to a supervisor and hides settings from a cashier", async () => {
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, status: 200, json: async () => ({}) })));
    const { unmount } = render(
      <HomeScreen session={session} user={makeUser(["Devices.ConfigureCurrent"])} pending={false} onLogout={() => {}} onReset={() => {}} />,
    );
    await userEvent.click(screen.getByRole("button", { name: /الإعدادات/ }));
    expect(screen.getByRole("button", { name: "القيم الأولية" })).toBeTruthy();
    expect(screen.queryByRole("button", { name: "إعدادات نقاط الفروع" })).toBeNull();
    unmount();

    render(<HomeScreen session={session} user={makeUser(["POS.Sell"])} pending={false} onLogout={() => {}} onReset={() => {}} />);
    expect(screen.queryByRole("button", { name: /الإعدادات/ })).toBeNull();
  });

  it("returns to the home menu from the initial values screen on the home button", async () => {
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, status: 200, json: async () => ({ points: [], canManageAll: false, notice: null }) })));
    render(<HomeScreen session={session} user={makeUser(["Devices.ConfigureCurrent"])} pending={false} onLogout={() => {}} onReset={() => {}} />);
    await userEvent.click(screen.getByRole("button", { name: /الإعدادات/ }));
    await userEvent.click(screen.getByRole("button", { name: "القيم الأولية" }));
    expect(screen.queryByRole("button", { name: "القيم الأولية" })).toBeNull();
    act(() => { window.dispatchEvent(new Event("xtrapos-home")); });
    expect(await screen.findByRole("button", { name: /الإعدادات/ })).toBeTruthy();
  });
});
