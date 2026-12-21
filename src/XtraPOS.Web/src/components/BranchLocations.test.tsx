import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { distanceMeters, formatDistance, stocktakeLocationWarning, wrongBranchAt, type BranchLocation } from "../api/branchLocations";
import type { DeviceSession } from "../types/setup";
import { BranchLocationsScreen } from "./BranchLocationsScreen";
import { InventoryScreen } from "./InventoryScreen";

const session = {
  deviceId: "d1", businessId: "b", branchId: "br", stationId: "s", deviceName: "موبايل", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "الفرع الأول", branchType: "Retail", stationName: "كاونتر 1", stationNumber: 1,
} as DeviceSession;

const reply = (body: unknown) => Promise.resolve({ ok: true, status: 200, json: async () => body });

// موقعان حقيقيان تقريباً بينهما نحو 1.1 كم.
const first: BranchLocation = { branchId: "b1", branchName: "الفرع الأول", warehouse: false, current: true, latitude: 31.5326, longitude: 35.0998, setAt: null, setBy: null };
const second: BranchLocation = { branchId: "b2", branchName: "الفرع الثاني", warehouse: false, current: false, latitude: 31.5426, longitude: 35.0998, setAt: null, setBy: null };
const store: BranchLocation = { branchId: "w", branchName: "المخزن", warehouse: true, current: false, latitude: null, longitude: null, setAt: null, setBy: null };

function stubPosition(latitude: number, longitude: number, accuracy = 20) {
  vi.stubGlobal("navigator", {
    ...navigator,
    geolocation: {
      getCurrentPosition: (ok: PositionCallback) => ok({ coords: { latitude, longitude, accuracy } } as GeolocationPosition),
    },
  });
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("wrongBranchAt", () => {
  it("names the saved branch the device stands in when it differs from the chosen one", () => {
    expect(Math.round(distanceMeters(first, second) / 100)).toBe(11);
    const here = { latitude: 31.5327, longitude: 35.0999, accuracy: 15 };
    expect(wrongBranchAt(here, "b2", [first, second, store])?.branchName).toBe("الفرع الأول");
    expect(wrongBranchAt(here, "b1", [first, second, store])).toBeNull();
  });

  it("stays silent when far from every saved shop, when GPS is too rough, or for a same-named duplicate", () => {
    expect(wrongBranchAt({ latitude: 31.6, longitude: 35.2, accuracy: 10 }, "b2", [first, second])).toBeNull();
    expect(wrongBranchAt({ latitude: 31.5327, longitude: 35.0999, accuracy: 2000 }, "b2", [first, second])).toBeNull();
    const twin = { ...first, branchId: "b1x" };
    expect(wrongBranchAt({ latitude: 31.5327, longitude: 35.0999, accuracy: 15 }, "b1x", [first, twin])).toBeNull();
  });
});

describe("stocktakeLocationWarning", () => {
  it("warns when far from the chosen branch even if no other shop is near", () => {
    const far = stocktakeLocationWarning({ latitude: 31.6, longitude: 35.2, accuracy: 10 }, "b1", [first, second, store]);
    expect(far?.kind).toBe("far");
    expect(far && far.kind === "far" ? far.meters : 0).toBeGreaterThan(10000);
    const near = { latitude: 31.5326, longitude: 35.1020, accuracy: 10 }; // نحو 210 م شرق الفرع الأول
    expect(stocktakeLocationWarning(near, "b1", [first, second])?.kind).toBe("far");
  });

  it("names another branch when standing in it, and stays silent at the branch, without its location, or with rough GPS", () => {
    const here = { latitude: 31.5327, longitude: 35.0999, accuracy: 15 };
    const other = stocktakeLocationWarning(here, "b2", [first, second]);
    expect(other?.kind === "otherBranch" ? other.branch.branchName : "").toBe("الفرع الأول");
    expect(stocktakeLocationWarning(here, "b1", [first, second])).toBeNull();
    expect(stocktakeLocationWarning(here, "w", [first, second, store])?.kind).toBe("otherBranch");
    expect(stocktakeLocationWarning({ latitude: 31.6, longitude: 35.2, accuracy: 10 }, "w", [first, second, store])).toBeNull();
    expect(stocktakeLocationWarning({ latitude: 31.6, longitude: 35.2, accuracy: 2000 }, "b1", [first, second])).toBeNull();
    // صف مكرر بلا موقع يأخذ موقع توأمه بنفس الاسم.
    const twin = { ...first, branchId: "b1x", latitude: null, longitude: null };
    expect(stocktakeLocationWarning(here, "b1x", [first, twin])).toBeNull();
    expect(stocktakeLocationWarning({ latitude: 31.6, longitude: 35.2, accuracy: 10 }, "b1x", [first, twin])?.kind).toBe("far");
  });

  it("formats the distance in metres or kilometres", () => {
    expect(formatDistance(213)).toBe("210 متر");
    expect(formatDistance(2440)).toBe("2.4 كم");
  });
});

describe("BranchLocationsScreen", () => {
  it("lists branches with their state, takes the current position and saves it for the chosen branch", async () => {
    const calls: string[] = [];
    let saved: BranchLocation = store;
    stubPosition(31.5111, 35.0888, 12);
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      calls.push(`${init?.method ?? "GET"} ${url} ${typeof init?.body === "string" ? init.body : ""}`);
      if (url === "/api/inventory/branch-locations") return reply({ notice: null, branches: [first, saved] });
      if (url === "/api/inventory/branch-locations/w") {
        saved = { ...store, latitude: 31.5111, longitude: 35.0888, setAt: "2026-12-17T09:00:00Z", setBy: "سليم" };
        return reply({ saved: true });
      }
      return reply({});
    }));
    render(<BranchLocationsScreen session={session} onBack={() => undefined} />);
    expect((await screen.findByRole("button", { name: /الفرع الأول/ })).textContent).toContain("الموقع مثبّت");
    const warehouse = screen.getByRole("button", { name: /المخزن/ });
    expect(warehouse.textContent).toContain("لم يُحدَّد الموقع");
    await userEvent.click(warehouse);
    expect((screen.getByRole("button", { name: "تثبيت الموقع" }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.click(screen.getByRole("button", { name: /تحديد الموقع/ }));
    expect(await screen.findByText("31.511100, 35.088800")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "تثبيت الموقع" }));
    expect(await screen.findByText("تم تثبيت موقع المخزن.")).toBeTruthy();
    expect(calls).toContain('PUT /api/inventory/branch-locations/w {"latitude":31.5111,"longitude":35.0888}');
  });
});

