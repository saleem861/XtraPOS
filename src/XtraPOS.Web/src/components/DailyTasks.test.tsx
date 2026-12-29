import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { createDailyTasksClient, type DailyTask, type MyTasks, type TaskRates, type TaskReport, type TaskSetup } from "../api/dailyTasks";
import { createTaskOutbox, memoryStores, type TaskStores } from "../dailyTasks/taskOutbox";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { LeadAlertBar, TaskReminderBar } from "./DailyTaskAlerts";
import { DailyTasksFollowScreen } from "./DailyTasksFollowScreen";
import { DailyTasksReportScreen, StaffTaskRates } from "./DailyTasksReportScreen";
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
  excluded: [], covered: [], settings: { enabled: false, title: "مهامي اليومية", keepDays: 90, remindMinutes: 30, againMinutes: 60, escalateMinutes: 30, substitutes: {} }, today: "2026-12-26", timeZone: "Asia/Hebron", attendance: true, eveningStart: "16:00", templates: [], branches: [{ id: "b1", name: "الفرع الاول" }],
  employees: [{ id: "e1", name: "سامي" }], roles: [{ id: "Cashier", name: "كاشير" }], groups: [], warnings: [], saved: null, ...patch,
});

const Mine = ({ stores = memoryStores() }: { stores?: TaskStores }) => {
  const [client] = useState(() => createDailyTasksClient(session));
  const [outbox] = useState(() => createTaskOutbox(client, "e1", stores));
  return <MyTasksScreen client={client} outbox={outbox} owner="e1" initial={null} onBack={() => undefined} />;
};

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
  localStorage.clear();
  vi.unstubAllGlobals();
});

describe("my daily tasks", () => {
  it("keeps a finished task on the device when the reply is lost, and resends it with the same key", async () => {
    let lost = true;
    let now = mine([task({})]);
    const calls = api((call) => {
      if (call.method === "GET") return { body: now };
      if (lost) { lost = false; return new TypeError("network"); }
      now = mine([task({ status: "Done", canUndo: true, doneBy: "سامي", finishedAt: "2026-12-26T08:00:00Z", version: 4 })]);
      return { body: now };
    });
    render(<Mine />);
    await userEvent.click(await screen.findByRole("button", { name: "تم التنفيذ: تنظيف الرصيف" }));
    // لا يُعد منجزاً قبل أن يصل.
    expect(await screen.findByText("بانتظار المزامنة")).toBeTruthy();
    expect(screen.getByRole("button", { name: "إلغاء إرسال تنظيف الرصيف" })).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "إرسال الآن" }));
    expect(await screen.findByRole("button", { name: "تراجع: تنظيف الرصيف" })).toBeTruthy();
    const posts = calls.filter((call) => call.method === "POST");
    expect(posts).toHaveLength(2);
    expect(posts[0].body.key).toBe(posts[1].body.key);
    expect(posts[1].body).toMatchObject({ action: "done", version: 3 });
  });

  it("wants the reason of a mismatch before finishing", async () => {
    const calls = api((call) => (call.method === "GET" ? { body: mine([glass]) } : { body: mine([{ ...glass, status: "Done" }]) }));
    render(<Mine />);
    await userEvent.click(await screen.findByRole("button", { name: "تم التنفيذ: تفقد الزجاج" }));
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
    render(<Mine />);
    await userEvent.click(await screen.findByRole("button", { name: "تم التنفيذ: تفقد الزجاج" }));
    await userEvent.click(screen.getByRole("button", { name: "مطابق" }));
    await userEvent.click(screen.getByRole("button", { name: "إغلاق" }));
    expect(await screen.findByText("قيد التنفيذ")).toBeTruthy();
    expect(calls.at(-1)!.body).toMatchObject({ action: "draft", values: { g: { text: "ok" } } });
  });
});

