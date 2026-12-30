import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { achievementPercent, growthText, growthTone, SalesGrowthGauges, targetPercent } from "./SalesGrowthGauges";
import { readGrowthConfig } from "../api/salesGrowth";
import type { DeviceSession } from "../types/setup";

const session = { deviceId: "d1", deviceToken: "t1" } as DeviceSession;

afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

describe("SalesGrowthGauges", () => {
  it("formats growth and tone", () => {
    expect(growthText(48)).toBe("48%");
    expect(growthText(null)).toBe("—");
    expect(achievementPercent({ actual: 480, baseline: 1000 })).toBe(48);
    expect(achievementPercent({ actual: 500, baseline: null })).toBeNull();
    // محل جديد: الخادم لا يرسل القيمة، فلا يظهر NaN%.
    expect(achievementPercent({ actual: 10 } as never)).toBeNull();
    expect(targetPercent({ actual: 10 } as never)).toBeNull();
    expect(targetPercent({ actual: 899, baselineFull: 1897 })).toBe(47);
    expect(growthTone(120)).toBe("up");
    expect(growthTone(95)).toBe("near");
    expect(growthTone(48)).toBe("down");
  });

  it("defaults to the legacy formula, Gregorian month and 16:00", () => {
    expect(readGrowthConfig(undefined)).toEqual({ enabled: true, formula: "legacy", calendar: "gregorian", shiftStart: "16:00" });
  });

  it("shows the day and shift gauges from the API", async () => {
    // الحركة تُطفأ هنا (تقليل الحركة) فيظهر الرقم النهائي فوراً ولا يتأثر الاختبار ببطء الجهاز.
    // تُضبط على window نفسه أيضاً: في بعض بيئات jsdom تكون window غير globalThis، فتبقى الحركة (1.2 ث) وتتجاوز مهلة waitFor.
    const reducedMotion = (query: string) => ({ matches: query.includes("reduce"), media: query, addEventListener() {}, removeEventListener() {}, addListener() {}, removeListener() {}, onchange: null, dispatchEvent: () => false });
    vi.stubGlobal("matchMedia", reducedMotion);
    vi.spyOn(window, "matchMedia").mockImplementation(reducedMotion as unknown as typeof window.matchMedia);
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify({
      formula: "legacy", calendar: "gregorian", basis: "مقابل متوسط نفس اليوم", source: "central", asOf: "11:30",
      day: { label: "اليوم", actual: 1200, baseline: 1000, baselineFull: 3000, growthPercent: 20, progressPercent: 40, samples: 3 },
      shift: { label: "الوردية الصباحية", actual: 600, baseline: 800, baselineFull: 1600, growthPercent: -25, progressPercent: 38, samples: 3 },
    }), { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);
    render(<SalesGrowthGauges session={session} config={readGrowthConfig(undefined)} refreshKey={0} />);
    await waitFor(() => expect(screen.getByText("40%")).toBeTruthy(), { timeout: 3000 });
    expect(screen.getByText("38%")).toBeTruthy();
    expect(screen.getByText("الوردية الصباحية")).toBeTruthy();
    expect(screen.getByText("اليوم كاملاً")).toBeTruthy();
    expect(String(fetchMock.mock.calls[0][0])).toContain("formula=legacy");
  });

  it.each([
    ["no frame timestamp", undefined, undefined],
    ["a broken performance clock", 16, Number.NaN],
  ])("never shows NaN with %s", async (_name, timestamp, clock) => {
    const animated = () => ({ matches: false }) as MediaQueryList;
    vi.stubGlobal("matchMedia", animated);
    vi.spyOn(window, "matchMedia").mockImplementation(animated);
    vi.spyOn(window, "requestAnimationFrame").mockImplementation((step) => window.setTimeout(() => step(timestamp as unknown as number), 5));
    vi.spyOn(window, "cancelAnimationFrame").mockImplementation((id) => window.clearTimeout(id));
    if (clock !== undefined) vi.spyOn(performance, "now").mockReturnValue(clock);
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(JSON.stringify({
      formula: "legacy", calendar: "gregorian", basis: "مقابل متوسط نفس اليوم", source: "central", asOf: "22:38",
      day: { label: "اليوم", actual: 4695, baseline: 3979, baselineFull: 4185, growthPercent: 18, progressPercent: 112, samples: 3 },
      shift: { label: "الوردية المسائية", actual: 2831, baseline: 2574, baselineFull: 2828, growthPercent: 10, progressPercent: 100, samples: 3 },
    }), { status: 200 })));
    const { container } = render(<SalesGrowthGauges session={session} config={readGrowthConfig(undefined)} refreshKey={0} />);
    await waitFor(() => expect(container.querySelectorAll(".pos-growth-value")).toHaveLength(2));
    await waitFor(() => expect([...container.querySelectorAll(".pos-growth-value")].map((value) => value.textContent)).toEqual(["112%", "100%"]), { timeout: 4000 });
    expect(container.innerHTML).not.toContain("NaN");
  }, 10000);

  it("renders nothing when turned off", () => {
    const { container } = render(<SalesGrowthGauges session={session} config={{ ...readGrowthConfig(undefined), enabled: false }} refreshKey={0} />);
    expect(container.innerHTML).toBe("");
  });
});
