import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AttendancePeriod, AttendanceRequest, AttendanceSettings, ManagedAttendance, MyAttendance, SettingValues } from "../api/attendance";
import { leaveOnLogout, rememberLeaving } from "../attendance/autoPunch";
import { checkText, gapText } from "../attendance/attendanceRules";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { AttendanceCard, useMyAttendance } from "./AttendanceCard";
import { AttendanceManageScreen } from "./AttendanceManageScreen";
import { AttendanceSettingsScreen } from "./AttendanceSettingsScreen";

const session = { deviceId: "d1", branchId: "b1", deviceToken: "t", businessName: "شركة", branchName: "الرئيسي" } as unknown as DeviceSession;
const user = { userId: "u1", displayName: "سليم", branchName: "الرئيسي", permissions: [], roles: [] } as unknown as CurrentUser;
const on = (value: string | null = null) => ({ on: true, value });
const base: SettingValues = { enabled: on(), forgotRequests: on(), requireApproval: on(), overnight: on() };
const NOW = "2026-12-23T10:40:00Z";
const period = (value: Partial<AttendancePeriod> = {}): AttendancePeriod => ({
  id: "p1", employeeId: "e1", employeeName: "أحمد", branchId: "b1", branchName: "الرئيسي", workDate: "2026-12-23", inAt: "2026-12-23T06:15:00Z", outAt: null,
  inSource: "Punch", outSource: null, originalIn: null, originalOut: null, needsReview: false, state: "Working", minutes: 265, ...value,
});
const mine = (settings: SettingValues = {}, value: Partial<MyAttendance> = {}): MyAttendance => ({
  enabled: true, settings: { ...base, ...settings }, timeZone: "Asia/Hebron", now: NOW, today: "2026-12-23", from: "2026-12-01", to: "2026-12-31", state: "none", current: null, finished: [], previous: null,
  periods: [], requests: [], days: [], unseen: 0, summary: { workDays: 0, completedMinutes: 0, averageMinutes: null, runningMinutes: 0, incomplete: 0, forgotten: 0, corrected: 0 }, branchId: "b1", ...value,
});
const working = (settings: SettingValues = {}, value: Partial<AttendancePeriod> = {}) => mine(settings, { state: "working", current: period(value), periods: [period(value)] });

interface Call { method: string; path: string; body: Record<string, unknown> | null }
function stub(answer: (call: Call) => { status?: number; body?: unknown } | Error | undefined) {
  const calls: Call[] = [];
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    const call = { method: init?.method ?? "GET", path: String(url).replace("/api/attendance", ""), body: init?.body ? JSON.parse(String(init.body)) : null };
    calls.push(call);
    const reply = answer(call) ?? { status: 404 };
    if (reply instanceof Error) return Promise.reject(reply);
    return Promise.resolve(new Response(JSON.stringify(reply.body ?? {}), { status: reply.status ?? 200, headers: { "Content-Type": "application/json" } }));
  }));
  return calls;
}
const punches = (calls: Call[]) => calls.filter((call) => call.path === "/punch").map((call) => call.body);

async function swipe(label: string, distance: number) {
  const thumb = await screen.findByRole("slider", { name: label });
  vi.spyOn(thumb.parentElement!, "getBoundingClientRect").mockReturnValue({ width: 176 } as DOMRect);
  vi.spyOn(thumb, "getBoundingClientRect").mockReturnValue({ width: 76 } as DOMRect);
  for (const [type, clientX] of [["pointerdown", 200], ["pointermove", 200 + distance], ["pointerup", 200 + distance]] as const) {
    fireEvent(thumb, Object.assign(new MouseEvent(type, { bubbles: true, clientX }), { pointerId: 1 }));
  }
}

const Card = () => <AttendanceCard attendance={useMyAttendance(session, "u1")} onLog={() => {}} />;

beforeEach(() => { localStorage.clear(); vi.spyOn(Date, "now").mockReturnValue(Date.parse(NOW)); });
afterEach(() => { cleanup(); vi.restoreAllMocks(); vi.unstubAllGlobals(); });

const arrival = (value: Partial<AttendanceRequest> = {}): AttendanceRequest => ({
  id: "r1", employeeId: "e1", employeeName: "أحمد", branchId: "b1", branchName: "الرئيسي", attendanceId: "p1", kind: "In", workDate: "2026-12-23", oldIn: null, oldOut: null,
  newIn: "2026-12-23T06:15:00Z", newOut: null, reason: null, status: "Pending", createdAt: "2026-12-23T07:30:00Z", decidedAt: null, decidedByName: null, decisionNote: null, seenAt: null, ...value,
});

