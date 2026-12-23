import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AttendanceDay, AttendancePeriod, AttendanceRequest, ManagedAttendance, MyAttendance, SettingDefinition, SettingValues } from "../api/attendance";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { AttendanceCard, useMyAttendance } from "./AttendanceCard";
import { AttendanceLogScreen } from "./AttendanceLogScreen";
import { AttendanceManageScreen } from "./AttendanceManageScreen";
import { AttendanceSettingsScreen } from "./AttendanceSettingsScreen";
import { HomeScreen } from "./HomeScreen";

const session = { deviceId: "d1", branchId: "b1", deviceToken: "t", businessName: "شركة", branchName: "الرئيسي" } as unknown as DeviceSession;
const person = (roles: string[] = []) => ({
  userId: "u1", displayName: "سليم", businessName: "شركة", branchName: "الرئيسي", stationName: "نقطة", deviceName: "جهاز", permissions: [], roles: roles.map((roleCode) => ({ roleCode, roleName: roleCode })),
}) as unknown as CurrentUser;

const NOW = Date.parse("2026-12-23T10:40:00Z");
const on = { on: true, value: null };
const off = { on: false, value: null };
const settings: SettingValues = {
  enabled: on, confirmPunch: off, multiplePeriods: off, overnight: on, liveDuration: on, forgotRequests: on, fixRequests: on, requireApproval: on, requireReason: off, cancelRequests: on,
};
const period = (value: Partial<AttendancePeriod> = {}): AttendancePeriod => ({
  id: "p1", employeeId: "e1", employeeName: "أحمد", branchId: "b1", branchName: "الرئيسي", workDate: "2026-12-23", inAt: "2026-12-23T06:15:00Z", outAt: null,
  inSource: "Punch", outSource: null, originalIn: null, originalOut: null, needsReview: false, state: "Working", minutes: 265, ...value,
});
const request = (value: Partial<AttendanceRequest> = {}): AttendanceRequest => ({
  id: "r1", employeeId: "e1", employeeName: "أحمد", branchId: "b1", branchName: "الرئيسي", attendanceId: null, kind: "In", workDate: "2026-12-22", oldIn: null, oldOut: null,
  newIn: "2026-12-22T06:00:00Z", newOut: null, reason: null, status: "Pending", createdAt: "2026-12-23T06:00:00Z", decidedAt: null, decidedByName: null, decisionNote: null, seenAt: null, ...value,
});
const mine = (value: Partial<MyAttendance> = {}): MyAttendance => ({
  enabled: true, settings, timeZone: "Asia/Hebron", now: new Date(NOW).toISOString(), today: "2026-12-23", from: "2026-12-01", to: "2026-12-31", state: "none", current: null, finished: [], previous: null,
  periods: [], requests: [], days: [], unseen: 0, summary: { workDays: 0, completedMinutes: 0, averageMinutes: null, runningMinutes: 0, incomplete: 0, forgotten: 0, corrected: 0 }, ...value,
});
const working = mine({ state: "working", current: period(), periods: [period()] });
const finished = period({ outAt: "2026-12-23T14:15:00Z", state: "Completed", minutes: 480 });

type Reply = { status?: number; body?: unknown } | Error;
interface Call { method: string; path: string; body: Record<string, unknown> | null }
/** أول رد مطابق لمسار الدوام؛ ما سواه 404 كخادم بلا هذا المسار. */
function stub(answer: (call: Call) => Reply | undefined) {
  const calls: Call[] = [];
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    const call = { method: init?.method ?? "GET", path: String(url).replace("/api/attendance", ""), body: init?.body ? JSON.parse(String(init.body)) : null };
    if (String(url).startsWith("/api/attendance")) calls.push(call);
    const reply = answer(call) ?? { status: 404, body: {} };
    if (reply instanceof Error) return Promise.reject(reply);
    return Promise.resolve(new Response(JSON.stringify(reply.body ?? {}), { status: reply.status ?? 200, headers: { "Content-Type": "application/json" } }));
  }));
  return calls;
}

