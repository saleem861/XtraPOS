import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanLicenseInput, joinLink, normalizeLicenseCode } from "../api/license";
import type { DeviceSession } from "../types/setup";
import { LicenseScreen } from "./LicenseScreen";

vi.mock("qrcode", () => ({ default: { toDataURL: () => Promise.resolve("data:image/png;base64,AA==") } }));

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
  businessName: "شربل",
  branchName: "المقاطعة",
} as unknown as DeviceSession;

function reply(status: number, body: unknown) {
  return Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
}

const company = {
  companyId: "c1",
  companyName: "شربل",
  kind: "Central",
  status: "Active",
  maxBranches: 10,
  maxDevices: 30,
  usedBranches: 8,
  usedDevices: 12,
  expiresAt: null,
  activatedAt: "2026-12-01T20:00:00Z",
  joinCode: "XJ-ABCD-EFGH",
};

describe("license code input", () => {
  it("normalizes loose input and rejects incomplete or ambiguous codes", () => {
    expect(normalizeLicenseCode("xl-k7qr-w4tn-9h")).toBe("XL-K7QR-W4TN-9H");
    expect(normalizeLicenseCode("K7QR W4TN 9H")).toBe("XL-K7QR-W4TN-9H");
    expect(normalizeLicenseCode("XL-K7QR-W4TN")).toBeNull();
    expect(normalizeLicenseCode("XL-K7QR-W4TN-90")).toBeNull();
    expect(cleanLicenseInput("xl-ab_cd!")).toBe("XL-ABCD");
    expect(joinLink("https://app.vellpos.com/", "XJ-ABCD-EFGH")).toBe("https://app.vellpos.com/?join=XJ-ABCD-EFGH");
  });
});

describe("LicenseScreen", () => {
  it("checks the code, shows the license, then activates and shows the company code", async () => {
    const calls: string[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        calls.push(`${init?.method ?? "GET"} ${url}`);
        if (url === "/api/license/local") return reply(200, { activated: false, offline: false, siteOrigin: "https://app.vellpos.com", company: null, message: null });
        if (url === "/api/license/local/check") {
          expect(JSON.parse(String(init?.body))).toEqual({ code: "XL-K7QR-W4TN-9H" });
          return reply(200, { companyName: "شربل", kind: "Central", status: "Unused", maxBranches: 10, maxDevices: 30, expiresAt: null, centralDatabase: "XtraPOS_Central", activated: false });
        }
        if (url === "/api/license/local/activate") return reply(200, { activated: true, offline: false, siteOrigin: "https://app.vellpos.com", company, message: null });
        return reply(404, { message: "?" });
      }),
    );

    render(<LicenseScreen session={session} onBack={() => undefined} />);
    await userEvent.type(await screen.findByLabelText("رمز الترخيص"), "k7qr w4tn 9h");
    await userEvent.click(screen.getByRole("button", { name: "تحقق من الرمز" }));

    expect(await screen.findByText("XtraPOS_Central")).toBeTruthy();
    expect(screen.getByText("حتى 10")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "تفعيل الترخيص لهذه الشركة" }));

    expect((await screen.findByTestId("join-code")).textContent).toBe("XJ-ABCD-EFGH");
    expect(screen.getByText("8 من 10")).toBeTruthy();
    expect(await screen.findByAltText("QR رمز الشركة")).toBeTruthy();
    expect(calls).toContain("POST /api/license/local/activate");
  });

  it("does not offer activation for a used code and shows the site's refusal", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn((input: RequestInfo | URL) => {
        const url = String(input);
        if (url === "/api/license/local") return reply(200, { activated: false, offline: false, siteOrigin: "https://app.vellpos.com", company: null, message: null });
        if (url === "/api/license/local/check") return reply(404, { message: "رمز الترخيص غير صحيح. تأكد من كتابته كما وصلك." });
        return reply(404, { message: "?" });
      }),
    );

    render(<LicenseScreen session={session} onBack={() => undefined} />);
    await userEvent.type(await screen.findByLabelText("رمز الترخيص"), "XL-AAAA-BBBB-CC");
    await userEvent.click(screen.getByRole("button", { name: "تحقق من الرمز" }));
    expect((await screen.findByRole("alert")).textContent).toContain("رمز الترخيص غير صحيح");
    expect(screen.queryByRole("button", { name: "تفعيل الترخيص لهذه الشركة" })).toBeNull();
  });

  it("renews the company code after confirmation", async () => {
    let renewed = false;
    vi.stubGlobal(
      "fetch",
      vi.fn((input: RequestInfo | URL) => {
        const url = String(input);
        if (url === "/api/license/local") return reply(200, { activated: true, offline: false, siteOrigin: "https://app.vellpos.com", company, message: null });
        if (url === "/api/license/local/renew-join-code") {
          renewed = true;
          return reply(200, { activated: true, offline: false, siteOrigin: "https://app.vellpos.com", company: { ...company, joinCode: "XJ-WXYZ-2345" }, message: null });
        }
        return reply(404, { message: "?" });
      }),
    );

    render(<LicenseScreen session={session} onBack={() => undefined} />);
    expect((await screen.findByTestId("join-code")).textContent).toBe("XJ-ABCD-EFGH");
    await userEvent.click(screen.getByRole("button", { name: "تجديد الرمز" }));
    expect(renewed).toBe(false);
    await userEvent.click(screen.getByRole("button", { name: "تأكيد: الرمز القديم يتوقف" }));
    expect((await screen.findByText("XJ-WXYZ-2345")).textContent).toBe("XJ-WXYZ-2345");
    expect(renewed).toBe(true);
  });
});