describe("photo proof", () => {
  const photo = { key: "p", kind: "photo" as const, label: "صورة الرف", required: true, min: 1, max: 2 };
  it("keeps the camera button and adds the gallery beside it when the gallery is allowed", async () => {
    api(() => ({ body: mine([task({ title: "الرف", fields: [{ ...photo, gallery: true }] }), task({ id: "t8", title: "الباب", fields: [photo] })]) }));
    render(<Mine />);
    await userEvent.click(await screen.findByRole("button", { name: "تم التنفيذ: الرف" }));
    let dialog = screen.getByRole("dialog");
    expect(within(dialog).getByRole("button", { name: "التقاط صورة" })).toBeTruthy();
    expect(within(dialog).getByRole("button", { name: "من المعرض" })).toBeTruthy();
    // المعرض بلا capture، فيفتح صور الجهاز لا الكاميرا.
    expect(within(dialog).getByLabelText("صورة الرف من المعرض").hasAttribute("capture")).toBe(false);
    await userEvent.click(within(dialog).getByRole("button", { name: "إغلاق" }));
    await userEvent.click(await screen.findByRole("button", { name: "تم التنفيذ: الباب" }));
    dialog = screen.getByRole("dialog");
    expect(within(dialog).getByRole("button", { name: "التقاط صورة" })).toBeTruthy();
    expect(within(dialog).queryByRole("button", { name: "من المعرض" })).toBeNull();
  });

  it("asks for the photo, and shows it only on a problem when set so", async () => {
    const calls = api((call) => (call.method === "GET" ? { body: mine([task({ title: "الرف", fields: [glass.fields[0], { ...photo, onlyIssue: true }] })]) } : { body: mine([]) }));
    render(<Mine />);
    await userEvent.click(await screen.findByRole("button", { name: "تم التنفيذ: الرف" }));
    const dialog = screen.getByRole("dialog");
    expect(within(dialog).queryByText(/صورة الرف/)).toBeNull();
    await userEvent.click(within(dialog).getByRole("button", { name: "غير مطابق" }));
    expect(within(dialog).getByText(/صورة الرف/)).toBeTruthy();
    await userEvent.type(within(dialog).getByLabelText("سبب الزجاج نظيف"), "مكسور");
    await userEvent.click(within(dialog).getByRole("button", { name: "تم التنفيذ" }));
    expect(within(dialog).getByRole("alert").textContent).toContain("صورة الرف");
    expect(calls.filter((call) => call.method === "POST")).toHaveLength(0);
  });

  it("shows a returned task with the correction note", async () => {
    api(() => ({ body: mine([task({ title: "أولى" }), task({ id: "t3", title: "الرف", status: "Draft", review: "Returned", reviewNote: "الصورة غير واضحة", reviewedBy: "طارق" })]) }));
    render(<Mine />);
    expect(await screen.findByText("طارق: الصورة غير واضحة")).toBeTruthy();
    expect(screen.getByText("مطلوبة للتصحيح")).toBeTruthy();
  });

  it("turns «تم» into a green check, strikes the task in its place, and fills the bar, with no message", async () => {
    let now = mine([task({}), task({ id: "t9", title: "ترتيب الرف" })]);
    api((call) => {
      if (call.method === "GET") return { body: now };
      now = call.body.action === "undo" ? mine([task({ version: 5 }), task({ id: "t9", title: "ترتيب الرف" })])
        : mine([task({ status: "Done", canUndo: true, doneBy: "سامي", finishedAt: "2026-12-26T08:00:00Z", version: 4 }), task({ id: "t9", title: "ترتيب الرف" })]);
      return { body: now };
    });
    render(<Mine />);
    const bar = await screen.findByRole("progressbar");
    expect(bar.getAttribute("aria-valuenow")).toBe("0");
    expect(screen.getAllByRole("button", { name: /^تم التنفيذ:/ }).map((button) => button.textContent)).toEqual(["تم", "تم"]);
    await userEvent.click(screen.getByRole("button", { name: "تم التنفيذ: تنظيف الرصيف" }));
    const mark = await screen.findByRole("img", { name: "منجزة" });
    expect(mark.className).toContain("is-fresh");
    const rows = screen.getAllByRole("listitem");
    expect(rows[0].textContent).toContain("تنظيف الرصيف");
    expect(rows[0].className).toContain("is-struck");
    expect(screen.getByText("1 من 2")).toBeTruthy();
    expect(screen.queryByText("تم التنفيذ")).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "تراجع: تنظيف الرصيف" }));
    await waitFor(() => expect(screen.queryByRole("img", { name: "منجزة" })).toBeNull());
    expect(screen.getByText("0 من 2")).toBeTruthy();
  });

  it("opens the form from «تم» when the task needs an answer, and cheers when the day is finished", async () => {
    api(() => ({ body: mine([glass, task({ status: "Done" })]) }));
    render(<Mine />);
    const button = await screen.findByRole("button", { name: "تم التنفيذ: تفقد الزجاج" });
    expect(button.textContent).toBe("تم");
    expect(screen.queryByText("خلصت كل مهام اليوم")).toBeNull();
    await userEvent.click(button);
    expect(await screen.findByRole("dialog")).toBeTruthy();
    cleanup();
    api(() => ({ body: mine([task({ status: "Done" })]) }));
    render(<Mine />);
    expect(await screen.findByText("خلصت كل مهام اليوم")).toBeTruthy();
  });

  it("lists the tasks in the order the manager set, whatever their time, priority or state", async () => {
    api(() => ({ body: mine([
      task({ id: "a", title: "الأولى", status: "Done" }), task({ id: "b", title: "الثانية", dueAt: "2026-12-26T18:00:00Z", priority: 3 }),
      task({ id: "c", title: "الثالثة", dueAt: "2026-12-26T09:00:00Z", priority: 1, late: true }), task({ id: "d", title: "الرابعة", status: "Draft", review: "Returned" }),
    ]) }));
    render(<Mine />);
    await screen.findByText("الأولى");
    expect(screen.getAllByRole("listitem").map((row) => ["الأولى", "الثانية", "الثالثة", "الرابعة"].find((title) => row.textContent?.includes(title)))).toEqual(["الأولى", "الثانية", "الثالثة", "الرابعة"]);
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

  it.each([["Supervisor", true], ["Manager", true], ["Cashier", false]])("keeps the follow-up card for an excluded %s: %s", async (role, shown) => {
    const calls = api((call) => {
      if (call.path.endsWith("/alerts")) return { body: { enabled: true, again: 0, waiting: 0, late: [], absent: [] } };
      return call.path.startsWith("/api/daily-tasks") ? { body: { enabled: false, running: true } } : undefined;
    });
    home(role);
    if (shown) expect(await screen.findByRole("button", { name: /متابعة المهمات/ })).toBeTruthy();
    else {
      await waitFor(() => expect(calls.some((call) => call.path.startsWith("/api/daily-tasks"))).toBe(true));
      expect(screen.queryByRole("button", { name: /متابعة المهمات/ })).toBeNull();
    }
    expect(screen.queryByText("مهامي اليومية")).toBeNull();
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

describe("decisions", () => {
  const day = (tasks: DailyTask[]) => ({ ...mine(tasks), canDecideOwn: true, branches: [{ id: "b1", name: "الفرع الاول" }], staff: [{ id: "e1", name: "سامي" }, { id: "e2", name: "ليلى" }], absent: [] });
  it("does not count a waiting task as done until it is approved", async () => {
    const calls = api((call) => ({ body: day([task({ status: "Done", review: call.method === "GET" ? "Waiting" : "Approved" })]) }));
    render(<DailyTasksFollowScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: /بانتظار الاعتماد\s*1/ }));
    expect(screen.getByText("0%")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "اعتماد" }));
    expect(await screen.findByText("100%")).toBeTruthy();
    expect(calls.at(-1)).toMatchObject({ path: "/api/daily-tasks/manage/items/t1", body: { action: "approve", version: 3 } });
  });

  it("moves a task to another employee with a reason, and leaves an exempt one out of the figures", async () => {
    const calls = api((call) => ({ body: day(call.method === "GET" ? [task({})] : [task({ status: "Exempt" })]) }));
    render(<DailyTasksFollowScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: /المستحقة\s*1/ }));
    if (!screen.queryByRole("button", { name: "إجراء تنظيف الرصيف" })) await userEvent.click(screen.getByText("سامي"));
    await userEvent.click(screen.getByRole("button", { name: "إجراء تنظيف الرصيف" }));
    await userEvent.click(screen.getByRole("button", { name: "نقل لموظف آخر" }));
    const dialog = screen.getByRole("dialog");
    await userEvent.selectOptions(within(dialog).getByLabelText("إلى"), "e2");
    await userEvent.type(within(dialog).getByLabelText("سبب النقل"), "مريض");
    await userEvent.click(within(dialog).getByRole("button", { name: "نقل لموظف آخر" }));
    expect(await screen.findByRole("button", { name: /المستحقة\s*0/ })).toBeTruthy();
    expect(calls.at(-1)!.body).toMatchObject({ action: "reassign", employeeId: "e2", note: "مريض" });
  });
});