const slider = (label: string) => screen.findByRole("slider", { name: label });
/** سحب المقبض جزءاً من المسار (من 100 بكسل) بالاتجاه المطلوب. */
function swipe(thumb: HTMLElement, distance: number) {
  vi.spyOn(thumb.parentElement!, "getBoundingClientRect").mockReturnValue({ width: 176 } as DOMRect);
  vi.spyOn(thumb, "getBoundingClientRect").mockReturnValue({ width: 76 } as DOMRect);
  const at = (type: string, clientX: number) => fireEvent(thumb, Object.assign(new MouseEvent(type, { bubbles: true, clientX }), { pointerId: 1 }));
  at("pointerdown", 200);
  at("pointermove", 200 + distance);
  at("pointerup", 200 + distance);
}

function Card({ onLog = () => {} }: { onLog?: () => void }) {
  return <AttendanceCard attendance={useMyAttendance(session)} onLog={onLog} />;
}

beforeEach(() => { vi.spyOn(Date, "now").mockReturnValue(NOW + 3 * 3600000); });
afterEach(() => { cleanup(); vi.restoreAllMocks(); vi.unstubAllGlobals(); });

describe("«دوامي» card", () => {
  it("clocks in with one swipe and shows the live duration by the server's clock, not the phone's", async () => {
    const calls = stub((call) => ({ body: call.method === "POST" ? working : mine() }));
    render(<Card />);
    expect(await screen.findByText("لم تسجل حضورك بعد")).toBeTruthy();
    const thumb = await slider("اسحب لتسجيل الحضور");
    swipe(thumb, -100);
    swipe(thumb, -100);
    expect(await screen.findByText("على رأس العمل")).toBeTruthy();
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.getByRole("status").textContent).toBe("تم تسجيل حضورك 08:15 صباحاً");
    // ساعة الهاتف متقدمة ثلاث ساعات، والمدة تبقى صحيحة.
    expect(screen.getByText("4:25")).toBeTruthy();
    expect(await slider("اسحب لتسجيل الانصراف")).toBeTruthy();
    const punches = calls.filter((call) => call.path === "/punch");
    expect(punches).toHaveLength(1);
    expect(punches[0].body).toMatchObject({ action: "in" });
  });

  it("a tap, a short drag or a drag the wrong way records nothing", async () => {
    const calls = stub((call) => ({ body: call.method === "POST" ? mine({ state: "done", finished: [finished] }) : working }));
    render(<Card />);
    // الانصراف من أقصى اليسار إلى أقصى اليمين.
    const thumb = await slider("اسحب لتسجيل الانصراف");
    fireEvent.click(thumb);
    swipe(thumb, 0);
    swipe(thumb, 90);
    swipe(thumb, -100);
    expect(calls.filter((call) => call.path === "/punch")).toHaveLength(0);
    swipe(thumb, 100);
    expect(await screen.findByText("انتهى دوامك")).toBeTruthy();
    expect(calls.filter((call) => call.path === "/punch")).toHaveLength(1);
  });

  it("confirms with the employee's fingerprint right after the swipe, and records nothing without it", async () => {
    const calls = stub((call) => {
      if (call.path === "/passkey") return { body: { available: true, enabled: true, challenge: "AQID", rpId: "localhost", credentials: ["BAUG"] } };
      return { body: call.method === "POST" ? working : mine({ settings: { ...settings, fingerprint: on } }) };
    });
    const bytes = new Uint8Array([1, 2, 3]).buffer;
    const get = vi.fn().mockRejectedValueOnce(new Error("cancelled"))
      .mockResolvedValue({ rawId: bytes, response: { clientDataJSON: bytes, authenticatorData: bytes, signature: bytes } });
    vi.stubGlobal("navigator", Object.assign(Object.create(navigator), { credentials: { get } }));
    render(<Card />);
    swipe(await slider("اسحب لتسجيل الحضور"), -100);
    expect((await screen.findByRole("alert")).textContent).toContain("لم يُسجَّل شيء");
    expect(calls.filter((call) => call.path === "/punch")).toHaveLength(0);
    swipe(await slider("اسحب لتسجيل الحضور"), -100);
    await screen.findByText("على رأس العمل");
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(calls.filter((call) => call.path === "/passkey")).toHaveLength(2);
    expect(calls.find((call) => call.path === "/punch")?.body?.passkey).toEqual({ challenge: "AQID", credentialId: "AQID", clientDataJSON: "AQID", authenticatorData: "AQID", signature: "AQID" });
  });

  it("reuses the same key after a lost connection, so the punch is never recorded twice", async () => {
    let tries = 0;
    const calls = stub((call) => {
      if (call.method === "GET") return { body: mine() };
      tries += 1;
      return tries === 1 ? new Error("network") : { body: working };
    });
    render(<Card />);
    swipe(await slider("اسحب لتسجيل الحضور"), -100);
    expect((await screen.findByRole("alert")).textContent).toContain("لن تُسجَّل الحركة مرتين");
    swipe(await slider("اسحب لتسجيل الحضور"), -100);
    await screen.findByText("على رأس العمل");
    const keys = calls.filter((call) => call.path === "/punch").map((call) => call.body?.key);
    expect(keys).toHaveLength(2);
    expect(keys[0]).toBe(keys[1]);
  });

  it("asks about an open earlier shift and offers the three choices", async () => {
    const calls = stub((call) => ({ body: call.method === "POST" ? working : mine({ previous: period({ workDate: "2026-12-22", inAt: "2026-12-22T06:00:00Z", state: "Incomplete", minutes: null }) }) }));
    render(<Card />);
    swipe(await slider("اسحب لتسجيل الحضور"), -100);
    const dialog = screen.getByRole("dialog");
    expect(calls.filter((call) => call.method === "POST")).toHaveLength(0);
    expect(within(dialog).getByText("ما زلت على رأس العمل")).toBeTruthy();
    expect(within(dialog).getByText("تسجيل حضور جديد وإرسال الدوام السابق للمراجعة")).toBeTruthy();
    fireEvent.click(within(dialog).getByText("تسجيل وقت الانصراف السابق"));
    fireEvent.change(within(dialog).getByLabelText("وقت الانصراف"), { target: { value: "16:00" } });
    fireEvent.click(within(dialog).getByText("حفظ وتسجيل حضور جديد"));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(calls.at(-1)?.body).toMatchObject({ action: "in", previous: "setOut", previousOutDate: "2026-12-22", previousOutTime: "16:00" });
  });

  it("after leaving shows the total, and a new shift only when several are allowed", async () => {
    const done = mine({ state: "done", finished: [finished], periods: [finished] });
    stub(() => ({ body: done }));
    const view = render(<Card />);
    expect(await screen.findByText("انتهى دوامك")).toBeTruthy();
    expect(screen.getByText("04:15 مساءً")).toBeTruthy();
    expect(screen.getByText("8 ساعات")).toBeTruthy();
    expect(screen.queryByRole("slider")).toBeNull();
    expect(screen.getByRole("button", { name: "طلب تصحيح" })).toBeTruthy();
    view.unmount();
    stub(() => ({ body: { ...done, settings: { ...settings, multiplePeriods: on, forgotRequests: off, fixRequests: off } } }));
    render(<Card />);
    expect(await slider("اسحب لتسجيل حضور جديد")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "طلب تصحيح" })).toBeNull();
  });

  it("«نسيت التسجيل؟» shows only the fields of the chosen case", async () => {
    const calls = stub(() => ({ body: mine() }));
    render(<Card />);
    fireEvent.click(await screen.findByRole("button", { name: "نسيت التسجيل؟" }));
    expect(screen.queryByLabelText("وقت الحضور")).toBeNull();
    fireEvent.click(screen.getByLabelText("نسيت تسجيل الانصراف"));
    expect(screen.queryByLabelText("وقت الحضور")).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "إرسال الطلب" }));
    expect(screen.getByRole("alert").textContent).toBe("أدخل الوقت.");
    fireEvent.change(screen.getByLabelText("وقت الانصراف"), { target: { value: "16:00" } });
    fireEvent.click(screen.getByRole("button", { name: "إرسال الطلب" }));
    expect((await screen.findByRole("status")).textContent).toBe("أُرسل طلبك إلى المسؤول.");
    expect(calls.at(-1)).toMatchObject({ path: "/requests", body: { kind: "Out", date: "2026-12-23", outTime: "16:00" } });
  });

  it("is hidden when switched off, and on a server without attendance", async () => {
    const calls = stub(() => ({ body: mine({ enabled: false }) }));
    const view = render(<Card />);
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(view.container.innerHTML).toBe("");
    view.unmount();
    const old = stub(() => undefined);
    const next = render(<Card />);
    await waitFor(() => expect(old).toHaveLength(1));
    expect(next.container.innerHTML).toBe("");
  });
});

