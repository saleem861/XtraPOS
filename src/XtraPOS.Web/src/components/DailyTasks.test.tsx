import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { createDailyTasksClient, type DailyTask, type MyTasks, type TaskSetup } from "../api/dailyTasks";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { DailyTasksFollowScreen } from "./DailyTasksFollowScreen";
import { MyTasksScreen } from "./DailyTasks";
import { DailyTasksSetupScreen } from "./DailyTasksSetupScreen";
import { HomeScreen } from "./HomeScreen";

const session = { deviceId: "d1", deviceToken: "t1", branchId: "b1", branchName: "الفرع الاول" } as DeviceSession;
const task = (patch: Partial<DailyTask>): DailyTask => ({
  id: "t1", title: "تنظيف الرصيف", details: null, section: "التنظيف", priority: 2, weight: 1, status: "Pending", dueKind: "day", opensAt: null, dueAt: null, late: false, issue: false, locked: false, shared: false,
  employeeId: "e1", employeeName: "سامي", branchId: "b1", branchName: "الفرع الاول", templateId: "m1", finishedAt: null, doneBy: null, reason: null, canUndo: false, fields: [], values: {}, version: 3, ...patch,
});
const glass = task({ id: "t2", title: "تفقد الزجاج", fields: [{ key: "g", kind: "match", label: "الزجاج نظيف", required: true, askReason: true }] });
const mine = (tasks: DailyTask[], patch: Partial<MyTasks> = {}): MyTasks => ({ enabled: true, title: "مهامي اليومية", now: "2026-12-26T08:00:00Z", today: "2026-12-26", day: "2026-12-26", timeZone: "Asia/Hebron", undoMinutes: 10, tasks, ...patch });
const setup = (patch: Partial<TaskSetup> = {}): TaskSetup => ({
  settings: { enabled: false, title: "مهامي اليومية" }, today: "2026-12-26", timeZone: "Asia/Hebron", attendance: true, eveningStart: "16:00", templates: [], branches: [{ id: "b1", name: "الفرع الاول" }],
  employees: [{ id: "e1", name: "سامي" }], roles: [{ id: "Cashier", name: "كاشير" }], groups: [], warnings: [], saved: null, ...patch,
});

type Call = { path: string; method: string; body: Record<string, any> };
function api(answer: (call: Call) => { body: unknown; status?: number } | Error | undefined) {
  const calls: Call[] = [];
  vi.stubGlobal("fetch", vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
    const call = { path: String(input), method: init?.method ?? "GET", body: init?.body ? JSON.parse(String(init.body)) : {} };
    if (call.path.startsWith("/api/daily-tasks")) calls.push(call);
    const reply = answer(call);
    if (reply instanceof Error) return Promise.reject(reply);
    return Promise.resolve(new Response(JSON.stringify(reply?.body ?? {}), { status: reply ? reply.status ?? 200 : 404 }));
  }));
  return calls;
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("my daily tasks", () => {
  it("finishes a simple task with one tap, and a retry after a lost reply keeps the same key", async () => {
    let lost = true;
    const calls = api((call) => {
      if (call.method === "GET") return { body: mine([task({})]) };
      if (lost) { lost = false; return new TypeError("network"); }
      return { body: mine([task({ status: "Done", canUndo: true, doneBy: "سامي", finishedAt: "2026-12-26T08:00:00Z", version: 4 })]) };
    });
    render(<MyTasksScreen client={createDailyTasksClient(session)} initial={null} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "تم التنفيذ: تنظيف الرصيف" }));
    expect((await screen.findByRole("alert")).textContent).toContain("لم يُسجَّل شيء بعد");
    await userEvent.click(screen.getByRole("button", { name: "تم التنفيذ: تنظيف الرصيف" }));
    expect(await screen.findByRole("button", { name: "تراجع: تنظيف الرصيف" })).toBeTruthy();
    const posts = calls.filter((call) => call.method === "POST");
    expect(posts).toHaveLength(2);
    expect(posts[0].body.key).toBe(posts[1].body.key);
    expect(posts[1].body).toMatchObject({ action: "done", version: 3 });
  });

  it("wants the reason of a mismatch before finishing", async () => {
    const calls = api((call) => (call.method === "GET" ? { body: mine([glass]) } : { body: mine([{ ...glass, status: "Done" }]) }));
    render(<MyTasksScreen client={createDailyTasksClient(session)} initial={null} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "تنفيذ" }));
    const dialog = screen.getByRole("dialog");
    await userEvent.click(within(dialog).getByRole("button", { name: "غير مطابق" }));
    await userEvent.click(within(dialog).getByRole("button", { name: "تم التنفيذ" }));
    expect((within(dialog).getByRole("alert")).textContent).toContain("اكتب سبب");
    await userEvent.type(within(dialog).getByLabelText("سبب الزجاج نظيف"), "مكسور");
    await userEvent.click(within(dialog).getByRole("button", { name: "تم التنفيذ" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(calls.at(-1)!.body.values).toEqual({ g: { text: "bad", reason: "مكسور" } });
  });

  it("keeps what was filled as a draft when the window is closed", async () => {
    const calls = api((call) => (call.method === "GET" ? { body: mine([glass]) } : { body: mine([{ ...glass, status: "Draft" }]) }));
    render(<MyTasksScreen client={createDailyTasksClient(session)} initial={null} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "تنفيذ" }));
    await userEvent.click(screen.getByRole("button", { name: "مطابق" }));
    await userEvent.click(screen.getByRole("button", { name: "إغلاق" }));
    expect(await screen.findByRole("button", { name: "متابعة" })).toBeTruthy();
    expect(calls.at(-1)!.body).toMatchObject({ action: "draft", values: { g: { text: "ok" } } });
  });
});

