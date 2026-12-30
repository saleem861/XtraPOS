import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanDeviceName } from "../api/deviceAdmin";
import type { DeviceSession } from "../types/setup";
import { DeviceRenameScreen } from "./DeviceRenameScreen";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const session = {
  deviceId: "d1",
  branchId: "br1",
  stationId: "s1",
  deviceName: "PC",
  deviceToken: "t",
  businessName: "شربل",
  branchName: "المقاطعة",
} as unknown as DeviceSession;

function reply(status: number, body: unknown) {
  return Promise.resolve(new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } }));
}

describe("DeviceRenameScreen", () => {
  it("names the branch beside the device in a cloud shop", async () => {
    vi.stubGlobal("fetch", vi.fn(() => reply(200, { name: "نقطة 1", available: true, message: null })));
    const onSave = vi.fn(() => Promise.resolve());
    const user = userEvent.setup();
    render(<DeviceRenameScreen session={session} currentName="نقطة 1" onRenamed={() => undefined} onBack={() => undefined} branch={{ name: "الفرع الرئيسي", onSave }} />);
    const save = screen.getByRole("button", { name: "حفظ اسم الفرع" }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);
    await user.clear(screen.getByLabelText("اسم الفرع"));
    await user.type(screen.getByLabelText("اسم الفرع"), "الفرع الأول");
    await user.click(save);
    expect(onSave).toHaveBeenCalledWith("الفرع الأول");
  });

  it("checks the name is free before saving, blocks a taken name, and saves a free one", async () => {
    const calls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      calls.push(`${init?.method} ${decodeURIComponent(url)}${init?.body ? ` ${String(init.body)}` : ""}`);
      if (init?.method === "PUT") return reply(200, { name: "موبايل علي" });
      if (url.includes(encodeURIComponent("كاونتر 2"))) {
        return reply(200, { name: "كاونتر 2", available: false, message: "يوجد جهاز آخر بهذا الاسم في نفس الفرع. اختر اسماً مختلفاً." });
      }
      return reply(200, { name: "موبايل علي", available: true, message: null });
    }));
    const renamed = vi.fn();
    const user = userEvent.setup();
    render(<DeviceRenameScreen session={session} currentName="موبايل 5" onRenamed={renamed} onBack={() => undefined} />);

    const save = screen.getByRole("button", { name: "حفظ" });
    expect(screen.getByText("هذا هو اسم الجهاز الحالي. «حفظ» يعيد نشره على المركز وكل النقاط.")).toBeTruthy();
    // الاسم الحالي يُحفظ مرة أخرى (ينشره على المركز إن لم يصل).
    expect(await screen.findByText("✓ الاسم متاح.", {}, { timeout: 2000 })).toBeTruthy();

    const input = screen.getByLabelText("الاسم الجديد");
    await user.clear(input);
    await user.type(input, "كاونتر 2");
    expect(await screen.findByText("يوجد جهاز آخر بهذا الاسم في نفس الفرع. اختر اسماً مختلفاً.", {}, { timeout: 2000 })).toBeTruthy();
    expect((save as HTMLButtonElement).disabled).toBe(true);

    await user.clear(input);
    await user.type(input, "  موبايل   علي ");
    expect(await screen.findByText("✓ الاسم متاح.", {}, { timeout: 2000 })).toBeTruthy();
    expect((save as HTMLButtonElement).disabled).toBe(false);
    await user.click(save);

    expect(await screen.findByText("تم حفظ الاسم الجديد: موبايل علي")).toBeTruthy();
    expect(renamed).toHaveBeenCalledWith("موبايل علي");
    expect(screen.getByTestId("device-current-name").textContent).toBe("موبايل علي");
    expect(calls).toContain("GET /api/device-admin/current/name?name=موبايل علي");
    expect(calls).toContain('PUT /api/device-admin/current/name {"name":"موبايل علي"}');
    expect(calls.some((call) => call.startsWith("PUT") && call.includes("كاونتر 2"))).toBe(false);
  });

  it("cleans names like the server", () => {
    expect(cleanDeviceName("  موبايل   علي ")).toBe("موبايل علي");
    expect(cleanDeviceName("   ")).toBe("");
  });
});
