import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { matchesPoint, type MoneyPoint } from "../api/cashTransferPoints";
import type { DeviceSession } from "../types/setup";
import { MoneyPointsScreen } from "./MoneyPointsScreen";

const session = {
  deviceId: "d1", businessId: "b", branchId: "br", stationId: "s", deviceName: "موبايل", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "الفرع الأول", branchType: "Retail", stationName: "كاونتر 1", stationNumber: 1,
} as DeviceSession;

const reply = (body: unknown) => Promise.resolve({ ok: true, status: 200, json: async () => body });

const safe: MoneyPoint = { branchId: "b1", branchName: "الفرع الأول", stationNumber: 3, stationName: "الخزنة", canSend: true, canReceive: true, current: true };
const fresh: MoneyPoint = { branchId: "w", branchName: "المخزن", stationNumber: 9, stationName: "موبايل المخزن", canSend: false, canReceive: false, current: false };

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("matchesPoint", () => {
  it("matches point or branch name, ignoring hamza and taa marbuta", () => {
    expect(matchesPoint(safe, "خزنه")).toBe(true);
    expect(matchesPoint(fresh, "المخزن موبايل")).toBe(true);
    expect(matchesPoint(fresh, "الاول")).toBe(false);
    expect(matchesPoint(safe, "الأول")).toBe(true);
    expect(matchesPoint(fresh, "")).toBe(true);
    // جرار المخزن ورقم موبايل المالك نفسه: البحث باسم الموبايل يجد النقطة.
    expect(matchesPoint({ ...safe, sharedWith: "موبايل الدكتور" }, "موبايل الدكتور")).toBe(true);
  });
});

describe("MoneyPointsScreen", () => {
  it("filters by name and saves a switch for the chosen point", async () => {
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (init?.method === "PUT") return reply({ saved: true });
      return reply({ points: [{ ...safe, sharedWith: "موبايل الدكتور" }, fresh], notice: null });
    });
    vi.stubGlobal("fetch", fetchMock);
    render(<MoneyPointsScreen session={session} onBack={() => undefined} />);

    expect(await screen.findByText("الخزنة")).toBeTruthy();
    expect(screen.getByText(/ومعها «موبايل الدكتور» بالرقم نفسه/)).toBeTruthy();
    expect(screen.getByText("موبايل المخزن")).toBeTruthy();
    // نقطة جديدة: غير مفعّلة للاثنين.
    expect((screen.getByLabelText("إرسال — موبايل المخزن") as HTMLInputElement).checked).toBe(false);
    expect((screen.getByLabelText("استقبال — موبايل المخزن") as HTMLInputElement).checked).toBe(false);

    await userEvent.type(screen.getByLabelText("بحث باسم النقطة"), "مخزن");
    expect(screen.queryByText("الخزنة")).toBeNull();

    await userEvent.click(screen.getByLabelText("استقبال — موبايل المخزن"));
    const put = fetchMock.mock.calls.find(([, init]) => init?.method === "PUT");
    expect(put?.[0]).toBe("/api/cash-transfers/points");
    expect(JSON.parse(String(put?.[1]?.body))).toEqual({ branchId: "w", stationNumber: 9, canSend: false, canReceive: true });
    expect((screen.getByLabelText("استقبال — موبايل المخزن") as HTMLInputElement).checked).toBe(true);
  });

  it("puts the switch back when saving fails", async () => {
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => (init?.method === "PUT"
      ? Promise.resolve({ ok: false, status: 503, json: async () => ({ message: "المركز غير متاح" }) })
      : reply({ points: [fresh], notice: null }))));
    render(<MoneyPointsScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByLabelText("إرسال — موبايل المخزن"));
    expect(await screen.findByRole("alert")).toBeTruthy();
    expect((screen.getByLabelText("إرسال — موبايل المخزن") as HTMLInputElement).checked).toBe(false);
  });
});
