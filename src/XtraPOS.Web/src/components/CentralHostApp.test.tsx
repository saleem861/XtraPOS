import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CentralHostApp, followerSells } from "./CentralHostApp";
import { mobilePlatform, normalizeAddress, resetPhoneUi } from "../centralHost/mobile";

type Call = { url: string; method: string; body: string; headers: Record<string, string> };

function reply(body: unknown, status = 200) {
  return Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
}

const androidAgent = "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Mobile Safari/537.36";
const device = {
  deviceId: "11111111-1111-1111-1111-111111111111",
  businessId: "22222222-2222-2222-2222-222222222222",
  branchId: "33333333-3333-3333-3333-333333333333",
  stationId: "11111111-1111-1111-1111-111111111111",
  deviceName: "موبايل 9",
  deviceType: "POS",
  deviceToken: "phone-token",
  registeredAt: "2026-11-30T10:00:00Z",
  businessName: "شربل",
  branchName: "Labtop",
  branchType: "Retail",
  stationName: "موبايل 9",
  stationNumber: 9,
};

function stub(handler: (call: Call) => Promise<Response> | undefined) {
  const calls: Call[] = [];
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    const call = {
      url: String(url),
      method: init?.method ?? "GET",
      body: String(init?.body ?? ""),
      headers: Object.fromEntries(new Headers(init?.headers).entries()),
    };
    calls.push(call);
    return handler(call) ?? reply({});
  }));
  return calls;
}

function asPhone() {
  Object.defineProperty(window.navigator, "userAgent", { value: androidAgent, configurable: true });
}

beforeEach(() => {
  localStorage.clear();
});

