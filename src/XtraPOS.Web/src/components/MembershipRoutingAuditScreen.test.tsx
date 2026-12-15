import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { DEVICE_TYPE_POS, type DeviceSession } from "../types/setup";
import { MembershipRoutingAuditScreen } from "./MembershipRoutingAuditScreen";

const session = {
  deviceId: "device", businessId: "business", branchId: "branch", stationId: "station", deviceName: "صندوق",
  deviceType: DEVICE_TYPE_POS, deviceToken: "token", registeredAt: "2026-12-15", businessName: "Smoker World",
  branchName: "فرع", branchType: "Retail", stationName: "كاونتر 1", stationNumber: 1,
} satisfies DeviceSession;

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe("membership routing audit", () => {
  it("lists each verification request with its outcome and filters by outcome", async () => {
    const urls: string[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      urls.push(url);
      return new Response(JSON.stringify({
        from: "2026-12-15", to: "2026-12-15", rows: [
          { at: "2026-12-15T16:20:00", branchName: "الفرع الاول", customerNumber: "1001", customerName: "محمد أحمد", cashierName: "سامي", ruleName: "عضوية مسجلة", action: "Verify", required: true, outcome: "Verified" },
          { at: "2026-12-15T15:05:00", branchName: "المخزن", customerNumber: "1002", customerName: "أبو علي", cashierName: "ليلى", ruleName: "تحقق من الـ Dealers", action: "Enroll", required: true, outcome: "Refused" },
        ],
      }), { headers: { "Content-Type": "application/json" } });
    }));
    const manager = userEvent.setup();
    render(<MembershipRoutingAuditScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByText("محمد أحمد")).toBeTruthy();
    expect(urls[0]).toContain("/api/customers/membership-routing/events?from=");
    expect(screen.getByText("أبو علي")).toBeTruthy();
    await manager.click(screen.getByRole("button", { name: /الزبون رفض/ }));
    expect(screen.queryByText("محمد أحمد")).toBeNull();
    expect(screen.getByText("أبو علي")).toBeTruthy();
  });
});