describe("alerts, absence and the shift summary", () => {
  const day = (tasks: DailyTask[], patch: Record<string, unknown> = {}) => ({ ...mine(tasks), canDecideOwn: true, branches: [{ id: "b1", name: "الفرع الاول" }], staff: [{ id: "e1", name: "سامي" }, { id: "e2", name: "ليلى" }], absent: [], left: [], attendance: true, ended: false, shifts: [], ...patch });

  it("reminds the employee of what is due soon, once until it changes", async () => {
    const soon = task({ title: "عد الصندوق", dueKind: "times", dueAt: "2026-12-26T08:20:00Z" });
    const view = render(<TaskReminderBar mine={mine([soon, task({ id: "t5", title: "بعيدة", dueAt: "2026-12-26T12:00:00Z" })], { remind: 30, again: 0 })} owner="e1" onOpen={() => undefined} />);
    expect(screen.getByRole("status").textContent).toContain("اقترب موعد مهمة: «عد الصندوق»");
    await userEvent.click(screen.getByRole("button", { name: "حسناً" }));
    expect(screen.queryByRole("status")).toBeNull();
    view.rerender(<TaskReminderBar mine={mine([{ ...soon, late: true }], { remind: 30, again: 0, now: "2026-12-26T08:21:00Z" })} owner="e1" onOpen={() => undefined} />);
    expect(screen.queryByRole("status")).toBeNull();
    view.rerender(<TaskReminderBar mine={mine([{ ...soon, late: true }, task({ id: "t6", title: "ثانية", late: true })], { remind: 30, again: 0 })} owner="e1" onOpen={() => undefined} />);
    expect(screen.getByRole("status").textContent).toContain("فات موعد مهمتين");
  });

  it("tells the lead what waits for him and opens the follow-up", async () => {
    const open = vi.fn();
    render(<LeadAlertBar alerts={{ enabled: true, again: 60, waiting: 3, late: [{ id: "t1", title: "تنظيف", name: "سامي" }], absent: ["ليلى"] }} owner="m1" onOpen={open} />);
    const text = screen.getByRole("status").textContent;
    expect(text).toContain("بانتظار اعتمادك: 3 مهام");
    expect(text).toContain("«تنظيف» عند سامي");
    expect(text).toContain("ليلى");
    await userEvent.click(screen.getByRole("button", { name: "فتح المتابعة" }));
    expect(open).toHaveBeenCalled();
  });

  it("moves all the tasks of an absent employee with one decision", async () => {
    const calls = api((call) => ({ body: day(call.method === "GET" ? [task({ employeeId: "e2", employeeName: "ليلى" })] : [task({ insteadOf: "ليلى" })], { absent: call.method === "GET" ? ["e2"] : [] }) }));
    render(<DailyTasksFollowScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByText("ليلى", { selector: "strong" }));
    await userEvent.click(screen.getByRole("button", { name: "نقل مهامه لموظف آخر" }));
    const dialog = screen.getByRole("dialog");
    await userEvent.selectOptions(within(dialog).getByLabelText("إلى"), "e1");
    await userEvent.click(within(dialog).getByRole("button", { name: "نقل المهام" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
    expect(calls.at(-1)).toMatchObject({ path: "/api/daily-tasks/manage/absent", body: { fromId: "e2", toId: "e1" } });
  });

  it("shows the shift summary only after the employee left, and approves it", async () => {
    let left: unknown[] = [];
    const calls = api((call) => ({ body: day([task({ status: "Done" }), task({ id: "t7", title: "ترتيب" })], { left, shifts: call.method === "GET" ? [] : [{ id: "e1", state: "Approved", note: null, by: "طارق", at: "2026-12-26T14:00:00Z", version: 1, changed: false }] }) }));
    const view = render(<DailyTasksFollowScreen session={session} onBack={() => undefined} />);
    await screen.findByText("سامي", { selector: "strong" });
    expect(screen.queryByText(/ملخص الوردية/)).toBeNull();
    left = [{ id: "e1", at: "2026-12-26T14:00:00Z" }];
    view.unmount();
    render(<DailyTasksFollowScreen session={session} onBack={() => undefined} />);
    expect((await screen.findByText(/ملخص الوردية/)).parentElement!.textContent).toContain("أنجز 1 من 2 · لم تُنفذ 1");
    await userEvent.click(screen.getByRole("button", { name: "اعتماد الملخص" }));
    expect(await screen.findByText("اعتمده طارق")).toBeTruthy();
    expect(calls.at(-1)!.body).toMatchObject({ employeeId: "e1", day: "2026-12-26", action: "approve", version: 0 });
    expect(screen.queryByRole("button", { name: "اعتماد الملخص" })).toBeNull();
  });

  it("shows the employee the correction asked for his shift and sends his answer", async () => {
    const calls = api((call) => ({ body: mine([task({})], call.method === "GET" ? { shift: { day: "2026-12-25", note: "أكمل الترتيب", by: "طارق" } } : {}) }));
    render(<Mine />);
    expect((await screen.findByText(/طلب تصحيح وردية/)).textContent).toContain("أكمل الترتيب");
    await userEvent.click(screen.getByRole("button", { name: "أنهيت التصحيح" }));
    await waitFor(() => expect(screen.queryByText(/طلب تصحيح وردية/)).toBeNull());
    expect(calls.at(-1)).toMatchObject({ path: "/api/daily-tasks/shift", body: { day: "2026-12-25" } });
  });

  it("saves reminder times and who covers a leave", async () => {
    const calls = api((call) => ({ body: setup(call.method === "PUT" ? { settings: { ...setup().settings, ...call.body } } : {}) }));
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "الإعدادات العامة" }));
    const remind = await screen.findByLabelText("تذكير الموظف قبل الموعد");
    expect(screen.queryByRole("button", { name: "حفظ الإعدادات" })).toBeNull();
    await userEvent.clear(remind);
    await userEvent.type(remind, "15");
    await userEvent.click(screen.getByText("من ينوب في الإجازة"));
    await userEvent.selectOptions(screen.getByLabelText("إضافة موظف له بديل"), "e1");
    await userEvent.click(screen.getByRole("button", { name: "حفظ الإعدادات" }));
    await waitFor(() => expect(calls.at(-1)!.method).toBe("PUT"));
    // بديل لم يُختر لا يُرسل.
    expect(calls.at(-1)!.body).toMatchObject({ remindMinutes: 15, enabled: false, substitutes: {} });
  });
});

