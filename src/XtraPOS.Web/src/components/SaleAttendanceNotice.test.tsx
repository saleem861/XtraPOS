import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { MyAttendance } from "../api/attendance";
import { closePunch, listenForPunch, requestPunch } from "../attendance/punchNow";
import { resetPhoneUi } from "../centralHost/mobile";
import type { DeviceSession } from "../types/setup";
import { PunchNowSheet } from "./PunchNowSheet";
import { SaleAttendanceNotice } from "./SaleAttendanceNotice";

const session = { deviceId: "d1", branchId: "b1", deviceToken: "t" } as unknown as DeviceSession;
const flush = (ms = 0) => act(async () => { await vi.advanceTimersByTimeAsync(ms); });

let replies: Record<string, unknown>;
let calls: string[];
beforeEach(() => {
  vi.useFakeTimers();
  localStorage.clear();
  calls = [];
  replies = { "POST /sale-notice": { show: true }, "GET /sale-notice": { present: false, inAt: null }, "POST /sale-notice/phone": { phones: 1 }, "POST /sale-notice/dismiss": {} };
  vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
    const call = `${init?.method ?? "GET"} ${String(url).replace("/api/attendance", "")}`;
    calls.push(call);
    return call in replies ? new Response(JSON.stringify(replies[call]), { status: 200 }) : new Response("{}", { status: 404 });
  }));
});
afterEach(() => { cleanup(); closePunch(); resetPhoneUi(); vi.useRealTimers(); vi.unstubAllGlobals(); });

const Till = ({ selling = true }: { selling?: boolean }) => <SaleAttendanceNotice session={session} userId="u1" selling={selling} />;
const started = () => calls.filter((call) => call === "POST /sale-notice").length;

describe("selling without clocking in", () => {
  it("asks only when a sale starts, and ignoring keeps it away from the next sales", async () => {
    const view = render(<Till selling={false} />);
    await flush();
    expect(calls).toEqual([]);
    view.rerender(<Till />);
    await flush();
    expect(screen.getByText("لم تسجّل حضورك اليوم")).toBeTruthy();
    // المؤشر يبقى في حقل الصنف.
    expect(fireEvent.mouseDown(screen.getByRole("button", { name: "تجاهل" }))).toBe(false);
    fireEvent.click(screen.getByRole("button", { name: "تجاهل" }));
    await flush();
    expect(calls).toContain("POST /sale-notice/dismiss");
    view.rerender(<Till selling={false} />);
    view.rerender(<Till />);
    await flush();
    expect(started()).toBe(1);
    expect(screen.queryByRole("status")).toBeNull();
  });

  it("hides by itself and comes back with the next sale", async () => {
    const view = render(<Till />);
    await flush();
    await flush(31_000);
    expect(screen.queryByRole("status")).toBeNull();
    view.rerender(<Till selling={false} />);
    view.rerender(<Till />);
    await flush();
    expect(screen.getByText("لم تسجّل حضورك اليوم")).toBeTruthy();
  });

  it("shows nothing for an exempt or present employee, or without a connection", async () => {
    replies["POST /sale-notice"] = { show: false };
    render(<Till />);
    await flush();
    expect(screen.queryByRole("status")).toBeNull();
    cleanup();
    localStorage.clear();
    delete replies["POST /sale-notice"];
    render(<Till />);
    await flush();
    expect(screen.queryByRole("status")).toBeNull();
  });

  it("sends the fingerprint request to the phone and confirms when it arrives", async () => {
    render(<Till />);
    await flush();
    fireEvent.click(screen.getByRole("button", { name: "سجّل حضوري" }));
    await flush();
    expect(screen.getByText("ابصم على جوالك")).toBeTruthy();
    replies["GET /sale-notice"] = { present: true, inAt: "2026-12-29T06:15:00Z" };
    await flush(3000);
    expect(screen.getByText("تم تسجيل حضورك")).toBeTruthy();
    expect(screen.getByText(/08:15|8:15/)).toBeTruthy();
    await flush(5000);
    expect(screen.queryByRole("status")).toBeNull();
  });

  it("says what to do when no phone receives alerts", async () => {
    replies["POST /sale-notice/phone"] = { phones: 0 };
    render(<Till />);
    await flush();
    fireEvent.click(screen.getByRole("button", { name: "سجّل حضوري" }));
    await flush();
    expect(screen.getByText("جوالك لا يستقبل التنبيهات بعد")).toBeTruthy();
  });
});

describe("the phone after pressing the alert", () => {
  const mine = (value: Partial<MyAttendance> = {}) => ({
    enabled: true, settings: { enabled: { on: true, value: null } }, timeZone: "Asia/Hebron", now: "2026-12-29T06:15:00Z", today: "2026-12-29", from: "2026-12-01", to: "2026-12-31", state: "none", current: null, finished: [],
    previous: null, periods: [], requests: [], days: [], unseen: 0, summary: {}, ...value,
  });

  it("opens clocking in with one button, then closes", async () => {
    replies["GET /mine"] = mine();
    const current = { id: "p1", employeeId: "u1", workDate: "2026-12-29", inAt: "2026-12-29T06:15:00Z", outAt: null, state: "Working", minutes: 0, inSource: "Punch" };
    replies["POST /punch"] = mine({ state: "working", current: current as MyAttendance["current"] });
    window.history.replaceState(null, "", "/?punch=1");
    listenForPunch();
    expect(window.location.search).toBe("");
    render(<PunchNowSheet session={session} userId="u1" />);
    await flush();
    // بلا بصمة مفعّلة لا يُسجَّل شيء لمجرد فتح الإشعار.
    expect(calls).not.toContain("POST /punch");
    replies["GET /mine"] = replies["POST /punch"];
    fireEvent.click(screen.getByRole("button", { name: "ابصم لتسجيل حضورك" }));
    await flush();
    expect(screen.getByText(/تم تسجيل حضورك/)).toBeTruthy();
    await flush(4000);
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("a sale on the phone itself opens the same window without a push", async () => {
    resetPhoneUi(true);
    replies["GET /mine"] = mine();
    render(<><Till /><PunchNowSheet session={session} userId="u1" /></>);
    await flush();
    fireEvent.click(screen.getByRole("button", { name: "سجّل حضوري" }));
    await flush();
    expect(screen.getByRole("dialog", { name: "تسجيل الحضور" })).toBeTruthy();
    expect(calls).not.toContain("POST /sale-notice/phone");
  });

  it("leaves nothing open when the shift is already done", async () => {
    replies["GET /mine"] = mine({ state: "done", finished: [{ id: "p", inAt: "2026-12-29T04:00:00Z", outAt: "2026-12-29T05:00:00Z", minutes: 60 }] as unknown as MyAttendance["finished"] });
    requestPunch();
    render(<PunchNowSheet session={session} userId="u1" />);
    await flush();
    expect(screen.queryByRole("dialog")).toBeNull();
  });
});
