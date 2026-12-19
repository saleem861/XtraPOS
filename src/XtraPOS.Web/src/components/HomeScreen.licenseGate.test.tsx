import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { HomeScreen } from "./HomeScreen";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const session = {
  deviceId: "d1",
  businessId: "b1",
  branchId: "br1",
  stationId: "s1",
  deviceName: "PC",
  deviceType: "POS",
  deviceToken: "t",
  registeredAt: "2026-12-01T00:00:00Z",
  businessName: "شركة التجربة",
  branchName: "الفرع",
} as unknown as DeviceSession;

function user(admin: boolean): CurrentUser {
  return {
    userId: "u1",
    username: "u",
    displayName: "مستخدم",
    branchName: "الفرع",
    stationName: "كاونتر",
    deviceName: "PC",
    roles: [],
    permissions: admin ? ["System.Administer"] : ["Items.View"],
  } as unknown as CurrentUser;
}

function stubGate(body: unknown, status = 200) {
  vi.stubGlobal("fetch", vi.fn((url: string) =>
    Promise.resolve(url === "/api/license-gate"
      ? new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } })
      : new Response("{}", { status: 200, headers: { "Content-Type": "application/json" } }))));
}

const blocked = {
  state: "NotActivated",
  blocked: true,
  message: "هذا الحاسوب غير مفعّل بترخيص VellPOS.",
  companyName: null,
  expiresAt: null,
  legacy: false,
};

describe("license gate on the home screen", () => {
  it("replaces the home screen and offers activation to the admin", async () => {
    stubGate(blocked);
    render(<HomeScreen session={session} user={user(true)} pending={false} onLogout={() => {}} onReset={() => {}} />);
    expect(await screen.findByText("هذا الحاسوب غير مفعّل بترخيص VellPOS.")).toBeTruthy();
    expect(screen.getByRole("button", { name: "ترخيص VellPOS" })).toBeTruthy();
    expect(screen.queryByText("نقطة البيع")).toBeNull();
  });

  it("tells a cashier to ask the admin", async () => {
    stubGate({ ...blocked, state: "Expired", message: "انتهى الترخيص. تواصل مع مزوّد الخدمة." });
    render(<HomeScreen session={session} user={user(false)} pending={false} onLogout={() => {}} onReset={() => {}} />);
    expect(await screen.findByText("انتهى الترخيص. تواصل مع مزوّد الخدمة.")).toBeTruthy();
    expect(screen.getByText("اطلب من مدير النظام تفعيل الترخيص أو تجديده.")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "ترخيص VellPOS" })).toBeNull();
  });

  it("re-checks with the site and opens when the device is licensed", async () => {
    const fetchMock = vi.fn((url: string) =>
      Promise.resolve(new Response(JSON.stringify(url === "/api/license-gate/refresh" ? { ...blocked, state: "Licensed", blocked: false } : blocked), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      })));
    vi.stubGlobal("fetch", fetchMock);
    render(<HomeScreen session={session} user={user(false)} pending={false} onLogout={() => {}} onReset={() => {}} />);
    await screen.findByText("هذا الحاسوب غير مفعّل بترخيص VellPOS.");
    screen.getByRole("button", { name: "إعادة الفحص" }).click();
    await vi.waitFor(() => expect(screen.queryByText("هذا الحاسوب غير مفعّل بترخيص VellPOS.")).toBeNull());
    expect(fetchMock).toHaveBeenCalledWith("/api/license-gate/refresh", expect.objectContaining({ method: "POST" }));
  });

  it("keeps working when the gate allows it or does not exist", async () => {
    stubGate({ ...blocked, state: "Legacy", blocked: false, legacy: true });
    render(<HomeScreen session={session} user={user(true)} pending={false} onLogout={() => {}} onReset={() => {}} />);
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.queryByText("هذا الحاسوب غير مفعّل بترخيص VellPOS.")).toBeNull();

    cleanup();
    stubGate({}, 404);
    render(<HomeScreen session={session} user={user(true)} pending={false} onLogout={() => {}} onReset={() => {}} />);
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("shows the membership card on the phone home only, opening the card page inside the app", async () => {
    stubGate({}, 404);
    render(<HomeScreen session={session} user={user(false)} pending={false} onLogout={() => {}} onReset={() => {}} />);
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(screen.queryByRole("button", { name: /^العضوية/ })).toBeNull();

    cleanup();
    const assign = vi.fn();
    vi.stubGlobal("location", { ...window.location, assign });
    render(<HomeScreen session={session} user={user(false)} pending={false} onLogout={() => {}} onReset={() => {}} onInventory={() => {}} />);
    await new Promise((resolve) => setTimeout(resolve, 0));
    screen.getByRole("button", { name: /^العضوية/ }).click();
    expect(assign).toHaveBeenCalledWith("/membership/card?app=1");
  });
});
