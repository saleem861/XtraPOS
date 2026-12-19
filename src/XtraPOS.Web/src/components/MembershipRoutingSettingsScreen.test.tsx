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

const priceTypes = [
  { priceTypeId: "1", priceCode: "Dealer", priceName: "محل تجاري" },
  { priceTypeId: "2", priceCode: "Price1", priceName: "ذهبي" },
  { priceTypeId: "3", priceCode: "Price2", priceName: "فضي" },
];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe("membership routing settings", () => {
  it("adds a rule with a required and an optional condition and saves it", async () => {
    const saved: unknown[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === "PUT") {
        saved.push(JSON.parse(String(init.body)));
        return new Response(JSON.stringify({ ruleSetId: "x", relayed: true, message: "تم حفظ قواعد توجيه التحقق ووصلت إلى الإدارة المركزية." }), { headers: { "Content-Type": "application/json" } });
      }
      if (url === "/api/customers/price-types") return new Response(JSON.stringify(priceTypes), { headers: { "Content-Type": "application/json" } });
      return new Response(JSON.stringify({ rules: [], isDefault: true, updatedAt: null, updatedByName: null, canManage: true, maxRules: 5 }), { headers: { "Content-Type": "application/json" } });
    }));
    const manager = userEvent.setup();
    render(<MembershipRoutingSettingsScreen session={session} onBack={() => undefined} />);
    await manager.click(await screen.findByRole("button", { name: /المسار القديم/ }));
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
        activeFrom: null, activeTo: null,
      }],
      excluded: [],
      allMembers: true,
      continueWithDiscount: true,
    });
    expect(await screen.findByText(/ووصلت إلى الإدارة المركزية/)).toBeTruthy();
  });

  it("limits a rule to chosen customer types and a date period", async () => {
    const saved: { rules: unknown[] }[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === "PUT") {
        saved.push(JSON.parse(String(init.body)));
        return new Response(JSON.stringify({ ruleSetId: "x", relayed: true, message: "تم الحفظ." }), { headers: { "Content-Type": "application/json" } });
      }
      if (url === "/api/customers/price-types") return new Response(JSON.stringify(priceTypes), { headers: { "Content-Type": "application/json" } });
      return new Response(JSON.stringify({ rules: [], isDefault: true, updatedAt: null, updatedByName: null, canManage: true, maxRules: 5 }), { headers: { "Content-Type": "application/json" } });
    }));
    const manager = userEvent.setup();
    render(<MembershipRoutingSettingsScreen session={session} onBack={() => undefined} />);
    await manager.click(await screen.findByRole("button", { name: /المسار القديم/ }));
    await manager.click(await screen.findByRole("button", { name: "إضافة قاعدة" }));
    await manager.click(screen.getByRole("checkbox", { name: /نوع الزبون/ }));
    expect(screen.getByRole("button", { name: "حفظ القواعد" })).toHaveProperty("disabled", true);
    await manager.click(await screen.findByRole("button", { name: "ذهبي" }));
    await manager.click(screen.getByRole("button", { name: "محل تجاري" }));
    await manager.selectOptions(screen.getByRole("combobox", { name: /أهمية نوع الزبون/ }), "any");
    await manager.click(screen.getByRole("button", { name: "من اليوم حتى نهاية الشهر القادم" }));
    expect(screen.getByText("فعّالة الآن")).toBeTruthy();
    expect(screen.getByText(/نوع الزبون: ذهبي أو محل تجاري/)).toBeTruthy();
    await manager.click(screen.getByRole("button", { name: "حفظ القواعد" }));
    await waitFor(() => expect(saved).toHaveLength(1));
    const rule = saved[0].rules[0] as { conditions: unknown[]; activeFrom: string; activeTo: string };
    expect(rule.conditions).toEqual([{ kind: "CustomerType", value: 0, must: false, types: ["Price1", "Dealer"] }]);
    expect(rule.activeFrom).toMatch(/^\d{4}-\d{2}-\d{2}$/);
    expect(rule.activeTo >= rule.activeFrom).toBe(true);
  });

  it("lists the customers the rules catch and excludes one on save", async () => {
    const saved: { excluded: string[] }[] = [];
    const previews: unknown[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const json = (body: unknown) => new Response(JSON.stringify(body), { headers: { "Content-Type": "application/json" } });
      if (init?.method === "PUT") {
        saved.push(JSON.parse(String(init.body)));
        return json({ ruleSetId: "x", relayed: true, message: "تم الحفظ." });
      }
      if (url.endsWith("/preview")) {
        previews.push(JSON.parse(String(init?.body)));
        return json({
          total: 2, limit: 3000, customers: [
            { customerId: "a", customerNumber: "1001", name: "محمد أحمد", priceName: "ذهبي", hasMembership: true, action: "Verify", required: true, ruleName: "القاعدة 1", invoices: 6, total: 1800, excluded: false },
            { customerId: "b", customerNumber: "1002", name: "سامي خليل", priceName: "فضي", hasMembership: false, action: "Enroll", required: true, ruleName: "القاعدة 1", invoices: 4, total: 1200, excluded: false },
          ],
        });
      }
      if (url === "/api/customers/price-types") return json(priceTypes);
      return json({
        rules: [{ name: "القاعدة 1", enabled: true, membership: "Any", mode: "Required", windowDays: 90, conditions: [{ kind: "TotalSales", value: 1000, must: true }] }],
        excluded: [], isDefault: false, updatedAt: null, updatedByName: null, canManage: true, maxRules: 5,
      });
    }));
    const manager = userEvent.setup();
    render(<MembershipRoutingSettingsScreen session={session} onBack={() => undefined} />);
    await manager.click(await screen.findByRole("button", { name: /المسار القديم/ }));
    expect(await screen.findByText(/مجموع مشترياته 1,000 ₪ أو أكثر خلال آخر 90 يوماً/)).toBeTruthy();
    await manager.click(screen.getByRole("button", { name: "استعراض الزبائن" }));
    expect(await screen.findByText("سامي خليل")).toBeTruthy();
    expect(previews).toHaveLength(1);
    const buttons = screen.getAllByRole("button", { name: "استثناء" });
    await manager.click(buttons[1]);
    expect(screen.getByRole("button", { name: "إلغاء الاستثناء" })).toBeTruthy();
    await manager.click(screen.getByRole("button", { name: "حفظ القواعد" }));
    await waitFor(() => expect(saved).toHaveLength(1));
    expect(saved[0].excluded).toEqual(["b"]);
  });

  it("turns off continuing the sale with the discount from the verification card", async () => {
    const saved: { continueWithDiscount?: boolean; rules: unknown[] }[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === "PUT") {
        saved.push(JSON.parse(String(init.body)));
        return new Response(JSON.stringify({ ruleSetId: "x", relayed: true, message: "تم الحفظ." }), { headers: { "Content-Type": "application/json" } });
      }
      if (url === "/api/customers/price-types") return new Response(JSON.stringify(priceTypes), { headers: { "Content-Type": "application/json" } });
      return new Response(JSON.stringify({
        rules: [], isDefault: true, updatedAt: null, updatedByName: null, canManage: true, maxRules: 5,
        continueWithDiscount: saved.length ? saved[saved.length - 1].continueWithDiscount : true,
      }), { headers: { "Content-Type": "application/json" } });
    }));
    const manager = userEvent.setup();
    render(<MembershipRoutingSettingsScreen session={session} onBack={() => undefined} />);
    await manager.click(await screen.findByRole("button", { name: /التقيد بالتحقق/ }));
    const box = screen.getByRole("checkbox", { name: /متابعة البيع بالخصم/ }) as HTMLInputElement;
    expect(box.checked).toBe(true);
    await manager.click(box);
    await manager.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(saved).toHaveLength(1));
    expect(saved[0].continueWithDiscount).toBe(false);
    expect(saved[0].rules).toEqual([]);
    expect((screen.getByRole("checkbox", { name: /متابعة البيع بالخصم/ }) as HTMLInputElement).checked).toBe(false);
  });
});
