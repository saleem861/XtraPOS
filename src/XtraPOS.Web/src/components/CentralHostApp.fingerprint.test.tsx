import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CentralHostApp } from "./CentralHostApp";

const device = {
  deviceId: "11111111-1111-1111-1111-111111111111",
  businessId: "22222222-2222-2222-2222-222222222222",
  branchId: "33333333-3333-3333-3333-333333333333",
  stationId: "11111111-1111-1111-1111-111111111111",
  deviceName: "موبايل 1",
  deviceType: "POS",
  deviceToken: "phone-token",
  registeredAt: "2026-12-03T10:00:00Z",
  businessName: "شربل",
  branchName: "Labtop",
  branchType: "Retail",
  stationName: "موبايل 1",
  stationNumber: 1,
  follower: true,
};

function reply(body: unknown, status = 200) {
  return Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
}

function stub() {
  vi.stubGlobal("fetch", vi.fn((url: string) => {
    if (url === "/api/central-host/status") return reply({ mode: "PublicSite", configured: true, publicOrigin: window.location.origin, databaseName: null, setupTokenPending: false, companyJoin: true });
    if (url === "/api/central-host/devices/current") return reply(device);
    if (url === "/api/central-host/auth/me") return reply({}, 401);
    if (url === "/api/central-host/auth/login") {
      return reply({ user: { userId: "u1", username: "905017083", displayName: "سليم", roles: [], permissions: [], businessName: "شربل", branchName: "Labtop", stationName: "موبايل 1", deviceName: "موبايل 1" } });
    }
    return reply({});
  }));
}

function platformAuthenticator(available: boolean) {
  vi.stubGlobal("PublicKeyCredential", { isUserVerifyingPlatformAuthenticatorAvailable: () => Promise.resolve(available) });
  Object.defineProperty(window.navigator, "credentials", { value: { create: vi.fn(), get: vi.fn() }, configurable: true });
}

beforeEach(() => {
  localStorage.clear();
  localStorage.setItem("xtrapos.centralHost.device", JSON.stringify(device));
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("fingerprint login on the phone (legacy app)", () => {
  it("offers fingerprint login on this phone once it was enabled", async () => {
    stub();
    platformAuthenticator(true);
    localStorage.setItem(`xtrapos.centralHost.passkey.${device.deviceId}`, "سليم");
    render(<CentralHostApp phone />);
    expect(await screen.findByRole("button", { name: "الدخول بالبصمة (سليم)" })).toBeTruthy();
  });

  it("hides it where the phone has no fingerprint or face", async () => {
    stub();
    platformAuthenticator(false);
    localStorage.setItem(`xtrapos.centralHost.passkey.${device.deviceId}`, "سليم");
    render(<CentralHostApp phone />);
    await screen.findByRole("button", { name: "دخول" });
    expect(screen.queryByRole("button", { name: /الدخول بالبصمة/ })).toBeNull();
  });

  it("asks once to enable it after a password login, and «ليس الآن» is remembered", async () => {
    stub();
    platformAuthenticator(true);
    render(<CentralHostApp phone />);
    await userEvent.type(await screen.findByLabelText("اسم المستخدم"), "905017083");
    await userEvent.type(screen.getByLabelText("كلمة المرور"), "pw");
    await userEvent.click(screen.getByRole("button", { name: "دخول" }));
    expect(await screen.findByRole("button", { name: "تفعيل الدخول بالبصمة" })).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "ليس الآن" }));
    expect(localStorage.getItem(`xtrapos.centralHost.passkeyDismissed.${device.deviceId}`)).toBe("1");
  });
});
