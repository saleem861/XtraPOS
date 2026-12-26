import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CentralHostApp } from "./CentralHostApp";

const android = "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Mobile Safari/537.36";
const link = "https://wa.me/972593676848?text=VS-ABCDEFGH";
const device = {
  deviceId: "11111111-1111-1111-1111-111111111111", businessId: "22222222-2222-2222-2222-222222222222", branchId: "b1", stationId: "11111111-1111-1111-1111-111111111111",
  deviceName: "موبايل 9", deviceType: "POS", deviceToken: "phone-token", registeredAt: "2026-12-26T08:00:00Z", businessName: "عالم المدخن", branchName: "الفرع الأول", branchType: "Retail", stationName: "موبايل 9", stationNumber: 9,
};
const user = { userId: "u1", username: "yazan", displayName: "يزن", roles: [], permissions: ["Inventory.Count"], businessName: "عالم المدخن", branchName: "الفرع الأول", stationName: "موبايل 9", deviceName: "موبايل 9" };
const company = { companyName: "عالم المدخن", joinCode: "XT-1", pairingToken: "pair-1", nextPosNumber: 9, branches: [{ branchId: "b1", branchName: "الفرع الأول", businessName: "عالم المدخن" }] };

type Call = { url: string; body: Record<string, unknown>; headers: Record<string, string> };

function server(answers: { check: () => unknown; login?: (body: Record<string, unknown>) => [unknown, number?]; linked?: boolean; restore?: unknown }) {
  const calls: Call[] = [];
  vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
    const body = init?.body ? JSON.parse(String(init.body)) as Record<string, unknown> : {};
    calls.push({ url: String(url), body, headers: Object.fromEntries(new Headers(init?.headers).entries()) });
    const reply = (value: unknown, status = 200) => new Response(JSON.stringify(value), { status });
    if (url === "/api/central-host/status") return reply({ mode: "PublicSite", configured: true, companyJoin: true, staffEntry: true, publicOrigin: window.location.origin });
    if (url === "/api/central-host/devices/current") return reply(device);
    if (url === "/api/central-host/devices/restore") return answers.restore ? reply(answers.restore) : new Response(null, { status: 204 });
    if (url === "/api/central-host/auth/me") return reply({}, 401);
    if (url === "/api/central-host/staff-entry") return reply({ id: "e1", link });
    if (url === "/api/central-host/staff-entry/e1") return reply(answers.check());
    if (url === "/api/central-host/devices") return reply(device);
    if (url === "/api/central-host/auth/login/whatsapp") return reply(...(answers.login?.(body) ?? [{ user }]) as [unknown, number?]);
    if (String(url).startsWith("/api/license-gate")) return reply({ blocked: false });
    return reply({});
  }));
  return calls;
}

const sent = (calls: Call[], url: string) => calls.filter((call) => call.url === url);

beforeEach(() => {
  localStorage.clear();
  Object.defineProperty(window.navigator, "userAgent", { value: android, configurable: true });
  vi.spyOn(window.screen, "width", "get").mockReturnValue(390);
});