describe("reports and links", () => {
  const rates = (patch: Partial<TaskRates>): TaskRates => ({ due: 10, done: 8, onTime: 7, late: 2, missed: 2, waiting: 0, returned: 0, unable: 1, exempt: 1, issues: 0, delivered: 8, reviewed: 0, completion: 80, commitment: 70, quality: null, coverage: 0, ...patch });
  const report = (patch: Partial<TaskReport> = {}): TaskReport => ({
    enabled: true, from: "2026-12-20", to: "2026-12-26", today: "2026-12-26", timeZone: "Asia/Hebron", maxDays: 92, attendance: true, branches: [{ id: "b1", name: "الفرع الاول" }], staff: [{ id: "e1", name: "سامي" }], templates: [{ id: "m1", name: "يومي" }],
    totals: rates({}), away: 3, people: [{ key: "e1", name: "سامي", branch: "الفرع الاول", rates: rates({}) }], tasks: [{ key: "تنظيف الرصيف", name: "تنظيف الرصيف", branch: null, rates: rates({ due: 4, completion: null }) }],
    days: [{ key: "2026-12-26", name: "2026-12-26", branch: null, rates: rates({}) }], rows: null, ...patch,
  });

  it("shows the three rates apart, says not applicable instead of zero, and filters by employee", async () => {
    const calls = api(() => ({ body: report() }));
    render(<DailyTasksReportScreen session={session} onBack={() => undefined} />);
    const cards = within(await screen.findByRole("group", { name: "المؤشرات" }));
    expect(cards.getByText("80%")).toBeTruthy();
    expect(cards.getByText("7 من 10 أُنجزت في موعدها")).toBeTruthy();
    expect(cards.getByText("لا ينطبق")).toBeTruthy();
    expect(screen.getByText(/المعفاة خارج الحساب: 1\..*من لم يسجل حضوره خارج الحساب: 3/)).toBeTruthy();
    expect(within(screen.getByRole("table")).getByText("سامي", { selector: "strong" })).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "حسب المهمة" }));
    expect(within(screen.getByRole("table")).getByText("تنظيف الرصيف")).toBeTruthy();
    await userEvent.selectOptions(screen.getByLabelText("الموظف"), "e1");
    await waitFor(() => expect(calls.at(-1)!.path).toContain("employee=e1"));
  });

  it("exports one line per task, and writes a formula as text", async () => {
    const { reportCsv } = await import("../dailyTasks/taskRules");
    const row = { day: "2026-12-26", branch: "الفرع الاول", employee: "سامي", title: "=1+1", template: "يومي", priority: 1, weight: 1, status: "Done" as const, review: "Approved" as const, late: true, issue: false, away: false,
      dueAt: null, finishedAt: "2026-12-26T08:00:00Z", doneBy: "سامي", reason: null, reviewedBy: "المدير", reviewNote: "جيد، شكراً" };
    const lines = reportCsv([row, { ...row, title: "جرد", employee: null, status: "Pending", review: null, away: true }], "Asia/Hebron").split("\r\n");
    expect(lines).toHaveLength(3);
    expect(lines[0].startsWith("\uFEFFالتاريخ,الفرع,الموظف")).toBe(true);
    expect(lines[1]).toContain("سامي,'=1+1,يومي,عالية,1,معتمدة,نعم,,نعم");
    expect(lines[1]).toContain('"جيد، شكراً"'.replace(/"/g, "") );
    expect(lines[2]).toContain("مهام جماعية,جرد,يومي,عالية,1,لم يداوم,نعم,,لا");
    const calls = api((call) => ({ body: report({ rows: call.path.includes("detail=true") ? [row] : null }) }));
    vi.stubGlobal("URL", Object.assign(URL, { createObjectURL: vi.fn(() => "blob:x"), revokeObjectURL: vi.fn() }));
    render(<DailyTasksReportScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "تصدير إلى Excel" }));
    await waitFor(() => expect(calls.some((call) => call.path.includes("detail=true"))).toBe(true));
  });

  it("opens the report from the follow-up screen", async () => {
    api((call) => ({ body: call.path.includes("/report") ? report() : { enabled: true, now: "2026-12-26T08:00:00Z", today: "2026-12-26", day: "2026-12-26", timeZone: "Asia/Hebron", canDecideOwn: true, branches: [], staff: [], absent: [], left: [], attendance: true, ended: false, substitutes: {}, shifts: [], tasks: [task({})] } }));
    render(<DailyTasksFollowScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "تقارير المهمات" }));
    expect(await screen.findByRole("group", { name: "المؤشرات" })).toBeTruthy();
  });

  it("opens the stocktake from a task linked to it", async () => {
    api(() => ({ body: mine([task({ title: "جرد النواقص", link: "inventory" })]) }));
    const open = vi.fn();
    const Linked = () => {
      const [client] = useState(() => createDailyTasksClient(session));
      const [outbox] = useState(() => createTaskOutbox(client, "e1", memoryStores()));
      return <MyTasksScreen client={client} outbox={outbox} owner="e1" initial={null} onBack={() => undefined} onInventory={open} />;
    };
    render(<Linked />);
    await userEvent.click(await screen.findByText("جرد النواقص"));
    await userEvent.click(await screen.findByRole("button", { name: "فتح الجرد" }));
    expect(open).toHaveBeenCalledOnce();
  });

  it("shows the month's task rates on the audit card for information only, and nothing when there are no tasks", async () => {
    const calls = api(() => ({ body: report() }));
    const view = render(<StaffTaskRates session={session} employeeId="e1" month="2026-12" />);
    expect(await screen.findByText(/للعلم فقط، ولا تدخل في العلامة/)).toBeTruthy();
    expect(calls[0].path).toContain("from=2026-12-01&to=2026-12-31&employee=e1");
    view.unmount();
    api(() => ({ body: report({ totals: rates({ due: 0 }) }) }));
    const empty = render(<StaffTaskRates session={session} employeeId="e1" month="2026-12" />);
    await waitFor(() => expect(vi.mocked(fetch)).toHaveBeenCalled());
    expect(empty.container.textContent).toBe("");
  });
});

