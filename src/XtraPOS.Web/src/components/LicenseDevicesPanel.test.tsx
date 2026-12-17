import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { deviceLinkUrl, sinceText } from "../api/deviceAdmin";
import type { DeviceSession } from "../types/setup";
import { LicenseDevicesPanel } from "./LicenseDevicesPanel";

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

const recent = new Date(Date.now() - 2 * 3600_000).toISOString();

function devices(stopped = false) {
  return {
    activityDays: 30,
    devices: [
      {
        posNumber: 1, name: "كاونتر 1", branchId: "br1", branchName: "المقاطعة", kind: "Computer", platform: null,
        stopped: false, isCurrent: true, lastSeenAt: recent, lastUser: null, topUser: null,
      },
      {
        posNumber: 5, name: "موبايل 5", branchId: "br1", branchName: "المقاطعة", kind: "Phone", platform: "Android",
        stopped, isCurrent: false, lastSeenAt: recent,
        lastUser: { name: "عبد الله ريان", at: recent, sales: 0 },
        topUser: { name: "سامي", at: recent, sales: 42 },
      },
      {
        posNumber: 1, name: "كاونتر 1", branchId: "br2", branchName: "الفرع الثاني", kind: "Computer", platform: null,
        stopped: false, isCurrent: false, lastSeenAt: recent, managed: false,
        lastUser: { name: "محمد زياد", at: recent, sales: 0 }, topUser: { name: "محمد زياد", at: recent, sales: 356 },
      },
    ],
  };
}

describe("LicenseDevicesPanel", () => {
  it("lists devices with the last and busiest employee, renames and stops a phone", async () => {
    const calls: string[] = [];
    let stopped = false;
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      calls.push(`${init?.method ?? "GET"} ${url}${init?.body ? ` ${String(init.body)}` : ""}`);
      if (url === "/api/device-admin/5/stop") {
        stopped = true;
        return reply(200, { stopped: true });
      }
      if (url === "/api/device-admin/5/name") return reply(200, { renamed: true });
      if (url === "/api/device-admin/station/br2/1/name") return reply(200, { renamed: true });
      return reply(200, devices(stopped));
    }));
    const user = userEvent.setup();
    render(<LicenseDevicesPanel session={session} />);

    const phone = await screen.findByTestId("device-5");
    expect(within(phone).getByText("موبايل 5")).toBeTruthy();
    expect(within(phone).getByText("عبد الله ريان")).toBeTruthy();
    expect(within(phone).getByText("سامي")).toBeTruthy();
    expect(phone.textContent).toContain("42 عملية");
    // كاونتر الفرع الرئيسي خارج سجل النقاط: يظهر بعمله، يُسمّى من هنا (بالفرع والرقم) ولا يُفصل.
    const counter = screen.getByTestId("station-br2-1");
    expect(counter.textContent).toContain("محمد زياد");
    expect(counter.textContent).toContain("356 عملية");
    expect(within(counter).queryByText("فصل")).toBeNull();
    await user.click(within(counter).getByText("إعادة تسمية"));
    const counterInput = within(screen.getByTestId("station-br2-1")).getByLabelText("الاسم الجديد");
    await user.clear(counterInput);
    await user.type(counterInput, "جرار الفرع الثاني");
    await user.click(within(screen.getByTestId("station-br2-1")).getByText("حفظ"));
    expect(await screen.findByText("تم حفظ الاسم الجديد.")).toBeTruthy();
    expect(calls).toContain('PUT /api/device-admin/station/br2/1/name {"name":"جرار الفرع الثاني"}');
    // الجهاز الحالي لا يُفصل من نفسه.
    expect(within(screen.getByTestId("device-1")).queryByText("فصل")).toBeNull();

    await user.click(within(phone).getByText("إعادة تسمية"));
    const input = within(phone).getByLabelText("الاسم الجديد");
    await user.clear(input);
    await user.type(input, "موبايل علي");
    await user.click(within(phone).getByText("حفظ"));
    expect(await screen.findByText("تم حفظ الاسم الجديد.")).toBeTruthy();
    expect(calls).toContain('PUT /api/device-admin/5/name {"name":"موبايل علي"}');

    await user.click(within(screen.getByTestId("device-5")).getByText("فصل"));
    await user.click(within(screen.getByTestId("device-5")).getByText("تأكيد الفصل"));
    expect(await screen.findByText("مفصول")).toBeTruthy();
    expect(calls).toContain("POST /api/device-admin/5/stop");
    expect(within(screen.getByTestId("device-5")).getByText("إعادة تشغيل")).toBeTruthy();
  });

  it("shows a one-device QR that opens the site on branch choice", async () => {
    vi.stubGlobal("fetch", vi.fn((url: string) =>
      url === "/api/device-admin/link-qr"
        ? reply(200, { ticket: "XQ-abc", expiresAt: "2026-12-16T11:00:00Z", origin: "https://app.vellpos.com/" })
        : reply(200, devices())));
    const user = userEvent.setup();
    render(<LicenseDevicesPanel session={session} />);
    await user.click(await screen.findByText("إضافة موبايل جديد"));
    expect(await screen.findByAltText("QR إضافة موبايل جديد")).toBeTruthy();
    expect(deviceLinkUrl({ ticket: "XQ-abc", expiresAt: "", origin: "https://app.vellpos.com/" })).toBe("https://app.vellpos.com/?link=XQ-abc");
  });

  it("shows the server message to a non-admin", async () => {
    vi.stubGlobal("fetch", vi.fn(() => reply(403, { message: "أجهزة الشركة متاحة لمدير النظام فقط." })));
    render(<LicenseDevicesPanel session={session} />);
    expect(await screen.findByText("أجهزة الشركة متاحة لمدير النظام فقط.")).toBeTruthy();
  });

  it("writes elapsed time in Arabic", () => {
    const now = new Date("2026-12-16T12:00:00Z");
    expect(sinceText("2026-12-16T11:58:00Z", now)).toBe("منذ دقيقتين");
    expect(sinceText("2026-12-16T09:00:00Z", now)).toBe("منذ 3 ساعات");
    expect(sinceText("2026-12-14T12:00:00Z", now)).toBe("منذ يومين");
    expect(sinceText(null, now)).toBe("");
  });
});
