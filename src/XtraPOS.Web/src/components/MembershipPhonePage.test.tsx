import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { MembershipPhonePage, phoneNavigation } from "./MembershipPhonePage";

describe("MembershipPhonePage", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    document.cookie = "xtrapos-membership=; xtrapos-membership-csrf=; Max-Age=0";
  });

  it("verifies automatically when a session exists and does not ask for confirmation", async () => {
    document.cookie = "xtrapos-membership=session; xtrapos-membership-csrf=csrf";
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (String(url).endsWith("/complete")) {
        expect(init?.method).toBe("POST");
        return { ok: true, json: async () => ({ status: "Verified" }) };
      }
      return { ok: true, json: async () => ({ status: "Pending" }) };
    }));
    render(<MembershipPhonePage pathname="/membership/verify/opaque-token" />);
    expect(screen.queryByRole("button", { name: "تأكيد" })).toBeNull();
    await waitFor(() => expect(screen.getByText("تم التحقق بنجاح")).toBeTruthy());
    expect(screen.getByRole("img", { name: "تم بنجاح" })).toBeTruthy();
  });

  it("shows provider login when the server has no membership session", async () => {
    document.cookie = "xtrapos-membership-csrf=csrf";
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      if (String(url).endsWith("/complete")) {
        return { ok: false, json: async () => ({ code: "MEMBERSHIP_SESSION_REQUIRED" }) };
      }
      if (String(url).endsWith("/config")) return { ok: true, json: async () => ({ appleLoginEnabled: true }) };
      return { ok: true, json: async () => ({ status: "Pending" }) };
    }));
    render(<MembershipPhonePage pathname="/membership/verify/opaque-token" />);
    await waitFor(() => expect(screen.getByText("سجّل دخولك لإتمام التحقق من عضويتك.")).toBeTruthy());
    expect(screen.getByRole("link", { name: /Google/ }).getAttribute("href")).toContain("return=%2Fmembership%2Fverify%2Fopaque-token");
    await waitFor(() => expect(screen.getByRole("link", { name: /Apple/ }).getAttribute("href")).toContain("return=%2Fmembership%2Fverify%2Fopaque-token"));
    expect(screen.queryByText("تم التحقق بنجاح")).toBeNull();
  });

  it("shows only the success screen when the sign-in returns verified", () => {
    window.history.pushState({}, "", "/membership/counter/opaque-token?verified=1");
    const fetchMock = vi.fn(async (_url: string) => ({ ok: true, json: async () => ({}) }));
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipPhonePage pathname="/membership/counter/opaque-token" />);
    expect(screen.getByText("تم التحقق بنجاح")).toBeTruthy();
    expect(screen.queryByRole("link", { name: /Google/ })).toBeNull();
    expect(fetchMock.mock.calls.some(([url]) => String(url).includes("/complete"))).toBe(false);
    window.history.pushState({}, "", "/");
  });

  it("tells the customer the seller is finishing the registration for an unknown account", () => {
    window.history.pushState({}, "", "/membership/counter/opaque-token?unlinked=1");
    vi.stubGlobal("fetch", vi.fn(async () => ({ ok: false, json: async () => ({}) })));
    render(<MembershipPhonePage pathname="/membership/counter/opaque-token" />);
    expect(screen.getByText("تم التحقق من حسابك")).toBeTruthy();
    window.history.pushState({}, "", "/");
  });

  it("shows the shop and branch names on the success screen", async () => {
    document.cookie = "xtrapos-membership=session; xtrapos-membership-csrf=csrf";
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      if (String(url).endsWith("/complete")) return { ok: true, json: async () => ({ status: "Verified" }) };
      return { ok: true, json: async () => ({ status: "Pending", shopName: "محلات النور", branchName: "فرع الرملة" }) };
    }));
    render(<MembershipPhonePage pathname="/membership/verify/opaque-token" />);
    await waitFor(() => expect(screen.getByText("تم التحقق بنجاح")).toBeTruthy());
    expect(screen.getByText("محلات النور")).toBeTruthy();
    expect(screen.getByText("فرع الرملة")).toBeTruthy();
    expect(screen.getByText("عضويتك لدى")).toBeTruthy();
  });

  it("reads the shop name for the success screen after sign-in without completing again", async () => {
    window.history.pushState({}, "", "/membership/counter/opaque-token?verified=1");
    const fetchMock = vi.fn(async (_url: string) => ({ ok: true, json: async () => ({ status: "Pending", shopName: "محلات النور" }) }));
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipPhonePage pathname="/membership/counter/opaque-token" />);
    await waitFor(() => expect(screen.getByText("محلات النور")).toBeTruthy());
    expect(screen.getByText("تم التحقق بنجاح")).toBeTruthy();
    expect(fetchMock.mock.calls.some(([url]) => String(url).includes("/complete"))).toBe(false);
    window.history.pushState({}, "", "/");
  });

  it("keeps the success screen without a shop plate when the name is unknown", async () => {
    document.cookie = "xtrapos-membership=session; xtrapos-membership-csrf=csrf";
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      if (String(url).endsWith("/complete")) return { ok: true, json: async () => ({ status: "Verified" }) };
      return { ok: true, json: async () => ({ status: "Pending" }) };
    }));
    render(<MembershipPhonePage pathname="/membership/verify/opaque-token" />);
    await waitFor(() => expect(screen.getByText("تم التحقق بنجاح")).toBeTruthy());
    expect(screen.queryByText("عضويتك لدى")).toBeNull();
  });

  it("opens Google right away for the counter code, without a continue tap", async () => {
    document.cookie = "xtrapos-membership-csrf=csrf";
    const go = vi.spyOn(phoneNavigation, "go").mockImplementation(() => undefined);
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      if (String(url).endsWith("/complete")) return { ok: false, json: async () => ({ code: "MEMBERSHIP_SESSION_REQUIRED" }) };
      return { ok: true, json: async () => ({ status: "Pending" }) };
    }));
    render(<MembershipPhonePage pathname="/membership/counter/opaque-token" />);
    await waitFor(() => expect(go).toHaveBeenCalledWith("/api/membership/auth/google/start?return=%2Fmembership%2Fcounter%2Fopaque-token"));
    go.mockRestore();
  });

  it("a remembered phone is sent straight to the sale, with a not-me option", async () => {
    document.cookie = "xtrapos-membership-csrf=csrf";
    const go = vi.spyOn(phoneNavigation, "go").mockImplementation(() => undefined);
    const fetchMock = vi.fn(async (url: string) => {
      if (String(url).endsWith("/complete")) return { ok: true, json: async () => ({ status: "Sent" }) };
      return { ok: true, json: async () => ({ status: "Pending" }) };
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipPhonePage pathname="/membership/counter/opaque-token" />);
    await waitFor(() => expect(screen.getByText("تم التحقق بنجاح")).toBeTruthy());
    expect(go).not.toHaveBeenCalled();
    screen.getByRole("button", { name: /لست أنا/ }).click();
    await waitFor(() => expect(go).toHaveBeenCalled());
    expect(fetchMock.mock.calls.some(([url]) => String(url) === "/api/membership/forget")).toBe(true);
    go.mockRestore();
  });
});
