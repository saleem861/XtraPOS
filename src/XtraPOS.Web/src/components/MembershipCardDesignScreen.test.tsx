import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { previewFace } from "../api/membershipCardDesign";
import type { DeviceSession } from "../types/setup";
import { MembershipCardDesignScreen } from "./MembershipCardDesignScreen";

const session = { deviceId: "device-1", stationId: "station-1", businessName: "محل التجربة", branchName: "الفرع الأول" } as unknown as DeviceSession;
const defaults = { background: "#1F3A5F", subtitle: "بطاقة عضوية", tier: "عضو" };
const stored = { title: null, subtitle: null, address: null, background: null, showTier: true, defaultTierText: null };

describe("MembershipCardDesignScreen", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it("previews the card live and saves the title the manager types", async () => {
    const fetchMock = vi.fn(async (_url: string, init?: RequestInit) => {
      if (init?.method === "PUT") {
        const design = JSON.parse(String(init.body));
        return { ok: true, status: 200, json: async () => ({ design, shopName: "محل التجربة", updatedAt: "2026-12-18T22:00:00Z", updatedByName: "المدير", defaults }) };
      }
      return { ok: true, status: 200, json: async () => ({ design: stored, shopName: "محل التجربة", updatedAt: null, updatedByName: null, defaults }) };
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipCardDesignScreen session={session} onBack={() => undefined} />);

    // قبل أي تعديل: اسم المحل عنواناً، والقيم الافتراضية.
    const preview = await screen.findByLabelText("معاينة البطاقة");
    expect(preview.textContent).toContain("محل التجربة");
    expect(preview.textContent).toContain("بطاقة عضوية");
    expect(preview.textContent).toContain("عضو");

    fireEvent.change(screen.getByLabelText("عنوان البطاقة"), { target: { value: "عالم المدخن" } });
    expect(preview.textContent).toContain("عالم المدخن");
    fireEvent.click(screen.getByRole("button", { name: "اللون #0B6B4F" }));
    fireEvent.click(screen.getByRole("button", { name: "حفظ التصميم" }));

    await waitFor(() => expect(screen.getByText(/تم حفظ التصميم/)).toBeTruthy());
    const put = fetchMock.mock.calls.find(([, init]) => init?.method === "PUT");
    expect(put?.[0]).toBe("/api/customers/membership-card-design");
    expect(JSON.parse(String(put?.[1]?.body))).toMatchObject({ title: "عالم المدخن", background: "#0B6B4F", showTier: true });
  });

  it("shows how many old Google/Apple members moved to the card, and removes the uploaded icon", async () => {
    const icon = "data:image/png;base64,iVBORw0KGgo=";
    const fetchMock = vi.fn(async (_url: string, init?: RequestInit) => ({
      ok: true,
      status: 200,
      json: async () => ({ design: stored, shopName: "محل التجربة", updatedAt: null, updatedByName: null, defaults, icon: init?.method === "DELETE" ? null : icon, legacyMembers: 140, legacyConverted: 12 }),
    }));
    vi.stubGlobal("fetch", fetchMock);
    render(<MembershipCardDesignScreen session={session} onBack={() => undefined} />);

    const status = await screen.findByText(/تحوّل إلى البطاقة/);
    expect(status.textContent).toContain("12");
    expect(status.textContent).toContain("140");
    expect(status.textContent).toContain("وبقي 128");
    expect(screen.getByRole("img", { name: "أيقونة البطاقة" }).getAttribute("src")).toBe(icon);
    expect(screen.getByLabelText("صورة الأيقونة")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "حذف" }));

    await waitFor(() => expect(screen.getByText(/حُذفت الأيقونة/)).toBeTruthy());
    const removed = fetchMock.mock.calls.find(([, init]) => init?.method === "DELETE");
    expect(removed?.[0]).toBe("/api/customers/membership-card-icon");
    expect(screen.queryByRole("img", { name: "أيقونة البطاقة" })).toBeNull();
  });

  it("hides the tier when the manager turns it off", () => {
    const view = { shopName: "محل التجربة", defaults };
    expect(previewFace({ ...stored, showTier: false }, view).tier).toBeNull();
    expect(previewFace({ ...stored, defaultTierText: "صديق المحل" }, view).tier).toBe("صديق المحل");
    expect(previewFace({ ...stored, background: "red" }, view).background).toBe("#1F3A5F");
  });
});