afterEach(() => {
  cleanup();
  window.history.replaceState(null, "", "/");
  delete (window.navigator as unknown as Record<string, unknown>).userAgent;
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("staff phone entry", () => {
  it("links a new phone and enters from the follower path, without a licence or company code", async () => {
    let arrived = false;
    const calls = server({ check: () => (arrived ? { status: "Ready", companies: [company] } : { status: "Pending", companies: [] }) });
    render(<CentralHostApp phone mobile />);
    await userEvent.click(await screen.findByRole("button", { name: /جهاز تابع/ }));
    await userEvent.click(screen.getByRole("button", { name: "البدء بالإعداد" }));
    await userEvent.click(screen.getByRole("button", { name: /الدخول برسالة واتساب/ }));
    await userEvent.click(screen.getByRole("button", { name: "فتح واتساب" }));
    expect((await screen.findByRole("link", { name: "فتح واتساب" })).getAttribute("href")).toBe(link);
    expect(sent(calls, "/api/central-host/staff-entry")[0].body).toEqual({});

    arrived = true;
    document.dispatchEvent(new Event("visibilitychange"));
    expect(await screen.findByText("مرحباً يزن")).toBeTruthy();
    const register = sent(calls, "/api/central-host/devices");
    expect(register).toHaveLength(1);
    expect(register[0].body).toMatchObject({ pairingToken: "pair-1", branchId: "b1", platform: "android" });
    expect(register[0].headers["x-company-join"]).toBe("XT-1");
    expect(sent(calls, "/api/central-host/auth/login/whatsapp")[0].headers["x-device-token"]).toBe("phone-token");
    expect(localStorage.getItem("vellpos-staff-entry")).toBeNull();
  });

  it("continues after the phone closed the page during WhatsApp, and lets the employee pick a branch", async () => {
    localStorage.setItem("vellpos-staff-entry", JSON.stringify({ id: "e1", link, at: Date.now() }));
    const calls = server({ check: () => ({ status: "Ready", companies: [{ ...company, branches: [...company.branches, { branchId: "b2", branchName: "الفرع الثاني", businessName: "عالم المدخن" }] }] }) });
    render(<CentralHostApp phone mobile />);
    await userEvent.click(await screen.findByRole("button", { name: /الفرع الثاني/ }));
    expect(await screen.findByText("مرحباً يزن")).toBeTruthy();
    expect(sent(calls, "/api/central-host/devices")[0].body.branchId).toBe("b2");
  });

  it("returns to the employee's previous point instead of taking a new number", async () => {
    window.history.replaceState(null, "", "/?staff=1");
    localStorage.setItem("vellpos-staff-entry", JSON.stringify({ id: "e1", link, at: Date.now() }));
    const old = { deviceId: "d2", branchId: "b1", branchName: "الفرع الأول", posNumber: 2, deviceName: "موبايل 2", computer: false, lastSeenAt: "2026-12-25T08:00:00Z", lastUserName: "يزن", mine: true };
    const calls = server({ check: () => ({ status: "Ready", companies: [{ ...company, previous: [old, { ...old, deviceId: "pc", deviceName: "كاونتر 3", computer: true }] }] }) });
    render(<CentralHostApp phone mobile />);
    await userEvent.click(await screen.findByRole("button", { name: /موبايل 2/ }));
    expect(screen.queryByRole("button", { name: /كاونتر 3/ })).toBeNull();
    expect(await screen.findByText("مرحباً يزن")).toBeTruthy();
    const register = sent(calls, "/api/central-host/devices");
    expect(register).toHaveLength(1);
    expect(register[0].body).toEqual({ pairingToken: "pair-1", branchId: "b1", previousDeviceId: "d2", platform: "android" });
  });

  it("gives a new number only when the employee asks for it", async () => {
    window.history.replaceState(null, "", "/?staff=1");
    localStorage.setItem("vellpos-staff-entry", JSON.stringify({ id: "e1", link, at: Date.now() }));
    const old = { deviceId: "d2", branchId: "b1", branchName: "الفرع الأول", posNumber: 2, deviceName: "موبايل 2", computer: false, lastSeenAt: null, lastUserName: "يزن", mine: true };
    const calls = server({ check: () => ({ status: "Ready", companies: [{ ...company, previous: [old] }] }) });
    render(<CentralHostApp phone mobile />);
    await userEvent.click(await screen.findByRole("button", { name: "جهاز جديد برقم جديد" }));
    expect(await screen.findByText("مرحباً يزن")).toBeTruthy();
    expect(sent(calls, "/api/central-host/devices")[0].body).not.toHaveProperty("previousDeviceId");
  });

  it("explains an unknown number and starts over", async () => {
    window.history.replaceState(null, "", "/?staff=1");
    localStorage.setItem("vellpos-staff-entry", JSON.stringify({ id: "e1", link, at: Date.now() }));
    server({ check: () => ({ status: "Unknown", companies: [] }) });
    render(<CentralHostApp phone mobile />);
    expect((await screen.findByRole("alert")).textContent).toContain("إدارة المستخدمين");
    expect(screen.getByRole("button", { name: "فتح واتساب" })).toBeTruthy();
    expect(localStorage.getItem("vellpos-staff-entry")).toBeNull();
  });

  it("on a linked phone asks an admin for the password and never links again", async () => {
    localStorage.setItem("xtrapos.centralHost.device", JSON.stringify(device));
    const calls = server({ check: () => ({ status: "Ready", companies: [] }), login: (body) => (body.password ? [{ user }] : [{ passwordNeeded: true }]) });
    render(<CentralHostApp phone mobile />);
    await userEvent.click(await screen.findByRole("button", { name: "الدخول برسالة واتساب" }));
    await userEvent.click(screen.getByRole("button", { name: "فتح واتساب" }));
    await userEvent.type(await screen.findByLabelText("كلمة المرور"), "pw");
    await userEvent.click(screen.getByRole("button", { name: "دخول" }));
    expect(await screen.findByText("مرحباً يزن")).toBeTruthy();
    expect(sent(calls, "/api/central-host/staff-entry/e1")[0].body).toEqual({ linked: true });
    expect(sent(calls, "/api/central-host/devices")).toHaveLength(0);
  });

  it("shows why the sign-in was refused and does not keep retrying alone", async () => {
    localStorage.setItem("xtrapos.centralHost.device", JSON.stringify(device));
    localStorage.setItem("vellpos-staff-entry", JSON.stringify({ id: "e1", link, at: Date.now() }));
    const calls = server({ check: () => ({ status: "Ready", companies: [] }), login: () => [{ message: "ليس لك صلاحية على فرع هذا الجهاز." }, 403] });
    render(<CentralHostApp phone mobile />);
    expect((await screen.findByRole("alert")).textContent).toContain("ليس لك صلاحية");
    expect(screen.getByRole("button", { name: "إعادة المحاولة" })).toBeTruthy();
    await waitFor(() => expect(sent(calls, "/api/central-host/auth/login/whatsapp")).toHaveLength(1));
  });

  it("a phone whose browser storage was cleared goes back to its own point by itself", async () => {
    const calls = server({ check: () => ({}), restore: device });
    render(<CentralHostApp phone mobile />);
    expect(await screen.findByText(/موبايل 9 \(نقطة رقم 9\)/)).toBeTruthy();
    expect(JSON.parse(localStorage.getItem("xtrapos.centralHost.device")!).deviceToken).toBe("phone-token");
    expect(sent(calls, "/api/central-host/devices")).toHaveLength(0);
  });
});