describe("a forgotten arrival", () => {
  it("puts the employee on duty at once, so the next swipe is leaving", async () => {
    const opened = { ...working({}, { inSource: "Requested" }), requests: [arrival()] };
    const calls = stub((call) => ({ body: call.path === "/requests" ? opened : mine() }));
    render(<Card />);
    fireEvent.click(await screen.findByRole("button", { name: "نسيت التسجيل؟" }));
    fireEvent.click(screen.getByLabelText("نسيت تسجيل الحضور"));
    fireEvent.change(screen.getByLabelText("وقت الحضور"), { target: { value: "08:15" } });
    fireEvent.click(screen.getByRole("button", { name: "إرسال الطلب" }));
    expect(await screen.findByRole("slider", { name: "اسحب لتسجيل الانصراف" })).toBeTruthy();
    expect(screen.getByText("أُرسل طلبك، وأنت الآن على رأس العمل.")).toBeTruthy();
    expect(screen.getByText("بانتظار الموافقة")).toBeTruthy();
    expect(calls.at(-1)?.body).toMatchObject({ kind: "In", inTime: "08:15" });
  });

  it("says after a refusal from when the shift counts, or that he must clock in", async () => {
    const refused = arrival({ status: "Rejected" });
    stub(() => ({ body: { ...working({}, { inSource: "Correction", inAt: refused.createdAt }), requests: [refused] } }));
    render(<Card />);
    expect((await screen.findByText(/رُفض وقت الحضور الذي طلبته/)).textContent).toContain("09:30 صباحاً");
    expect(screen.getByRole("slider", { name: "اسحب لتسجيل الانصراف" })).toBeTruthy();
    cleanup();
    stub(() => ({ body: mine({}, { requests: [refused] }) }));
    render(<Card />);
    expect(await screen.findByText(/رُفض طلب حضورك. اسحب لتسجيل حضورك/)).toBeTruthy();
  });
});

describe("optional checks", () => {
  it("asks for the branch and code in one window after the swipe, and shows a refusal inside it", async () => {
    let tries = 0;
    const settings = { manualBranch: on(), pin: on() };
    const calls = stub((call) => {
      if (call.path !== "/punch") return { body: mine(settings, { hasPin: true, branches: [{ id: "b1", name: "الرئيسي" }, { id: "b2", name: "المخزن" }] }) };
      tries += 1;
      return tries === 1 ? { status: 403, body: { message: "رمز الدوام غير صحيح." } } : { body: working(settings) };
    });
    render(<Card />);
    await swipe("اسحب لتسجيل الحضور", -100);
    const dialog = screen.getByRole("dialog");
    expect(punches(calls)).toHaveLength(0);
    expect((within(dialog).getByRole("button", { name: "تأكيد" }) as HTMLButtonElement).disabled).toBe(true);
    fireEvent.change(within(dialog).getByLabelText("الفرع الذي تعمل فيه الآن"), { target: { value: "b2" } });
    fireEvent.change(within(dialog).getByLabelText("رمز الدوام"), { target: { value: "12a34" } });
    fireEvent.click(within(dialog).getByRole("button", { name: "تأكيد" }));
    expect((await within(dialog).findByRole("alert")).textContent).toBe("رمز الدوام غير صحيح.");
    fireEvent.click(within(dialog).getByRole("button", { name: "تأكيد" }));
    await screen.findByText("على رأس العمل");
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(punches(calls)[1]).toMatchObject({ action: "in", proof: { branchId: "b2", pin: "1234" } });
  });

  it("sends the location only when it is switched on, and offers a request when refused outside the branch", async () => {
    const locate = vi.fn((done: (value: unknown) => void) => done({ coords: { latitude: 31.5, longitude: 35.1, accuracy: 12 } }));
    vi.stubGlobal("navigator", Object.assign(Object.create(navigator), { geolocation: { getCurrentPosition: locate } }));
    stub((call) => ({ body: call.path === "/punch" ? working() : mine() }));
    const quiet = render(<Card />);
    await swipe("اسحب لتسجيل الحضور", -100);
    await screen.findByText("على رأس العمل");
    expect(locate).not.toHaveBeenCalled();
    quiet.unmount();

    const calls = stub((call) => (call.path === "/punch" ? { status: 403, body: { message: "أنت خارج الفرع بنحو 900 متر.", details: { canAsk: true } } } : { body: mine({ location: on("150") }) }));
    render(<Card />);
    await swipe("اسحب لتسجيل الحضور", -100);
    fireEvent.click(await screen.findByRole("button", { name: "إرسال طلب إلى المسؤول" }));
    expect(punches(calls)[0]).toMatchObject({ proof: { latitude: 31.5, longitude: 35.1, accuracy: 12 } });
    expect((screen.getByLabelText("وقت الحضور") as HTMLInputElement).value).toBe("12:40");
    fireEvent.click(screen.getByRole("button", { name: "إرسال الطلب" }));
    await waitFor(() => expect(calls.at(-1)).toMatchObject({ path: "/requests", body: { kind: "In", inTime: "12:40" } }));
  });
});