describe("home", () => {
  it("shows «دوامي» to everyone, and «إدارة الدوام» to leads only", async () => {
    stub((call) => (call.path.startsWith("/mine") ? { body: mine() } : undefined));
    const view = render(<HomeScreen session={session} user={person()} pending={false} onLogout={() => {}} onReset={() => {}} />);
    expect(await screen.findByRole("article", { name: "دوامي" })).toBeTruthy();
    expect(screen.queryByText("إدارة الدوام")).toBeNull();
    view.unmount();
    render(<HomeScreen session={session} user={person(["Supervisor"])} pending={false} onLogout={() => {}} onReset={() => {}} />);
    expect(await screen.findByText("إدارة الدوام")).toBeTruthy();
  });
});

describe("«سجل دوامي»", () => {
  it("shows the month, corrects one time of a chosen row, and moves between months", async () => {
    const calls = stub((call) => (call.path === "/requests/seen" ? { body: {} } : {
      body: mine({
        periods: [finished, period({ id: "p2", workDate: "2026-12-22", inAt: "2026-12-22T06:00:00Z", state: "Incomplete", minutes: null })],
        requests: [request({ status: "Rejected", decisionNote: "لم تكن في الفرع", decidedByName: "المدير" })],
        unseen: 1,
        summary: { workDays: 2, completedMinutes: 480, averageMinutes: 480, runningMinutes: 0, incomplete: 1, forgotten: 0, corrected: 0 },
      }),
    }));
    render(<AttendanceLogScreen session={session} user={person()} onBack={() => {}} />);
    expect(await screen.findByText("ديسمبر 2026")).toBeTruthy();
    expect(screen.getByText("يومان")).toBeTruthy();
    expect(screen.getByText("غير مكتمل")).toBeTruthy();
    expect(screen.getByText(/لم تكن في الفرع/)).toBeTruthy();
    expect(screen.getByRole("button", { name: "إعادة التقديم" })).toBeTruthy();
    await waitFor(() => expect(calls.some((call) => call.path === "/requests/seen")).toBe(true));

    fireEvent.click(screen.getByRole("button", { name: "طلب تصحيح 23/12" }));
    expect((screen.getByLabelText("وقت الحضور") as HTMLInputElement).value).toBe("08:15");
    fireEvent.change(screen.getByLabelText("وقت الحضور"), { target: { value: "08:00" } });
    fireEvent.click(screen.getByRole("button", { name: "إرسال الطلب" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    // الوقت غير المعدّل لا يُرسل.
    expect(calls.find((call) => call.path === "/requests")?.body).toEqual({ kind: "Fix", attendanceId: "p1", date: "2026-12-23", inTime: "08:00" });

    fireEvent.click(screen.getByRole("button", { name: "الشهر السابق" }));
    await waitFor(() => expect(calls.at(-1)?.path).toBe("/mine?from=2026-11-01&to=2026-11-30"));
  });
});

const managed = (value: Partial<ManagedAttendance> = {}): ManagedAttendance => ({
  now: new Date(NOW).toISOString(), today: "2026-12-23", from: "2026-12-23", to: "2026-12-23", timeZone: "Asia/Hebron", all: true, selfId: "u1", canManual: true, settings,
  branches: [{ id: "b1", name: "الرئيسي" }, { id: "b2", name: "الثاني" }],
  employees: [{ id: "e1", name: "أحمد", number: null, branchId: "b1" }, { id: "e2", name: "محمد", number: null, branchId: "b1" }, { id: "e3", name: "خالد", number: null, branchId: "b2" }],
  periods: [period(), period({ ...finished, id: "p2", employeeId: "e2", employeeName: "محمد" })],
  working: [period()], incomplete: [], requests: [request()], forgotThisMonth: [{ employeeId: "e1", count: 3 }], elsewhere: [], days: [], uses: [], ...value,
});
function stubManage(value: Partial<ManagedAttendance> = {}) {
  return stub((call) => {
    if (call.method !== "GET") return { body: { message: "تم" } };
    if (call.path.startsWith("/manage/log")) return { body: { rows: [] } };
    const range = /from=(\S+)&to=(\S+)/.exec(call.path);
    return { body: managed({ ...value, ...(range ? { from: range[1], to: range[2] } : {}) }) };
  });
}

describe("«إدارة الدوام»", () => {
  it("answers who is working, done and not recorded, and filters by an indicator", async () => {
    stubManage();
    render(<AttendanceManageScreen session={session} user={person(["Manager"])} onBack={() => {}} />);
    const none = await screen.findByRole("button", { name: /لم يسجلوا حضورهم/ });
    expect(none.textContent).toBe("لم يسجلوا حضورهم1");
    expect(screen.getByRole("button", { name: /^على رأس العمل/ }).textContent).toBe("على رأس العمل1");
    fireEvent.click(none);
    const table = screen.getByRole("table");
    expect(within(table).getByText("خالد")).toBeTruthy();
    expect(within(table).queryByText("أحمد")).toBeNull();
    expect(document.body.textContent).not.toContain("غائب");
  });

  it("approves in one press, and rejects only with a reason", async () => {
    const calls = stubManage();
    render(<AttendanceManageScreen session={session} user={person(["Manager"])} onBack={() => {}} />);
    fireEvent.click(await screen.findByRole("button", { name: /طلبات التصحيح/ }));
    fireEvent.click(await screen.findByRole("button", { name: "رفض" }));
    fireEvent.click(screen.getByRole("button", { name: "تأكيد الرفض" }));
    expect(screen.getByRole("alert").textContent).toContain("سبب الرفض");
    fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: "رجوع" }));
    fireEvent.click(screen.getByRole("button", { name: "قبول" }));
    await screen.findByText("تم");
    expect(calls.filter((call) => call.method === "POST")).toEqual([{ method: "POST", path: "/manage/requests/r1/decide", body: { action: "approve" } }]);
  });

  it("does not offer deciding one's own request", async () => {
    stubManage({ requests: [request({ employeeId: "u1" })] });
    render(<AttendanceManageScreen session={session} user={person(["Manager"])} onBack={() => {}} />);
    fireEvent.click(await screen.findByRole("button", { name: /طلبات التصحيح/ }));
    expect(await screen.findByText("طلبك يعتمده مسؤول آخر")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "قبول" })).toBeNull();
  });

  it("goes from the summary to one employee's statement", async () => {
    stubManage();
    render(<AttendanceManageScreen session={session} user={person(["Manager"])} onBack={() => {}} />);
    fireEvent.click(await screen.findByRole("button", { name: "التقارير" }));
    fireEvent.click(await screen.findByRole("button", { name: "محمد" }));
    expect(await screen.findByRole("heading", { name: "محمد" })).toBeTruthy();
    expect(screen.getByText("يوم واحد")).toBeTruthy();
    expect(screen.getByText("16:15")).toBeTruthy();
  });
});