describe("stocktake at the wrong branch", () => {
  it("warns with the branch the phone stands in and offers to change branch", async () => {
    stubPosition(31.5327, 35.0999, 15);
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (url === "/api/inventory/branches") {
        return reply({
          notice: null,
          central: true,
          branches: [
            { branchId: "b1", branchName: "الفرع الأول", current: true, lastPushAt: null, stale: false },
            { branchId: "b2", branchName: "الفرع الثاني", current: false, lastPushAt: null, stale: false },
          ],
        });
      }
      if (url === "/api/inventory/branch-locations") return reply({ notice: null, branches: [first, second, store] });
      if (url.startsWith("/api/inventory/configuration")) {
        return reply({ businessDate: "2026-12-17", periodType: "AM", cutoff: "16:00", pageCount: 12, defaultPage: null, importantItems: 2, pageItems: [] });
      }
      return reply({});
    }));
    render(<InventoryScreen session={{ ...session, branchId: "b1" }} permissions={["Inventory.Count"]} onBack={() => undefined} />);
    await userEvent.click(screen.getByRole("button", { name: /^الجرد/ }));
    await userEvent.click(await screen.findByRole("button", { name: /الفرع الثاني/ }));
    const chosen = await screen.findByRole("group", { name: "تم اختيار الفرع" });
    const alert = await within(chosen).findByRole("alert");
    expect(alert.textContent).toContain("أنت موجود في الفرع الأول");
    expect(alert.textContent).toContain("تحقق من مكانك قبل البدء بعملية الجرد");
    expect(within(chosen).getByRole("button", { name: "متابعة رغم ذلك" })).toBeTruthy();
    await userEvent.click(within(chosen).getByRole("button", { name: "تغيير الفرع" }));
    await userEvent.click(await screen.findByRole("button", { name: /الفرع الأول/ }));
    const same = await screen.findByRole("group", { name: "تم اختيار الفرع" });
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(within(same).queryByRole("alert")).toBeNull();
    expect(within(same).getByRole("button", { name: "متابعة" })).toBeTruthy();
  });

  it("warns with the distance when the phone is far from the chosen branch and near no other shop", async () => {
    stubPosition(31.5326, 35.1100, 10); // نحو 970 م من الفرع الأول
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (url === "/api/inventory/branches") {
        return reply({
          notice: null,
          central: true,
          branches: [
            { branchId: "b1", branchName: "الفرع الأول", current: true, lastPushAt: null, stale: false },
            { branchId: "b2", branchName: "الفرع الثاني", current: false, lastPushAt: null, stale: false },
          ],
        });
      }
      if (url === "/api/inventory/branch-locations") return reply({ notice: null, branches: [first, store] });
      if (url.startsWith("/api/inventory/configuration")) {
        return reply({ businessDate: "2026-12-21", periodType: "AM", cutoff: "16:00", pageCount: 12, defaultPage: null, importantItems: 2, pageItems: [] });
      }
      return reply({});
    }));
    render(<InventoryScreen session={{ ...session, branchId: "b1" }} permissions={["Inventory.Count"]} onBack={() => undefined} />);
    await userEvent.click(screen.getByRole("button", { name: /^الجرد/ }));
    await userEvent.click(await screen.findByRole("button", { name: /الفرع الأول/ }));
    const chosen = await screen.findByRole("group", { name: "تم اختيار الفرع" });
    const alert = await within(chosen).findByRole("alert");
    expect(alert.textContent).toContain("أنت بعيد عن الفرع الأول نحو 970 متر");
    expect(alert.textContent).toContain("تحقق من مكانك قبل البدء بعملية الجرد");
    expect(within(chosen).getByRole("button", { name: "متابعة رغم ذلك" })).toBeTruthy();
  });
});