describe("outside the branch and the map", () => {
  it("records a far punch and tells the employee until dismissed", async () => {
    stub((call) => ({ body: call.path === "/punch" ? { ...working(), outsideMeters: 785 } : mine() }));
    render(<Card />);
    await swipe("اسحب لتسجيل الحضور", -100);
    const alert = await screen.findByRole("alert");
    expect(alert.textContent).toContain("تم تسجيل حضورك");
    expect(alert.textContent).toContain("خارج الفرع بنحو 790 متر");
    expect(screen.getByText("على رأس العمل")).toBeTruthy();
    fireEvent.click(within(alert).getByRole("button", { name: "حسناً" }));
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("sets a branch's place on the map without standing in it, and only after the pin is moved", async () => {
    const data = {
      canEdit: true, canEditAll: true, today: "2026-12-23", scope: "General", id: null, levels: [], inherited: {}, groups: [], employees: [],
      branches: [{ id: "b1", name: "الأول", custom: false, hasLocation: true, latitude: 32.31, longitude: 35.03 }, { id: "b2", name: "الثاني", custom: false, hasLocation: false }],
      definitions: [{ key: "location", section: "التحقق", label: "الموقع", default: false, valueKind: "number", valueLabel: "النطاق", defaultValue: "150", min: 30, max: 5000, general: false, needs: null }],
      values: { location: on("60") },
    } as unknown as AttendanceSettings;
    const calls = stub((call) => ({ body: call.method === "PUT" ? { message: "" } : data }));
    render(<AttendanceSettingsScreen session={session} onBack={() => {}} />);
    fireEvent.click(await screen.findByRole("button", { name: "موقع الثاني على الخريطة" }));
    const dialog = screen.getByRole("dialog", { name: "موقع الثاني" });
    expect(dialog.textContent).toContain("تبدأ الخريطة من الأول");
    expect(dialog.textContent).toContain("60 متر");
    const save = within(dialog).getByRole("button", { name: "تثبيت الموقع" }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);
    const map = within(dialog).getByRole("application");
    for (const [type, clientX] of [["pointerdown", 200], ["pointermove", 100], ["pointerup", 100]] as const) {
      fireEvent(map, Object.assign(new MouseEvent(type, { bubbles: true, clientX }), { pointerId: 1 }));
    }
    fireEvent.click(save);
    await screen.findByText("ثُبّت موقع الثاني.");
    const sent = calls.at(-1)!;
    expect(sent.path).toBe("/manage/branches/b2/location");
    // سُحبت الخريطة 100 بكسل إلى اليسار: المكان إلى الشرق على خط العرض نفسه.
    expect(sent.body!.latitude).toBeCloseTo(32.31, 6);
    expect(sent.body!.longitude).toBeCloseTo(35.03 + (100 * 360) / (256 * 2 ** 16), 6);
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.getAllByText("موقعه محفوظ")).toHaveLength(2);
  });
});

describe("offline, breaks and automatic punches", () => {
  it("keeps a swipe made without a connection and sends it once the connection is back", async () => {
    let online = false;
    const calls = stub((call) => (call.path === "/mine" && !punches(calls).length ? { body: mine({ offline: on() }) } : online ? { body: working({ offline: on() }) } : new Error("network")));
    render(<Card />);
    await swipe("اسحب لتسجيل الحضور", -100);
    expect(await screen.findByText(/سيُرسل عند عودة الاتصال/)).toBeTruthy();
    expect(screen.getByText("على رأس العمل")).toBeTruthy();
    vi.spyOn(Date, "now").mockReturnValue(Date.parse(NOW) + 600000);
    online = true;
    window.dispatchEvent(new Event("online"));
    await waitFor(() => expect(screen.queryByText(/سيُرسل عند عودة الاتصال/)).toBeNull());
    const [first, second] = punches(calls);
    expect(second).toMatchObject({ action: "in", key: first!.key, agoSeconds: 600 });
    expect(punches(calls)).toHaveLength(2);
  });

  it("starts and ends a break with its own button, shown only when breaks are on", async () => {
    stub(() => ({ body: working() }));
    const plain = render(<Card />);
    await screen.findByText("على رأس العمل");
    expect(screen.queryByRole("button", { name: "استراحة" })).toBeNull();
    plain.unmount();
    const calls = stub((call) => ({ body: call.body?.action === "break" ? working({ breaks: on() }, { breakSince: "2026-12-23T10:40:00Z" }) : working({ breaks: on() }) }));
    render(<Card />);
    fireEvent.click(await screen.findByRole("button", { name: "استراحة" }));
    expect(await screen.findByText("في استراحة")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "إنهاء الاستراحة" }));
    expect(await screen.findByText("على رأس العمل")).toBeTruthy();
    expect(punches(calls).map((body) => body?.action)).toEqual(["break", "resume"]);
  });

  it("clocks in by itself only when enabled and not right after leaving", async () => {
    const calls = stub((call) => ({ body: call.path === "/punch" ? working({ autoIn: on() }) : mine({ autoIn: on() }) }));
    const view = render(<Card />);
    await screen.findByText("على رأس العمل");
    expect(punches(calls)).toHaveLength(1);
    expect(punches(calls)[0]).toMatchObject({ action: "in", auto: true });
    view.unmount();
    const left = stub(() => ({ body: mine({ autoIn: on() }, { periods: [period({ outAt: "2026-12-23T09:00:00Z", state: "Completed" })] }) }));
    render(<Card />);
    await screen.findByText("لم تسجل حضورك بعد");
    expect(punches(left)).toHaveLength(0);
  });

  it("clocks out on logout only when enabled and working", async () => {
    const calls = stub(() => ({ body: mine() }));
    rememberLeaving(session, working());
    await leaveOnLogout(session);
    expect(calls).toHaveLength(0);
    rememberLeaving(session, working({ autoOut: on() }));
    await leaveOnLogout(session);
    await leaveOnLogout(session);
    expect(punches(calls)).toEqual([expect.objectContaining({ action: "out", auto: true })]);
  });

  it("reminds by the schedule and shows last month's summary until it is closed", async () => {
    const summary = { workDays: 24, completedMinutes: 11520, averageMinutes: 480, runningMinutes: 0, incomplete: 0, forgotten: 0, corrected: 0 };
    stub(() => ({ body: mine({ remindIn: on(), monthlySummary: on() }, { shift: { startAt: "2026-12-23T06:00:00Z", endAt: "2026-12-23T14:00:00Z" }, lastMonth: { month: "2026-11-01", summary } }) }));
    const view = render(<Card />);
    expect(await screen.findByText(/بدأ دوامك الساعة 08:00 صباحاً/)).toBeTruthy();
    expect(screen.getByText(/نوفمبر 2026/).textContent).toContain("192 ساعة");
    fireEvent.click(screen.getByRole("button", { name: "إخفاء الملخص" }));
    view.unmount();
    render(<Card />);
    await screen.findByText(/بدأ دوامك/);
    expect(screen.queryByText(/نوفمبر 2026/)).toBeNull();
  });
});

