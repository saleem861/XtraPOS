import type { DeviceSession } from "../types/setup";
import { deviceHeaders } from "./client";
import { settingChoice, settingValue, type DeviceSettingValue } from "./deviceSettings";

export const GROWTH_ENABLED = "growth.enabled";
export const GROWTH_FORMULA = "growth.formula";
export const GROWTH_CALENDAR = "growth.calendar";
export const GROWTH_SHIFT_START = "growth.shiftStart";

export type GrowthFormula = "legacy" | "lastWeek" | "fourWeeks" | "lastYear";
export type GrowthCalendar = "gregorian" | "hijri";

/** معادلات المقارنة في «القيم الأولية». الأولى (الافتراضية) معادلة النظام القديم. */
export const GROWTH_FORMULAS: { value: GrowthFormula; label: string; hint: string }[] = [
  { value: "legacy", label: "معادلة النظام القديم (الافتراضية)", hint: "متوسط مبيعات نفس اليوم من الأسبوع، في نفس الأسبوع من الشهر، ونفس الشهر في السنوات السابقة (حتى 5 سنوات)." },
  { value: "lastWeek", label: "نفس اليوم من الأسبوع الماضي", hint: "المقياس الأشهر في التجزئة: الاثنين مقابل الاثنين الماضي." },
  { value: "fourWeeks", label: "متوسط نفس اليوم في آخر 4 أسابيع", hint: "أهدأ من المقارنة بأسبوع واحد، ولا يتأثر بيوم استثنائي." },
  { value: "lastYear", label: "نفس اليوم من العام الماضي", hint: "يقارن الموسم بالموسم (نفس اسم اليوم قبل 52 أسبوعاً)." },
];

export const GROWTH_CALENDARS: { value: GrowthCalendar; label: string }[] = [
  { value: "gregorian", label: "ميلادي (الافتراضي)" },
  { value: "hijri", label: "هجري" },
];

export const GROWTH_SHIFT_STARTS = ["13:00", "14:00", "15:00", "16:00", "17:00", "18:00"];

export interface GrowthConfig {
  enabled: boolean;
  formula: GrowthFormula;
  calendar: GrowthCalendar;
  shiftStart: string;
}

export function readGrowthConfig(settings: DeviceSettingValue[] | undefined): GrowthConfig {
  const enabledSetting = settings?.find((setting) => setting.key === GROWTH_ENABLED);
  const formula = settingChoice(settings, GROWTH_FORMULA, "legacy");
  const calendar = settingChoice(settings, GROWTH_CALENDAR, "gregorian");
  const shiftStart = settingChoice(settings, GROWTH_SHIFT_START, "16:00");
  return {
    enabled: enabledSetting ? settingValue(settings, GROWTH_ENABLED) : true,
    formula: GROWTH_FORMULAS.some((item) => item.value === formula) ? formula as GrowthFormula : "legacy",
    calendar: calendar === "hijri" ? "hijri" : "gregorian",
    shiftStart: GROWTH_SHIFT_STARTS.includes(shiftStart) ? shiftStart : "16:00",
  };
}

export interface GrowthGauge {
  label: string;
  actual: number;
  baseline: number | null;
  baselineFull: number | null;
  growthPercent: number | null;
  progressPercent: number | null;
  samples: number;
}

export interface SalesGrowth {
  formula: GrowthFormula;
  calendar: GrowthCalendar;
  basis: string;
  source: "central" | "local";
  asOf: string;
  day: GrowthGauge;
  shift: GrowthGauge;
}

export async function fetchSalesGrowth(session: DeviceSession, config: GrowthConfig, signal?: AbortSignal): Promise<SalesGrowth> {
  const query = new URLSearchParams({ formula: config.formula, calendar: config.calendar, shiftStart: config.shiftStart });
  const response = await fetch(`/api/pos/sales-growth?${query}`, { headers: deviceHeaders(session), signal });
  if (!response.ok) throw new Error("تعذر قراءة مؤشر النمو.");
  const data = await response.json() as Partial<SalesGrowth> | null;
  if (!data || !isGauge(data.day) || !isGauge(data.shift)) throw new Error("تعذر قراءة مؤشر النمو.");
  return data as SalesGrowth;
}

function isGauge(value: unknown): value is GrowthGauge {
  return typeof value === "object" && value !== null && typeof (value as GrowthGauge).label === "string" && typeof (value as GrowthGauge).actual === "number";
}
