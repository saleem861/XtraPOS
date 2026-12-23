import { describe, expect, it } from "vitest";
import type { AttendanceLogEntry, AttendancePeriod, AttendanceRequest, ManagedAttendance } from "../api/attendance";
import { buildAttendancePrintHtml } from "./attendancePrint";
import { attendanceIssues, clock12, dailyRows, daysText, duration, hoursText, monthRange, presetRanges, rangeText, summarize } from "./attendanceRules";

const zone = "Asia/Hebron";
export const period = (value: Partial<AttendancePeriod> = {}): AttendancePeriod => ({
  id: "p1", employeeId: "e1", employeeName: "أحمد", branchId: "b1", branchName: "الرئيسي", workDate: "2026-12-23", inAt: "2026-12-23T06:00:00Z", outAt: "2026-12-23T14:00:00Z",
  inSource: "Punch", outSource: "Punch", originalIn: null, originalOut: null, needsReview: false, state: "Completed", minutes: 480, ...value,
});
const request = (value: Partial<AttendanceRequest> = {}): AttendanceRequest => ({
  id: "r1", employeeId: "e1", employeeName: "أحمد", branchId: "b1", branchName: "الرئيسي", attendanceId: null, kind: "In", workDate: "2026-12-22", oldIn: null, oldOut: null,
  newIn: "2026-12-22T06:00:00Z", newOut: null, reason: null, status: "Pending", createdAt: "2026-12-23T06:00:00Z", decidedAt: null, decidedByName: null, decisionNote: null, seenAt: null, ...value,
});
const managed = (value: Partial<ManagedAttendance> = {}): ManagedAttendance => ({
  now: "2026-12-23T12:00:00Z", today: "2026-12-23", from: "2026-12-23", to: "2026-12-23", timeZone: zone, all: true, selfId: "m1", canManual: true, settings: {},
  branches: [{ id: "b1", name: "الرئيسي" }, { id: "b2", name: "الثاني" }],
  employees: ["e1", "e2", "e3", "e4"].map((id) => ({ id, name: id, number: null, branchId: "b1" })),
  periods: [], working: [], incomplete: [], requests: [], forgotThisMonth: [], days: [], uses: [], elsewhere: [], ...value,
});

describe("attendance rules", () => {
  it("shows the shop's time whatever the device's zone, and never wraps totals at 24 hours", () => {
    expect(clock12("2026-12-23T06:15:00Z", zone)).toBe("08:15 صباحاً");
    expect(clock12("2026-12-23T10:05:00Z", zone)).toBe("12:05 مساءً");
    expect(duration(176 * 60)).toBe("176:00");
    expect(duration(null)).toBe("—");
    expect([hoursText(480), hoursText(465), hoursText(1320), hoursText(120)]).toEqual(["8 ساعات", "7:45 ساعة", "22 ساعة", "ساعتان"]);
    expect([daysText(1), daysText(2), daysText(5), daysText(22)]).toEqual(["يوم واحد", "يومان", "5 أيام", "22 يوماً"]);
  });

  it("builds ready periods across a year change, with the week starting on Saturday", () => {
    expect(monthRange("2026-12-23", 1)).toEqual({ from: "2027-01-01", to: "2027-01-31" });
    expect(monthRange("2027-01-10", -1)).toEqual({ from: "2026-12-01", to: "2026-12-31" });
    expect(presetRanges("2026-12-23").find((entry) => entry.label === "هذا الأسبوع")?.range).toEqual({ from: "2026-12-19", to: "2026-12-25" });
    expect(presetRanges("2026-12-19").find((entry) => entry.label === "هذا الأسبوع")?.range.from).toBe("2026-12-19");
    expect(rangeText({ from: "2026-10-01", to: "2026-10-31" }, "2026-12-23")).toBe("أكتوبر 2026");
  });

  it("keeps running and incomplete shifts out of the completed hours and the average", () => {
    const result = summarize([
      period(), period({ id: "p2", workDate: "2026-12-22", minutes: 420, outSource: "Correction" }),
      period({ id: "p3", workDate: "2026-12-21", state: "Incomplete", outAt: null, minutes: null }),
      period({ id: "p4", workDate: "2026-12-20", state: "Working", outAt: null, minutes: 90 }),
    ], [request(), request({ status: "Rejected" }), request({ kind: "Fix" })]);
    expect(result).toEqual({ workDays: 4, completedMinutes: 900, averageMinutes: 450, runningMinutes: 90, incomplete: 1, forgotten: 1, corrected: 1 });
  });

  it("gives every employee one daily row, counting a shift that began yesterday and is still running", () => {
    const rows = dailyRows(managed({
      periods: [period({ minutes: 240 }), period({ id: "p2", inAt: "2026-12-23T15:00:00Z", outAt: "2026-12-23T17:00:00Z", minutes: 120 })],
      working: [period({ id: "p3", employeeId: "e2", workDate: "2026-12-22", state: "Working", outAt: null, minutes: 600 })],
      days: [], uses: [], elsewhere: ["e4"],
    }));
    expect(rows.map((row) => [row.employeeId, row.state, row.minutes])).toEqual([["e1", "done", 360], ["e2", "working", 600], ["e3", "none", null], ["e4", "elsewhere", null]]);
  });

  it("lists only what needs the manager, each with its action", () => {
    const entry = (id: number): AttendanceLogEntry => ({ id, employeeId: "e3", employeeName: "خالد", branchId: "b2", workDate: "2026-12-23", action: "Update", source: "Manual", oldIn: null, oldOut: null, newIn: null, newOut: null, reason: null, actorName: "م", createdAt: "2026-12-23T06:00:00Z" });
    const issues = attendanceIssues(managed({
      requests: [request(), request({ id: "r2", status: "Approved" })],
      incomplete: [period({ id: "p5", state: "Incomplete", outAt: null, minutes: null })],
      working: [period({ id: "p6", state: "Working", outAt: null, minutes: 800 }), period({ id: "p7", state: "Working", outAt: null, minutes: 300 })],
      periods: [period(), period({ id: "p8", employeeId: "e2", inSource: "Manual" })],
    }), [entry(1), entry(2), entry(3)]);
    expect(issues.map((issue) => issue.problem)).toEqual(["نسيان الحضور – طلب معلق", "دوام بلا انصراف", "دوام مفتوح مدة طويلة", "حركة مسجلة يدوياً", "تكرار التعديلات"]);
    expect(issues.at(-1)).toMatchObject({ branchName: "الثاني", showLog: true });
  });

  it("escapes names in the printed report", () => {
    const html = buildAttendancePrintHtml({ title: "كشف", meta: [], headers: ["الموظف"], rows: [["<img src=x>"]] });
    expect(html).toContain("&lt;img src=x&gt;");
    expect(html).not.toContain("<img");
  });
});
