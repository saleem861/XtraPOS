import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { DEVICE_TYPE_POS, type DeviceSession } from "../types/setup";
import { CustomerMembershipSection } from "./CustomerMembershipSection";

const toDataURL = vi.hoisted(() => vi.fn(async () => "data:image/png;base64,qr"));
vi.mock("qrcode", () => ({ default: { toDataURL } }));

const session = {
  deviceId: "device", businessId: "business", branchId: "branch", stationId: "station", deviceName: "صندوق",
  deviceType: DEVICE_TYPE_POS, deviceToken: "token", registeredAt: "2026-12-19", businessName: "Smoker World",
  branchName: "فرع", branchType: "Retail", stationName: "كاونتر 1", stationNumber: 1,
} satisfies DeviceSession;

afterEach(() => { cleanup(); vi.unstubAllGlobals(); toDataURL.mockClear(); });

describe("customer membership section (card only, 19 Dec 2026)", () => {
  it("registers by the fingerprint card: the code opens the card page, with no account choice", async () => {
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      if (url === "/api/membership/enrollment-qr") return new Response(JSON.stringify({ token: "enroll-token-1", enrollUrl: "https://app.vellpos.com/membership/enroll/enroll-token-1" }), { headers: { "Content-Type": "application/json" } });
      return new Response(JSON.stringify({ status: "Waiting" }), { headers: { "Content-Type": "application/json" } });
    }));
    render(<CustomerMembershipSection session={session} customerId="" canUnlink={false} />);
    fireEvent.click(screen.getByRole("button", { name: "تسجيل عضوية (بطاقة بالبصمة)" }));
    expect(await screen.findByRole("dialog", { name: "رمز العضوية" })).toBeTruthy();
    expect(screen.getByText(/يفعّل بطاقة العضوية بالبصمة/)).toBeTruthy();
    expect(screen.queryByText(/يختار حسابه/)).toBeNull();
    await waitFor(() => expect(toDataURL).toHaveBeenCalled());
    expect((toDataURL.mock.calls[0] as unknown as [string])[0]).toBe("https://app.vellpos.com/membership/card/enroll-token-1");
  });

  it("keeps the old Google account of a registered customer on the list and offers another card", async () => {
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      if (url.endsWith("/membership/exception")) return new Response(JSON.stringify({ pending: false }), { headers: { "Content-Type": "application/json" } });
      return new Response(JSON.stringify({
        configured: true, activeSessions: 0, providers: ["Google"], display: "a***@gmail.com",
        accounts: [{ identityId: "i1", provider: "Google", display: "a***@gmail.com", linkedAtUtc: null, lastAuthenticatedAtUtc: null }],
      }), { headers: { "Content-Type": "application/json" } });
    }));
    render(<CustomerMembershipSection session={session} customerId="customer-1" canUnlink />);
    expect(await screen.findByText("Google (طريقة قديمة متوقفة)")).toBeTruthy();
    expect(screen.getByText("a***@gmail.com")).toBeTruthy();
    expect(screen.getByRole("button", { name: "ربط بطاقة أخرى" })).toBeTruthy();
  });
});