const day = (value: Partial<AttendanceDay> = {}): AttendanceDay => ({
  employeeId: "e1", employeeName: "أحمد", branchId: "b1", date: "2026-12-21", required: 480, actual: 450, late: 30, early: 0, overtime: 0, shortage: 30, absent: false, off: false, open: false, ...value,
});

describe("«الانضباط»", () => {
  it("does not offer its reports while nothing of it is counted", async () => {
    stubManage();
    render(<AttendanceManageScreen session={session} user={person(["Manager"])} onBack={() => {}} />);
    fireEvent.click(await screen.findByRole("button", { name: "التقارير" }));
    await screen.findByLabelText("التقرير");
    expect(screen.queryByRole("option", { name: "الانضباط" })).toBeNull();
    expect(screen.queryByRole("option", { name: "الساعات المطلوبة والفعلية" })).toBeNull();
  });

  it("shows only the counted columns, and no final difference while a day is open", async () => {
    stubManage({ uses: ["late"], days: [day(), day({ employeeId: "e2", employeeName: "محمد", actual: null, late: 0, shortage: 0, open: true })] });
    render(<AttendanceManageScreen session={session} user={person(["Manager"])} onBack={() => {}} />);
    fireEvent.click(await screen.findByRole("button", { name: "التقارير" }));
    fireEvent.change(await screen.findByLabelText("التقرير"), { target: { value: "discipline" } });
    expect(await screen.findByRole("columnheader", { name: "مدة التأخير" })).toBeTruthy();
    expect(screen.queryByRole("columnheader", { name: "أيام الغياب" })).toBeNull();
    fireEvent.change(screen.getByLabelText("التقرير"), { target: { value: "compare" } });
    expect(await screen.findByText("\u200e-0:30")).toBeTruthy();
    expect(screen.getByText("غير نهائي (1)")).toBeTruthy();
  });

  it("asks to confirm the time of an automatically closed shift", async () => {
    const calls = stubManage({ incomplete: [period({ id: "p9", workDate: "2026-12-22", inAt: "2026-12-22T06:00:00Z", outAt: "2026-12-22T14:00:00Z", outSource: "Auto", needsReview: true, state: "Estimated", minutes: 480 })] });
    render(<AttendanceManageScreen session={session} user={person(["Manager"])} onBack={() => {}} />);
    fireEvent.click(await screen.findByRole("button", { name: /غير المكتملة/ }));
    fireEvent.click(await screen.findByRole("button", { name: "مراجعة الوقت" }));
    fireEvent.change(screen.getByLabelText("السبب"), { target: { value: "أكده الموظف" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await screen.findByText("تم");
    expect(calls.find((call) => call.path === "/manage/periods")?.body).toMatchObject({ attendanceId: "p9", outTime: "16:00" });
  });
});

describe("«إعدادات الدوام»", () => {
  const definition = (key: string, label: string, value: Partial<SettingDefinition> = {}): SettingDefinition => ({
    key, section: "عام", label, default: false, valueKind: null, valueLabel: null, defaultValue: null, min: 1, max: 366, general: false, needs: null, ...value,
  });
  const base = {
    canEdit: true, canEditAll: true, today: "2026-12-23", scope: "General", id: null,
    definitions: [
      definition("enabled", "تفعيل النظام", { default: true, general: true }),
      definition("requestDeadline", "مهلة الطلب", { valueKind: "number", valueLabel: "عدد الأيام", defaultValue: "7" }),
      definition("schedule", "وقت الدوام", { valueKind: "time", valueLabel: "البداية والنهاية", defaultValue: "08:00-16:00" }),
      definition("late", "احتساب التأخير", { needs: ["schedule"] }),
    ],
    levels: [{ key: "simple", title: "بسيط", description: "", values: {} }, { key: "organized", title: "منظم", description: "", values: { schedule: { on: true, value: "08:00-16:00" }, late: on } }],
    values: { enabled: on, requestDeadline: { on: false, value: "7" }, schedule: { on: false, value: "08:00-16:00" }, late: off },
    inherited: { enabled: on, requestDeadline: { on: false, value: "7" }, schedule: { on: false, value: "08:00-16:00" }, late: off },
    branches: [{ id: "b1", name: "الرئيسي", custom: false }], groups: [], employees: [{ id: "e1", name: "أحمد", custom: false }],
  };
  const reply = (call: Call) => {
    const target = new URLSearchParams(call.path.split("?")[1]);
    const scope = target.get("scope") ?? "General";
    return { body: { ...base, scope, id: target.get("id"), values: call.method === "PUT" ? call.body : scope === "General" ? base.values : {} } };
  };

  it("shows a value field only once its option is on, and saves", async () => {
    const calls = stub(reply);
    render(<AttendanceSettingsScreen session={session} onBack={() => {}} />);
    fireEvent.click(await screen.findByRole("switch", { name: "مهلة الطلب" }));
    fireEvent.change(screen.getByLabelText("عدد الأيام"), { target: { value: "3" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await screen.findByText("حُفظت إعدادات الدوام.");
    expect(calls.at(-1)).toMatchObject({ method: "PUT", path: "/manage/settings?scope=General", body: { requestDeadline: { on: true, value: "3" } } });
  });

  it("previews a ready level before saving, and unlocks an option only with what it needs", async () => {
    const calls = stub(reply);
    render(<AttendanceSettingsScreen session={session} onBack={() => {}} />);
    expect((await screen.findByRole("switch", { name: "احتساب التأخير" }) as HTMLInputElement).disabled).toBe(true);
    expect(screen.getByRole("button", { name: "بسيط" }).getAttribute("aria-pressed")).toBe("true");
    fireEvent.click(screen.getByRole("button", { name: "منظم" }));
    expect(screen.getByText("وقت الدوام: 08:00 – 16:00")).toBeTruthy();
    expect(screen.getByText("نتائج الأيام السابقة تبقى كما هي.")).toBeTruthy();
    expect((screen.getByRole("switch", { name: "احتساب التأخير" }) as HTMLInputElement).disabled).toBe(false);
    expect(calls.every((call) => call.method === "GET")).toBe(true);
  });

  it("saves for one employee only what was changed there, and can return to the inherited value", async () => {
    const calls = stub(reply);
    render(<AttendanceSettingsScreen session={session} onBack={() => {}} />);
    fireEvent.change(await screen.findByLabelText("الإعدادات لـ"), { target: { value: "Employee|e1" } });
    fireEvent.click(await screen.findByRole("switch", { name: "وقت الدوام" }));
    expect(screen.queryByRole("switch", { name: "تفعيل النظام" })).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "إرجاع إلى الموروث" }));
    expect((screen.getByRole("button", { name: "حفظ" }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByRole("switch", { name: "وقت الدوام" }));
    fireEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await screen.findByText("حُفظت إعدادات الدوام.");
    expect(calls.at(-1)).toMatchObject({ path: "/manage/settings?scope=Employee&id=e1", body: { schedule: { on: true, value: "08:00-16:00" } } });
    expect(Object.keys(calls.at(-1)?.body ?? {})).toEqual(["schedule"]);
  });

  it("creates a group with its employees", async () => {
    const calls = stub(reply);
    render(<AttendanceSettingsScreen session={session} onBack={() => {}} />);
    fireEvent.click(await screen.findByRole("button", { name: "المجموعات" }));
    fireEvent.click(screen.getByRole("button", { name: "مجموعة جديدة" }));
    fireEvent.change(screen.getByLabelText("الاسم"), { target: { value: "المسائية" } });
    fireEvent.click(screen.getByLabelText("أحمد"));
    fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(calls.at(-1)).toMatchObject({ path: "/manage/groups", body: { name: "المسائية", priority: 1, members: ["e1"] } }));
  });

  it("is read-only for a supervisor", async () => {
    stub((call) => ({ body: { ...reply(call).body, canEdit: false, canEditAll: false } }));
    render(<AttendanceSettingsScreen session={session} onBack={() => {}} />);
    await screen.findByText("تشاهد الإعدادات فقط. التعديل للمدير.");
    expect(screen.queryByRole("button", { name: "حفظ" })).toBeNull();
    expect((screen.getByRole("switch", { name: "مهلة الطلب" }) as HTMLInputElement).matches(":disabled")).toBe(true);
  });
});
