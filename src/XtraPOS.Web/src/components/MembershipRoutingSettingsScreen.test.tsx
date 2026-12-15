import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { DEVICE_TYPE_POS, type DeviceSession } from "../types/setup";
import { MembershipRoutingSettingsScreen } from "./MembershipRoutingSettingsScreen";

const session = {
  deviceId: "device", businessId: "business", branchId: "branch", stationId: "station", deviceName: "صندوق",
  deviceType: DEVICE_TYPE_POS, deviceToken: "token", registeredAt: "2026-12-15", businessName: "Smoker World",
  branchName: "فرع", branchType: "Retail", stationName: "كاونتر 1", stationNumber: 1,
} satisfies DeviceSession;

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe("membership routing settings", () => {
  it("adds a rule with a required and an optional condition and saves it", async () => {
    const saved: unknown[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === "PUT") {
        saved.push(JSON.parse(String(init.body)));
        return new Response(JSON.stringify({ ruleSetId: "x", relayed: true, message: "تم حفظ قواعد توجيه التحقق ووصلت إلى الإدارة المركزية." }), { headers: { "Content-Type": "application/json" } });
      }
      return new Response(JSON.stringify({ rules: [], isDefault: true, updatedAt: null, updatedByName: null, canManage: true, maxRules: 5 }), { headers: { "Content-Type": "application/json" } });
    }));
    const manager = userEvent.setup();
    render(<MembershipRoutingSettingsScreen session={session} onBack={() => undefined} />);
    await manager.click(await screen.findByRole("button", { name: "إضافة قاعدة" }));
    await manager.click(screen.getByRole("radio", { name: "ليست لهم عضوية (إضافة)" }));
    await manager.click(screen.getByRole("checkbox", { name: /متوسط قيمة الفاتورة/ }));
    await manager.type(screen.getByRole("spinbutton", { name: "متوسط قيمة الفاتورة" }), "150");
    await manager.click(screen.getByRole("checkbox", { name: /عدد الفواتير/ }));
    await manager.type(screen.getByRole("spinbutton", { name: /عدد الفواتير/ }), "3");
    await manager.selectOptions(screen.getByRole("combobox", { name: /أهمية عدد الفواتير/ }), "any");
    await manager.click(screen.getByRole("button", { name: "حفظ القواعد" }));
    await waitFor(() => expect(saved).toHaveLength(1));
    expect(saved[0]).toEqual({
      rules: [{
        name: "القاعدة 1", enabled: true, membership: "NonMember", mode: "Required", windowDays: 90,
        conditions: [{ kind: "AverageSale", value: 150, must: true }, { kind: "InvoiceCount", value: 3, must: false }],
      }],
    });
    expect(await screen.findByText(/ووصلت إلى الإدارة المركزية/)).toBeTruthy();
  });
});