afterEach(() => {
  cleanup();
  resetPhoneUi();
  delete (window.navigator as unknown as Record<string, unknown>).userAgent;
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("central host (note 21)", () => {
  it("recognizes Android and iOS phones, and keeps addresses to https origins", () => {
    expect(mobilePlatform(androidAgent, "Linux armv8l", 5)).toBe("android");
    expect(mobilePlatform("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X)", "iPhone", 5)).toBe("ios");
    expect(mobilePlatform("Mozilla/5.0 (Macintosh)", "MacIntel", 5)).toBe("ios");
    expect(mobilePlatform("Mozilla/5.0 (Windows NT 10.0; Win64; x64)", "Win32", 0)).toBeNull();
    expect(normalizeAddress("app.vellpos.com")).toBe("https://app.vellpos.com");
    expect(normalizeAddress("http://app.vellpos.com")).toBeNull();
    expect(normalizeAddress("http://192.168.0.10:47336", true)).toBe("http://192.168.0.10:47336");
    expect(normalizeAddress("https://app.vellpos.com/x")).toBeNull();
  });

  it("offers another shop on a device its manager stopped, instead of a dead end", async () => {
    asPhone();
    localStorage.setItem("xtrapos.centralHost.device", JSON.stringify({ ...device, follower: true }));
    stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "CentralHost", configured: true, publicOrigin: "https://app.vellpos.com", databaseName: "c", setupTokenPending: false });
      if (call.url === "/api/central-host/devices/current") return reply({ message: "أوقف المدير هذا الجهاز" }, 423);
      if (call.url === "/api/cloud/status") return reply({ available: true, newShops: true });
      return undefined;
    });
    render(<CentralHostApp phone mobile />);
    expect((await screen.findByRole("link", { name: "استخدام هذا الجهاز في محل آخر" })).getAttribute("href")).toBe("/start");
    expect(screen.getByText("أوقف المدير هذا الجهاز")).toBeTruthy();
    expect(screen.getByRole("button", { name: "إعادة المحاولة" })).toBeTruthy();
  });

  it("after signing out offers this shop and another company by WhatsApp, and resumes a message already sent", async () => {
    asPhone();
    localStorage.setItem("xtrapos.centralHost.device", JSON.stringify({ ...device, follower: true }));
    stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "CentralHost", configured: true, publicOrigin: "https://app.vellpos.com", databaseName: "c", setupTokenPending: false, staffEntry: true });
      if (call.url === "/api/central-host/devices/current") return reply(device);
      if (call.url === "/api/central-host/auth/me") return reply({}, 401);
      if (call.url === "/api/cloud/status") return reply({ available: true, newShops: true });
      if (call.url === "/api/cloud/notice") return reply({ state: "Trial", daysLeft: 5, waiting: false });
      return undefined;
    });
    const navigate = vi.fn();
    const first = render(<CentralHostApp phone mobile onNavigate={navigate} />);
    expect((await screen.findByRole("link", { name: /شركة أخرى برسالة واتساب/ })).getAttribute("href")).toBe("/start");
    expect(screen.getByRole("button", { name: "الدخول برسالة واتساب" })).toBeTruthy();
    first.unmount();
    // الصفحة فُتحت ولم تُرسل رسالة: شاشة الدخول كما هي.
    localStorage.setItem("vellpos-cloud-entry", JSON.stringify({ id: "e1", link: "https://wa.me/1", at: Date.now() }));
    const second = render(<CentralHostApp phone mobile onNavigate={navigate} />);
    await screen.findByRole("button", { name: "الدخول برسالة واتساب" });
    expect(navigate).not.toHaveBeenCalled();
    second.unmount();
    localStorage.setItem("vellpos-cloud-entry", JSON.stringify({ id: "e1", link: "https://wa.me/1", at: Date.now(), sent: true }));
    render(<CentralHostApp phone mobile onNavigate={navigate} />);
    await waitFor(() => expect(navigate).toHaveBeenCalledWith("/start"));
  });

  it("suggests the employees of the follower device while typing, and never completes the text itself", async () => {
    asPhone();
    resetPhoneUi(true);
    localStorage.setItem("xtrapos.centralHost.device", JSON.stringify({ ...device, follower: true }));
    const calls = stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "CentralHost", configured: true, publicOrigin: "https://app.vellpos.com", databaseName: "c", setupTokenPending: false });
      if (call.url === "/api/central-host/devices/current") return reply(device);
      if (call.url === "/api/central-host/auth/me") return reply({}, 401);
      if (call.url === "/api/auth/login-employees") return reply([{ number: "1", name: "المدير" }, { number: "0591111111", name: "ميسا" }, { number: "0592222222", name: "أريج" }]);
      return undefined;
    });
    render(<CentralHostApp phone mobile />);
    const field = await screen.findByRole("combobox", { name: /اسم المستخدم/ }) as HTMLInputElement;
    await userEvent.type(field, "059");
    expect((await screen.findAllByRole("option")).map((option) => option.textContent)).toEqual(["0591111111ميسا", "0592222222أريج"]);
    expect(field.value).toBe("059");
    await userEvent.click(screen.getByRole("option", { name: /أريج/ }));
    expect(field.value).toBe("0592222222");
    expect(document.activeElement?.id).toBe("employee-login-password");
    const requests = calls.filter((call) => call.url === "/api/auth/login-employees");
    expect(requests).toHaveLength(1);
    expect(requests[0].headers["x-device-kind"]).toBe("Follower");
    await userEvent.click(screen.getByRole("button", { name: "إظهار لوحة الأحرف" }));
    expect(field.inputMode).toBe("text");
    await userEvent.click(screen.getByRole("button", { name: "إظهار لوحة الأرقام" }));
    expect(field.inputMode).toBe("numeric");
  });

  it("first setup sends the database address and name the user entered, with the setup token", async () => {
    const calls = stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "CentralHost", configured: false, publicOrigin: null, databaseName: null, setupTokenPending: true });
      if (call.url === "/api/central-host/setup") return reply({ configured: true, publicOrigin: "https://app.vellpos.com" });
      return undefined;
    });
    render(<CentralHostApp />);
    await screen.findByText("إعداد VellPOS مركزي");
    await userEvent.type(screen.getByLabelText(/رمز الإعداد/), "token-123");
    await userEvent.type(screen.getByLabelText("عنوان خادم قاعدة البيانات"), "69.30.235.148");
    await userEvent.type(screen.getByLabelText("المنفذ"), "10173");
    const name = screen.getByLabelText("اسم قاعدة المركز");
    await userEvent.clear(name);
    await userEvent.type(name, "SharbelCentral");
    await userEvent.type(screen.getByLabelText("مستخدم قاعدة البيانات"), "central_user");
    await userEvent.type(screen.getByLabelText("كلمة مرور قاعدة البيانات"), "secret");
    await userEvent.click(screen.getByRole("button", { name: "اختبار الاتصال وحفظ" }));

    const setup = calls.find((call) => call.url === "/api/central-host/setup");
    expect(setup).toBeTruthy();
    expect(JSON.parse(setup!.body)).toMatchObject({
      setupToken: "token-123",
      server: "69.30.235.148",
      port: 10173,
      databaseName: "SharbelCentral",
      username: "central_user",
      password: "secret",
      publicOrigin: window.location.origin,
    });
  });

  it("a phone follows the central system: manager, original branch, new number and name, then the employee works on the central", async () => {
    asPhone();
    const calls = stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "CentralHost", configured: true, publicOrigin: window.location.origin, databaseName: "XtraPOS_Central", setupTokenPending: false });
      if (call.url === "/api/central-host/pairing") {
        return reply({ pairingToken: "pair-1", nextPosNumber: 9, branches: [
          { branchId: device.branchId, branchName: "Labtop", businessName: "شربل" },
          { branchId: "44444444-4444-4444-4444-444444444444", branchName: "Asus", businessName: "شربل" },
        ] });
      }
      if (call.url === "/api/central-host/devices") return reply(device);
      if (call.url === "/api/central-host/auth/login") {
        return reply({ user: { userId: "u1", username: "cashier", displayName: "كاشير", roles: [], permissions: ["Inventory.Count"], businessName: "شربل", branchName: "Labtop", stationName: "موبايل 9", deviceName: "موبايل 9" } });
      }
      if (call.url.startsWith("/api/inventory/configuration")) {
        return reply({ businessDate: "2026-11-30", periodType: "AM", cutoff: "16:00", pageCount: 12, defaultPage: 1, importantItems: 0, pageItems: [] });
      }
      return undefined;
    });
    render(<CentralHostApp onNavigate={() => undefined} />);

    await userEvent.click(await screen.findByRole("button", { name: /نعم، يتبع إدارة مركزية/ }));
    expect((screen.getByLabelText("عنوان المركز") as HTMLInputElement).value).toBe(window.location.origin);
    await userEvent.click(screen.getByRole("button", { name: "متابعة" }));

    await userEvent.type(await screen.findByLabelText("مدير المركز"), "manager");
    await userEvent.type(screen.getByLabelText("كلمة المرور"), "pw");
    await userEvent.click(screen.getByRole("button", { name: "متابعة" }));

    await screen.findByText("الفرع الأصيل");
    expect(screen.getByText(/رقم النقطة الجديد: 9/)).toBeTruthy();
    expect((screen.getByLabelText("اسم هذا الجهاز") as HTMLInputElement).value).toBe("موبايل 9");
    await userEvent.click(screen.getByRole("button", { name: /Labtop/ }));
    await userEvent.click(screen.getByRole("button", { name: "إنهاء الإعداد" }));

    const register = calls.find((call) => call.url === "/api/central-host/devices");
    expect(JSON.parse(register!.body)).toEqual({ pairingToken: "pair-1", branchId: device.branchId, deviceName: "موبايل 9", platform: "android" });
    expect(JSON.parse(localStorage.getItem("xtrapos.centralHost.device")!).deviceToken).toBe("phone-token");

    await screen.findByText("تسجيل الدخول");
    await userEvent.type(screen.getByLabelText("اسم المستخدم"), "cashier");
    await userEvent.type(screen.getByLabelText("كلمة المرور"), "pw");
    await userEvent.click(screen.getByRole("button", { name: "دخول" }));

    const login = calls.find((call) => call.url === "/api/central-host/auth/login");
    expect(login!.headers["x-device-id"]).toBe(device.deviceId);
    expect(login!.headers["x-device-token"]).toBe("phone-token");
    expect(login!.headers["x-device-kind"]).toBe("Follower");
    await screen.findByRole("button", { name: /^الجرد/ });
    const inventory = calls.find((call) => call.url.startsWith("/api/inventory/configuration"));
    expect(inventory!.headers["x-device-token"]).toBe("phone-token");
  });

  it("a small phone opens the branch home screen with «الجرد» first, and «الجرد» opens the mobile inventory app", async () => {
    localStorage.setItem("xtrapos.centralHost.device", JSON.stringify(device));
    const user = {
      userId: "u1", username: "cashier", displayName: "كاشير", roles: [], permissions: ["Items.View", "Inventory.Count", "Customers.View"],
      businessName: "شربل", branchName: "Labtop", stationName: "موبايل 9", deviceName: "موبايل 9",
    };
    const calls = stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "CentralHost", configured: true, publicOrigin: window.location.origin, databaseName: "XtraPOS_Central", setupTokenPending: false });
      if (call.url === "/api/central-host/devices/current") return reply(device);
      if (call.url === "/api/central-host/auth/me") return reply(user);
      if (call.url.startsWith("/api/license-gate")) return reply({ blocked: false });
      if (call.url.startsWith("/api/inventory/configuration")) {
        return reply({ businessDate: "2026-11-30", periodType: "AM", cutoff: "16:00", pageCount: 12, defaultPage: 1, importantItems: 0, pageItems: [] });
      }
      return undefined;
    });
    render(<CentralHostApp mobile onNavigate={() => undefined} />);

    expect(await screen.findByText("مرحباً كاشير")).toBeTruthy();
    const cards = [...document.querySelectorAll(".home-nav > .home-nav-card")].map((card) => card.querySelector("strong")?.textContent);
    expect(cards[0]).toBe("الجرد");
    expect(cards).toContain("نقطة البيع");
    expect(cards).toContain("الزبائن");

    expect(calls.some((call) => call.url.startsWith("/api/inventory/configuration"))).toBe(false);
    await userEvent.click(screen.getByRole("button", { name: /^الجرد/ }));
    await waitFor(() => expect(calls.some((call) => call.url.startsWith("/api/inventory/configuration"))).toBe(true));
    expect(screen.queryByText("مرحباً كاشير")).toBeNull();

    // «تحديث» على يمين «الرئيسية» (قبلها في الترتيب العربي)، وتسجيل الخروج آخر الهيدر.
    const headerButtons = [...document.querySelectorAll(".topbar-actions button")].map((button) => button.getAttribute("aria-label"));
    expect(headerButtons.indexOf("الرئيسية") - headerButtons.indexOf("تحديث")).toBe(1);
    await userEvent.click(screen.getByRole("button", { name: "الرئيسية" }));
    expect(await screen.findByText("مرحباً كاشير")).toBeTruthy();
  });

  it("a computer opening the site is also set up as a follower device", async () => {
    stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "CentralHost", configured: true, publicOrigin: window.location.origin, databaseName: "XtraPOS_Central", setupTokenPending: false });
      return undefined;
    });
    render(<CentralHostApp />);
    await screen.findByRole("button", { name: /نعم، يتبع إدارة مركزية/ });
    await userEvent.click(screen.getByRole("button", { name: "إعدادات الموقع" }));
    expect(await screen.findByRole("button", { name: "تغيير إعداد قاعدة المركز" })).toBeTruthy();
  });

  it("on the public site a phone sees the setup screen with only the follower button enabled", async () => {
    asPhone();
    stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "PublicSite", configured: true, publicOrigin: window.location.origin, databaseName: "XtraPOS_Central", setupTokenPending: false });
      return undefined;
    });
    render(<CentralHostApp phone />);
    const follower = await screen.findByRole("button", { name: /جهاز تابع/ });
    expect((follower as HTMLButtonElement).disabled).toBe(false);
    expect((screen.getByRole("button", { name: /فرع مستقل/ }) as HTMLButtonElement).disabled).toBe(true);
    expect((screen.getByRole("button", { name: /إدارة مركزية/ }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.click(follower);
    await userEvent.click(screen.getByRole("button", { name: "البدء بالإعداد" }));
    expect(await screen.findByText("هل يتبع إدارة مركزية؟")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "إعدادات الموقع" })).toBeNull();
  });

  it("a phone on a site not yet linked to the central is told to finish setup from a computer", async () => {
    asPhone();
    stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "PublicSite", configured: false, publicOrigin: window.location.origin, databaseName: null, setupTokenPending: false });
      return undefined;
    });
    render(<CentralHostApp phone />);
    expect(await screen.findByText(/أكمل إعداد الموقع من حاسوب أولاً/)).toBeTruthy();
  });

  it("a revoked phone starts the follower setup again", async () => {
    asPhone();
    localStorage.setItem("xtrapos.centralHost.device", JSON.stringify(device));
    stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "CentralHost", configured: true, publicOrigin: window.location.origin, databaseName: "XtraPOS_Central", setupTokenPending: false });
      if (call.url === "/api/central-host/devices/current") return reply({ message: "أُلغي" }, 401);
      return undefined;
    });
    render(<CentralHostApp />);
    await screen.findByRole("button", { name: /نعم، يتبع إدارة مركزية/ });
    expect(localStorage.getItem("xtrapos.centralHost.device")).toBeNull();
  });

  it("step 3: a phone opened from the company QR joins that company's central with its code", async () => {
    asPhone();
    window.history.pushState({}, "", "/?join=XJ-ABCD-EFGH");
    const calls = stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "PublicSite", configured: true, publicOrigin: window.location.origin, databaseName: null, setupTokenPending: false, companyJoin: true });
      if (call.url === "/api/central-host/company") return reply({ companyName: "شركة النور" });
      if (call.url === "/api/central-host/pairing") {
        return reply({ pairingToken: "pair-2", nextPosNumber: 4, branches: [{ branchId: device.branchId, branchName: "الرئيسي", businessName: "شركة النور" }] });
      }
      if (call.url === "/api/central-host/devices") return reply(device);
      return undefined;
    });
    try {
      render(<CentralHostApp phone onNavigate={() => undefined} />);

      const code = await screen.findByLabelText("رمز الشركة");
      expect((code as HTMLInputElement).value).toBe("XJ-ABCD-EFGH");
      await userEvent.click(screen.getByRole("button", { name: "متابعة" }));
      expect(await screen.findByText("شركة النور")).toBeTruthy();
      expect(JSON.parse(calls.find((call) => call.url === "/api/central-host/company")!.body)).toEqual({ joinCode: "XJ-ABCD-EFGH" });

      await userEvent.type(screen.getByLabelText("مدير المركز"), "manager");
      await userEvent.type(screen.getByLabelText("كلمة المرور"), "pw");
      await userEvent.click(screen.getByRole("button", { name: "متابعة" }));
      await screen.findByText(/رقم النقطة الجديد: 4/);
      expect(calls.find((call) => call.url === "/api/central-host/pairing")!.headers["x-company-join"]).toBe("XJ-ABCD-EFGH");

      await userEvent.click(screen.getByRole("button", { name: /الرئيسي/ }));
      await userEvent.click(screen.getByRole("button", { name: "إنهاء الإعداد" }));
      await screen.findByText("تسجيل الدخول");
      expect(calls.find((call) => call.url === "/api/central-host/devices")!.headers["x-company-join"]).toBe("XJ-ABCD-EFGH");
    } finally {
      window.history.pushState({}, "", "/");
    }
  });

  it("QR ربط جهاز من صفحة البائع: الموبايل يختار الفرع فقط، بلا رمز ولا مدير", async () => {
    asPhone();
    const ticket = "XQ-abcDEF123_-xyzABC456789";
    window.history.pushState({}, "", `/?link=${ticket}`);
    const calls = stub((call) => {
      if (call.url === "/api/central-host/status") return reply({ mode: "PublicSite", configured: true, publicOrigin: window.location.origin, databaseName: null, setupTokenPending: false, companyJoin: true });
      if (call.url === "/api/central-host/pairing/link") {
        return reply({ companyName: "شركة النور", pairingToken: "pair-q", nextPosNumber: 9, branches: [{ branchId: device.branchId, branchName: "الرئيسي", businessName: "شركة النور" }] });
      }
      if (call.url === "/api/central-host/devices") return reply(device);
      return undefined;
    });
    try {
      render(<CentralHostApp phone onNavigate={() => undefined} />);

      await screen.findByText(/رقم النقطة الجديد: 9/);
      expect(document.querySelector(".follower-company")?.textContent).toBe("شركة النور");
      expect(window.location.search).toBe("");
      expect(calls.find((call) => call.url === "/api/central-host/pairing/link")!.headers["x-company-join"]).toBe(ticket);
      expect(calls.some((call) => call.url === "/api/central-host/pairing")).toBe(false);

      await userEvent.click(screen.getByRole("button", { name: "إنهاء الإعداد" }));
      await screen.findByText("تسجيل الدخول");
      const register = calls.find((call) => call.url === "/api/central-host/devices")!;
      expect(register.headers["x-company-join"]).toBe(ticket);
      expect(JSON.parse(register.body)).toMatchObject({ pairingToken: "pair-q", branchId: device.branchId });
    } finally {
      window.history.pushState({}, "", "/");
    }
  });
});

describe("فرع تابع على حاسوب", () => {
  it("يبيع من الموقع العام على الحاسوب وحده، والموبايل يبقى للجرد", () => {
    expect(followerSells(true, false)).toBe(true);
    expect(followerSells(true, true)).toBe(false);
    expect(followerSells(false, false)).toBe(false);
  });
});