describe("templates", () => {
  it("opens on three cards, and each card opens its own part", async () => {
    const template = (id: string, name: string, state: string) => ({ id, name, state, version: 1, effectiveFrom: "2026-12-26", definition: { audience: { mode: "Each", branches: [], employees: [], roles: [], groups: [], shift: "all" }, sections: [], tasks: [] }, updatedAt: "2026-12-26T08:00:00Z", updatedBy: "سليم" });
    api(() => ({ body: setup({ templates: [template("m1", "مهام الصباح", "Active"), template("m2", "مهام المساء", "Stopped")] as TaskSetup["templates"] }) }));
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    const cards = await screen.findAllByRole("button", { name: /^(الإعدادات العامة|النماذج الحالية|نموذج جديد)$/ });
    expect(cards.map((card) => card.getAttribute("aria-label"))).toEqual(["الإعدادات العامة", "النماذج الحالية", "نموذج جديد"]);
    expect(cards[1].textContent).toContain("2 نموذج، الفعّال منها 1");
    expect(screen.queryByText("مهام الصباح")).toBeNull();

    await userEvent.click(cards[1]);
    expect(screen.getByRole("heading", { name: "النماذج الحالية" })).toBeTruthy();
    expect(screen.getByText("مهام الصباح").closest("strong")!.textContent).toContain("فعّال");
    expect(screen.getByText("مهام المساء").closest("strong")!.textContent).toContain("غير فعّال");
    await userEvent.click(screen.getByRole("button", { name: /رجوع/ }));

    await userEvent.click(screen.getByRole("button", { name: "نموذج جديد" }));
    expect(screen.getByRole("button", { name: "نموذج جديد فارغ" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "ابدأ من مثال جاهز" })).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: /رجوع/ }));
    expect(screen.getByRole("button", { name: "الإعدادات العامة" })).toBeTruthy();
  });

  it("turns the whole log on and off from the radio at the top", async () => {
    const calls = api((call) => ({ body: setup(call.method === "PUT" ? { settings: { ...setup().settings, ...call.body } } : {}) }));
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    const on = await screen.findByRole("radio", { name: "مفعّل" }) as HTMLInputElement;
    const off = screen.getByRole("radio", { name: "غير مفعّل" }) as HTMLInputElement;
    expect([on.checked, off.checked]).toEqual([false, true]);
    await userEvent.click(on);
    await vi.waitFor(() => expect((screen.getByRole("radio", { name: "مفعّل" }) as HTMLInputElement).checked).toBe(true));
    expect(calls.find((call) => call.method === "PUT")!.body).toMatchObject({ enabled: true });
    await userEvent.click(screen.getByRole("radio", { name: "غير مفعّل" }));
    await vi.waitFor(() => expect((screen.getByRole("radio", { name: "غير مفعّل" }) as HTMLInputElement).checked).toBe(true));
    expect(calls.filter((call) => call.method === "PUT")[1].body).toMatchObject({ enabled: false });
  });

  it("excludes an employee with one tap and brings him back", async () => {
    let excluded: string[] = [];
    const people = [{ id: "e1", name: "سامي" }, { id: "e2", name: "يزن" }];
    const calls = api((call) => {
      if (call.path.endsWith("/excluded")) excluded = call.body.excluded ? [call.body.employeeId] : [];
      return { body: setup({ employees: people, covered: ["e1"], excluded }) };
    });
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "استثناء موظفين" }));
    expect(screen.getByRole("region", { name: "المستثنون" }).textContent).toContain("لا أحد مستثنى الآن.");
    expect(screen.getByText("ليس في أي نموذج فعّال")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "استثناء سامي" }));
    const back = await within(screen.getByRole("region", { name: "المستثنون" })).findByRole("button", { name: "إلغاء استثناء سامي" });
    expect(calls.at(-1)).toMatchObject({ method: "POST", body: { employeeId: "e1", excluded: true } });
    await userEvent.click(back);
    await vi.waitFor(() => expect(within(screen.getByRole("region", { name: "باقي الموظفين" })).getByRole("button", { name: "استثناء سامي" })).toBeTruthy());
    expect(calls.at(-1)!.body).toEqual({ employeeId: "e1", excluded: false });
  });

  it("builds a template, and asks before losing it", async () => {
    const calls = api((call) => ({ body: setup(call.method === "PUT" ? { templates: [{ id: "m1", name: call.body.name, state: "Active", version: 1, effectiveFrom: "2026-12-26", definition: call.body.definition, updatedAt: "2026-12-26T08:00:00Z", updatedBy: "سليم" }] } : {}) }));
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "نموذج جديد" }));
    await userEvent.click(screen.getByRole("button", { name: "نموذج جديد فارغ" }));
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

  it("moves a task up and down with the buttons and by dragging its row", async () => {
    api(() => ({ body: setup() }));
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "نموذج جديد" }));
    await userEvent.click(screen.getByRole("button", { name: "ابدأ من مثال جاهز" }));
    const first = () => screen.getAllByRole("button", { name: /^ترتيب/ })[0].getAttribute("aria-label");
    expect((screen.getByRole("button", { name: "رفع تنظيف الأرضية والكاونتر والرصيف" }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.click(screen.getByRole("button", { name: "إنزال تنظيف الأرضية والكاونتر والرصيف" }));
    expect(first()).toContain("تنظيف الرفوف");
    await userEvent.click(screen.getByRole("button", { name: "رفع تنظيف الأرضية والكاونتر والرصيف" }));
    expect(first()).toContain("تنظيف الأرضية");

    // السحب من المقبض: يتبع المؤشر في النافذة، ولا يتبدل المكان إلا بعد تجاوز منتصف السطر الآخر.
    const target = screen.getByRole("button", { name: /^ترتيب تنظيف الرفوف/ }).closest("li")!;
    target.getBoundingClientRect = () => ({ top: 100, height: 60, bottom: 160, left: 0, right: 300, width: 300, x: 0, y: 100, toJSON: () => ({}) });
    document.elementFromPoint = () => target;
    const move = (y: number) => { const event = new Event("pointermove", { cancelable: true }); Object.assign(event, { clientX: 10, clientY: y }); window.dispatchEvent(event); };
    fireEvent.pointerDown(screen.getByRole("button", { name: /^ترتيب تنظيف الأرضية/ }), { button: 0, clientY: 50 });
    move(110);
    expect(first()).toContain("تنظيف الأرضية");
    move(140);
    await waitFor(() => expect(first()).toContain("تنظيف الرفوف"));
    window.dispatchEvent(new Event("pointerup"));
    move(10);
    await new Promise((done) => setTimeout(done, 20));
    expect(first()).toContain("تنظيف الرفوف");
  });

  it("copies a task with a mark on its button, and pastes it after a task and into another template", async () => {
    api(() => ({ body: setup() }));
    const view = render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "نموذج جديد" }));
    await userEvent.click(screen.getByRole("button", { name: "ابدأ من مثال جاهز" }));
    expect(screen.queryByRole("button", { name: /^لصق/ })).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "نسخ تفقد الزجاج" }));
    // الإشارة على الزر نفسه: يصير علامة صح لثوانٍ، بلا رسالة.
    expect(screen.getByRole("button", { name: "تم نسخ تفقد الزجاج" }).className).toContain("is-copied");
    expect(screen.queryByRole("status")).toBeNull();
    await waitFor(() => expect(screen.getByRole("button", { name: "نسخ تفقد الزجاج" })).toBeTruthy(), { timeout: 4000 });
    await userEvent.click(screen.getByRole("button", { name: "لصق بعد تنظيف الرفوف" }));
    const labels = () => screen.getAllByRole("button", { name: /^ترتيب/ }).map((grip) => grip.getAttribute("aria-label")!.replace(/^ترتيب (.*): .*$/, "$1"));
    expect(labels().slice(0, 4)).toEqual(["تنظيف الأرضية والكاونتر والرصيف", "تنظيف الرفوف", "تفقد الزجاج", "تفقد الزجاج"]);
    // نموذج آخر جديد: المنسوخة باقية على الجهاز، وتأتي بقسمها.
    view.unmount();
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "نموذج جديد" }));
    await userEvent.click(screen.getByRole("button", { name: "نموذج جديد فارغ" }));
    await userEvent.click(screen.getByRole("button", { name: "لصق «تفقد الزجاج»" }));
    expect(labels()).toEqual(["تفقد الزجاج"]);
    expect(screen.getByText(/^الفحص · كل يوم/)).toBeTruthy();
  });

  it("lists the tasks in one order with the section in the details, and sets the section on the task", async () => {
    api(() => ({ body: setup() }));
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "نموذج جديد" }));
    await userEvent.click(screen.getByRole("button", { name: "ابدأ من مثال جاهز" }));
    expect(screen.getAllByRole("list")).toHaveLength(1);
    expect(screen.queryByLabelText("اسم القسم")).toBeNull();
    expect(screen.getByText(/^التنظيف والترتيب · كل يوم · أول 60 دقيقة/)).toBeTruthy();
    // الرفع لا يغيّر قسم المهمة.
    await userEvent.click(screen.getByRole("button", { name: "رفع تفقد الزجاج" }));
    expect(within(screen.getAllByRole("listitem")[1]).getByText(/^الفحص · /)).toBeTruthy();
    await userEvent.click(screen.getByText("تفقد الزجاج"));
    const section = within(screen.getByRole("dialog")).getByLabelText("القسم (اختياري)") as HTMLInputElement;
    expect(section.value).toBe("الفحص");
    await userEvent.clear(section);
    await userEvent.type(section, "الواجهة");
    await userEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: /حفظ|تم/ }));
    expect(within(screen.getAllByRole("listitem")[1]).getByText(/^الواجهة · /)).toBeTruthy();
  });

  it("reorders tasks from the keyboard", async () => {
    api(() => ({ body: setup() }));
    render(<DailyTasksSetupScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "نموذج جديد" }));
    await userEvent.click(screen.getByRole("button", { name: "ابدأ من مثال جاهز" }));
    fireEvent.keyDown(screen.getByRole("button", { name: /^ترتيب تنظيف الرفوف/ }), { key: "ArrowUp" });
    const grips = screen.getAllByRole("button", { name: /^ترتيب/ });
    expect(grips[0].getAttribute("aria-label")).toContain("تنظيف الرفوف");
  });
});