describe("daily tasks on the home screen", () => {
  const home = (roleCode: string) => {
    const user = { userId: "e1", userName: "سامي", roles: [{ roleCode, roleName: "دور" }], permissions: [] } as unknown as CurrentUser;
    return render(<HomeScreen session={session} user={user} pending={false} onLogout={() => undefined} onReset={() => undefined} />);
  };

  it("shows nothing while the module is off", async () => {
    const calls = api((call) => (call.path.startsWith("/api/daily-tasks") ? { body: mine([], { enabled: false }) } : undefined));
    home("Cashier");
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(screen.queryByText("مهامي اليومية")).toBeNull();
  });

  it("opens the employee's tasks from the card, without the follow-up card", async () => {
    api((call) => (call.path.startsWith("/api/daily-tasks") ? { body: mine([task({ late: true })]) } : undefined));
    home("Cashier");
    const card = await screen.findByRole("button", { name: /مهامي اليومية.*أُنجز 0 من 1/ });
    expect(screen.queryByRole("button", { name: /متابعة المهمات/ })).toBeNull();
    await userEvent.click(card);
    expect(await screen.findByRole("button", { name: "تم التنفيذ: تنظيف الرصيف" })).toBeTruthy();
  });
});

describe("follow-up", () => {
  it("keeps an absent employee out of the figures", async () => {
    api(() => ({ body: { ...mine([]), branches: [{ id: "b1", name: "الفرع الاول" }], absent: ["e2"], tasks: [task({ status: "Done" }), task({ id: "t9", employeeId: "e2", employeeName: "ليلى" })] } }));
    render(<DailyTasksFollowScreen session={session} onBack={() => undefined} />);
    expect(await screen.findByRole("button", { name: /المستحقة\s*1/ })).toBeTruthy();
    expect(screen.getByText("لم يحضر بعد")).toBeTruthy();
    expect(screen.getByText("100%")).toBeTruthy();
  });
});

describe("templates", () => {
  it("builds a template, and asks before losing it", async () => {
    const calls = api((call) => ({ body: setup(call.method === "PUT" ? { templates: [{ id: "m1", name: call.body.name, state: "Active", version: 1, effectiveFrom: "2026-12-26", definition: call.body.definition, updatedAt: "2026-12-26T08:00:00Z", updatedBy: "سليم" }] } : {}) }));
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "نموذج جديد" }));
    await userEvent.type(screen.getByLabelText("اسم النموذج"), "مهام الكاشير");
    await userEvent.click(screen.getByRole("button", { name: "إضافة مهمة" }));
    let dialog = screen.getByRole("dialog");
    await userEvent.click(within(dialog).getByRole("button", { name: "إضافة المهمة" }));
    expect((within(dialog).getByRole("alert")).textContent).toContain("اكتب اسم المهمة");
    await userEvent.type(within(dialog).getByLabelText("اسم المهمة"), "تنظيف شامل");
    await userEvent.selectOptions(within(dialog).getByLabelText("التكرار"), "week");
    await userEvent.click(within(dialog).getByRole("button", { name: "الاثنين" }));
    await userEvent.click(within(dialog).getByRole("button", { name: "إضافة المهمة" }));
    await userEvent.click(screen.getByRole("button", { name: /رجوع/ }));
    dialog = await screen.findByRole("dialog");
    await userEvent.click(within(dialog).getByRole("button", { name: "متابعة التعديل" }));
    await userEvent.click(screen.getByRole("button", { name: "حفظ النموذج" }));
    expect(await screen.findByText("مهام الكاشير")).toBeTruthy();
    const saved = calls.find((call) => call.method === "PUT")!.body;
    expect(saved).toMatchObject({ name: "مهام الكاشير", tomorrow: false, definition: { tasks: [{ title: "تنظيف شامل", repeat: { kind: "week", days: [1] } }] } });
  });

  it("reorders tasks from the keyboard", async () => {
    api(() => ({ body: setup() }));
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "ابدأ من مثال جاهز" }));
    fireEvent.keyDown(screen.getByRole("button", { name: /^ترتيب تنظيف الرفوف/ }), { key: "ArrowUp" });
    const grips = screen.getAllByRole("button", { name: /^ترتيب/ });
    expect(grips[0].getAttribute("aria-label")).toContain("تنظيف الرفوف");
  });
});