const request: AttendanceRequest = {
  id: "r1", employeeId: "e1", employeeName: "أحمد", branchId: "b1", branchName: "الرئيسي", attendanceId: null, kind: "In", workDate: "2026-12-22", oldIn: null, oldOut: null,
  newIn: "2026-12-22T06:00:00Z", newOut: null, reason: null, status: "Pending", createdAt: NOW, decidedAt: null, decidedByName: null, decisionNote: null, seenAt: null,
};
const managed = (settings: SettingValues = {}, value: Partial<ManagedAttendance> = {}): ManagedAttendance => ({
  now: NOW, today: "2026-12-23", from: "2026-12-23", to: "2026-12-23", timeZone: "Asia/Hebron", all: true, selfId: "u1", canManual: true, settings: { ...base, ...settings }, branches: [{ id: "b1", name: "الرئيسي" }],
  employees: [{ id: "e1", name: "أحمد", number: null, branchId: "b1" }], periods: [period()], working: [period()], incomplete: [], requests: [], forgotThisMonth: [], elsewhere: [], days: [], uses: [], ...value,
});

describe("management", () => {
  it("shows alerts and a punch made outside the branch only when collected", async () => {
    stub((call) => (call.path.startsWith("/manage/alerts")
      ? { body: { alerts: [{ key: "lateAlert", label: "تأخروا اليوم", count: 1, names: ["أحمد"] }], summary: null } }
      : { body: managed({ lateAlert: on() }, { checks: [{ id: "c1", attendanceId: "p1", employeeId: "e1", side: "In", at: "2026-12-23T06:15:00Z", methods: "location,fingerprint", outside: true, distance: 900, address: null, deviceInfo: null, hasPhoto: false }] }) }));
    render(<AttendanceManageScreen session={session} user={user} onBack={() => {}} />);
    expect(await screen.findByText("تأخروا اليوم (1)")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "خارج الفرع" }));
    expect(screen.getByRole("dialog").textContent).toContain("خارج الفرع (900 متر)");
  });

  it("limits a substitute approver to the requests, and a supervisor to one approval", async () => {
    stub(() => ({ body: managed({ managerApproval: on() }, { all: false, onlyRequests: true, requests: [request, { ...request, id: "r2", employeeName: "خالد", firstApprovedByName: "المشرف" }] }) }));
    render(<AttendanceManageScreen session={session} user={user} onBack={() => {}} />);
    expect(await screen.findByText("ينتظر موافقة المدير")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "الإعدادات" })).toBeNull();
    expect(screen.getAllByRole("button", { name: "قبول" })).toHaveLength(1);
    fireEvent.click(screen.getByRole("button", { name: "أحمد" }));
    expect(within(screen.getByRole("dialog")).getByRole("button", { name: "موافقة" })).toBeTruthy();
    expect(within(screen.getByRole("dialog")).queryByRole("button", { name: "تعديل وموافقة" })).toBeNull();
  });

  it("picks approvers by name and adds the current network", async () => {
    const definition = { section: "التحقق", default: false, valueLabel: null, defaultValue: "", min: 1, max: 9, general: true, needs: null };
    const data = {
      canEdit: true, canEditAll: true, today: "2026-12-23", scope: "General", id: null, levels: [], inherited: {}, branches: [], groups: [], employees: [{ id: "e1", name: "أحمد", custom: false }], devices: [],
      definitions: [{ ...definition, key: "approvers", label: "مسؤولون بدلاء", valueKind: "employees" }, { ...definition, key: "network", label: "شبكة الفرع", valueKind: "ips" }],
      values: { approvers: { on: true, value: "" }, network: { on: true, value: "" } },
    } as unknown as AttendanceSettings;
    const calls = stub((call) => ({ body: call.path === "/manage/network" ? { address: "203.0.113.7" } : data }));
    render(<AttendanceSettingsScreen session={session} onBack={() => {}} />);
    fireEvent.change(await screen.findByLabelText("مسؤولون بدلاء", { selector: "select" }), { target: { value: "e1" } });
    fireEvent.click(screen.getByRole("button", { name: "إضافة شبكتي الحالية" }));
    await screen.findByRole("button", { name: "حذف 203.0.113.7" });
    expect(screen.getByText("مسؤولون بدلاء: أحمد")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(calls.at(-1)).toMatchObject({ method: "PUT", body: { approvers: { on: true, value: "e1" }, network: { on: true, value: "203.0.113.7" } } }));
  });

  it("never loses a setting silently: leaving with unsaved changes asks first", async () => {
    const data = {
      canEdit: true, canEditAll: true, today: "2026-12-23", scope: "General", id: null, levels: [], inherited: {}, branches: [], groups: [], employees: [],
      definitions: [{ key: "multiplePeriods", section: "العامة", label: "أكثر من فترة", default: false, valueKind: null, valueLabel: null, defaultValue: null, min: 1, max: 9, general: false, needs: null }],
      values: { multiplePeriods: { on: false, value: null } },
    } as unknown as AttendanceSettings;
    const calls = stub((call) => ({ body: call.method === "PUT" ? { ...data, values: call.body } : data }));
    const onBack = vi.fn();
    render(<AttendanceSettingsScreen session={session} onBack={onBack} />);
    fireEvent.click(await screen.findByRole("switch", { name: "أكثر من فترة" }));
    expect(screen.getByRole("status").textContent).toContain("لم تُحفظ بعد");
    fireEvent.click(screen.getByRole("button", { name: /رجوع/ }));
    expect(onBack).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "حفظ والخروج" }));
    await waitFor(() => expect(onBack).toHaveBeenCalledTimes(1));
    expect(calls.at(-1)).toMatchObject({ method: "PUT", body: { multiplePeriods: { on: true } } });
  });

  it("words checks and gaps plainly", () => {
    expect(checkText([])).toBe("—");
    expect(gapText(0)).toBe("مطابق");
    expect(gapText(80)).toBe("بعد 1:20");
    expect(gapText(-10)).toBe("قبل 0:10");
  });
});
