import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createPayrollClient, type PayrollCurrent, type PayrollDocument, type PayrollPerson } from "../api/payroll";
import { documentPrintHtml, documentState, isClean, payrollReport } from "../payroll/payrollRules";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { MyPayScreen, takePayslipToken } from "./MyPayScreen";
import { LegacyDialog } from "./PayrollDialogs";
import { PayrollScreen } from "./PayrollScreen";

vi.mock("../api/centralHost", async (original) => ({ ...(await original<typeof import("../api/centralHost")>()), enableFingerprint: vi.fn(async () => undefined), fingerprintSupported: vi.fn(async () => true) }));
vi.mock("../attendance/punchFingerprint", () => ({ confirmFingerprint: vi.fn(async (_session: unknown, options: { enabled: boolean; challenge: string }) => (options.enabled ? { challenge: options.challenge, credentialId: "c", clientDataJSON: "j", authenticatorData: "a", signature: "s" } : undefined)) }));

const session = { deviceId: "d", deviceToken: "t" } as unknown as DeviceSession;
const manager = { userId: "boss", permissions: ["Payroll.View", "Payroll.Approve", "Payroll.Pay"], roles: [] } as unknown as CurrentUser;
const settings = { startDate: "2027-01-01", bank: true, partialPay: true, passkey: true, employeeAccount: true, advances: true, monthBasis: "Calendar" as const, allowances: false, leaves: false, overtime: false, overtimeAfterHours: 8, overtimeFactor: 1.5, overtimeMinMinutes: 15, overtimeMaxHours: 0, overtimeTypes: ["Monthly", "Daily", "Hourly"], absenceCut: true, restDays: 1, absenceFactor: 1, lateCut: true, lateGrace: 15, lateWhole: true, lateFactor: 1, allowanceTypes: [], leaveTypes: [{ label: "إجازة سنوية", paid: true, days: 14 }], effectiveFrom: null };

function person(id: string, change: Partial<PayrollPerson> = {}): PayrollPerson {
  return {
    id, name: `موظف ${id}`, number: null, active: true, payType: "Daily", rate: 150, cycle: "Daily", problems: [], unpaid: 0, advances: 0,
    draft: { from: "2027-01-01", to: "2027-01-03", gross: 450, deductions: 0, net: 450, hours: 24, due: true, ready: true, lines: [{ kind: "Wage", label: "أجر أيام", quantity: 3, rate: 150, amount: 450, sourceId: null, open: null }] },
    ...change,
  };
}

const current = (people: PayrollPerson[]): PayrollCurrent => ({ today: "2027-01-03", through: "2027-01-03", startDate: "2027-01-01", started: true, settings, me: "boss", people, totals: { unapproved: 450, unpaid: 0, paidThisMonth: 0, unsigned: 0, objections: 0, proposed: 0, pending: 0, exceptions: 0 } });
const account = (one: PayrollPerson, payments: unknown[] = []) => ({ today: "2027-01-03", through: "2027-01-03", startDate: "2027-01-01", started: true, timeZone: "Asia/Hebron", settings, person: one, job: {}, slips: [], payments, items: [], advances: [], objections: [], allowances: [], leaves: [] });
const receipt: PayrollDocument = {
  id: "doc", hash: "a".repeat(64), intact: true, createdAt: "2027-01-03T10:00:00Z", timeZone: "Asia/Hebron", status: "Confirmed", ack: "Pending", ackAt: null, ackNote: null, ackBy: null, signature: null, payments: [], mine: true,
  content: { type: "Receipt", documentId: "doc", version: 1, company: "المحل <b>", number: 7, employeeId: "a", employeeName: "موظف a", issuedOn: "2027-01-03", issuedBy: "المدير", currency: "₪", kind: "Wage", amount: 200, method: "Cash", covers: [{ slipNumber: 1, from: "2027-01-01", to: "2027-01-03", amount: 200, remaining: 250 }], ackText: "أقر باستلام مبلغ 200.00 ₪" },
};

type Reply = (body: Record<string, unknown>) => unknown;
function serve(routes: Record<string, Reply>) {
  const sent: { path: string; body: Record<string, unknown> }[] = [];
  vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
    const path = String(url).split("?")[0].replace("/api/payroll", "");
    const body = init?.body ? JSON.parse(String(init.body)) as Record<string, unknown> : {};
    if (init?.method && init.method !== "GET") sent.push({ path, body });
    const reply = routes[path]?.(body);
    if (reply instanceof Response) return reply;
    return new Response(JSON.stringify(reply ?? {}), { status: reply ? 200 : 404 });
  }));
  return sent;
}
const waiting = () => ({ timeZone: "Asia/Hebron", items: [], objections: [], payments: [], oldPayrollErrors: [] });

beforeEach(() => { Element.prototype.scrollIntoView = vi.fn(); });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); window.history.replaceState(null, "", "/"); });

describe("«الرواتب والمستحقات»", () => {
  it("bulk approves only clean, due drafts of others, each with its own key", async () => {
    const people = [person("a"), person("b", { problems: ["دوام يوم 2/1/2027 بلا انصراف."] }), person("c", { draft: { ...person("c").draft, due: false } }), person("boss"), person("d")];
    expect(people.filter((one) => isClean(one, "boss")).map((one) => one.id)).toEqual(["a", "d"]);
    const sent = serve({ "/manage/current": () => current(people), "/manage/waiting": waiting, "/manage/approve": () => ({ slipId: "s", number: 1 }) });
    render(<PayrollScreen session={session} user={manager} onBack={() => undefined} />);
    await userEvent.click(await screen.findByLabelText(/كل الجاهزين/));
    await userEvent.click(screen.getByRole("button", { name: /اعتماد المحدد \(2\)/ }));
    await waitFor(() => expect(sent.length).toBe(2));
    expect(sent.map((entry) => [entry.body.employeeId, entry.body.net])).toEqual([["a", 450], ["d", 450]]);
    expect(new Set(sent.map((entry) => entry.body.key)).size).toBe(2);
  });

  it("keeps the payment key when the answer is lost, and changes it with the amount", async () => {
    let turn = 0;
    const sent = serve({
      "/manage/current": () => current([person("a", { unpaid: 450 })]), "/manage/waiting": waiting,
      "/manage/pay": () => { turn += 1; return new Response("", { status: 502 }); },
    });
    render(<PayrollScreen session={session} user={manager} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "دفع" }));
    const dialog = screen.getByRole("dialog");
    const pay = () => userEvent.click(within(dialog).getByRole("button", { name: /^دفع \d/ }));
    await pay();
    await within(dialog).findByRole("alert");
    await pay();
    await waitFor(() => expect(turn).toBe(2));
    const amount = within(dialog).getByLabelText(/المبلغ المدفوع الآن/);
    await userEvent.clear(amount);
    await userEvent.type(amount, "100");
    expect(within(dialog).getByText("يبقى له 350.00 ₪")).toBeTruthy();
    await pay();
    await waitFor(() => expect(turn).toBe(3));
    expect(sent[0].body).toMatchObject({ employeeId: "a", amount: 450, method: "Cash", kind: "Wage" });
    expect(sent[1].body.key).toBe(sent[0].body.key);
    expect(sent[2].body.key).not.toBe(sent[0].body.key);
  });

  it("approves then pays as two steps", async () => {
    let approved = false;
    const sent = serve({
      "/manage/current": () => current([person("a", approved ? { unpaid: 450, draft: { ...person("a").draft, ready: false, lines: [], net: 0 } } : {})]), "/manage/waiting": waiting,
      "/manage/approve": () => { approved = true; return { slipId: "s", number: 9 }; }, "/manage/employees/a": () => account(person("a", { unpaid: 450 })),
    });
    render(<PayrollScreen session={session} user={manager} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "مراجعة واعتماد" }));
    await userEvent.click(screen.getByRole("button", { name: "اعتماد ودفع" }));
    expect(await screen.findByRole("dialog", { name: "دفع مستحقات موظف a" })).toBeTruthy();
    expect(sent.map((entry) => entry.path)).toEqual(["/manage/approve"]);
  });

  it("accepts the excuse of one absent day and shows the new net before approving", async () => {
    const line = (kind: string, label: string, amount: number, date: string | null) => ({ kind, label, quantity: 1, rate: Math.abs(amount), amount, sourceId: null, open: null, date });
    const wage = line("Wage", "راتب", 3000, null);
    const one = person("a", { draft: { ...person("a").draft, gross: 3000, deductions: 100, net: 2900, lines: [wage, line("AbsentDay", "غياب يوم 6/1/2027", -100, "2027-01-06")] } });
    const sent = serve({
      "/manage/current": () => current([one]), "/manage/waiting": waiting, "/manage/excuses": () => ({ message: "" }),
      "/manage/preview": () => account({ ...one, draft: { ...one.draft, deductions: 0, net: 3000, lines: [wage] } }), "/manage/approve": () => ({ slipId: "s", number: 1 }),
    });
    render(<PayrollScreen session={session} user={manager} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "مراجعة واعتماد" }));
    await userEvent.click(screen.getByRole("button", { name: "قبول العذر" }));
    await waitFor(() => expect(screen.queryByText(/غياب يوم/)).toBeNull());
    await userEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: "اعتماد" }));
    await waitFor(() => expect(sent.at(-1)).toMatchObject({ path: "/manage/approve", body: { net: 3000 } }));
    expect(sent[0]).toMatchObject({ path: "/manage/excuses", body: { employeeId: "a", date: "2027-01-06", remove: false } });
  });

  it("shows the details of a rule only when it is on, and saves them", async () => {
    const sent = serve({ "/manage/current": () => current([person("a")]), "/manage/waiting": waiting, "/manage/settings": () => ({ settings, scheduled: false, dayOff: false }) });
    render(<PayrollScreen session={session} user={{ ...manager, permissions: ["System.Administer"] } as CurrentUser} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "الإعدادات" }));
    expect(await screen.findByText(/لا يوجد وقت بداية للدوام/)).toBeTruthy();
    expect(screen.queryByLabelText("اسم الإجازة")).toBeNull();
    expect(screen.queryByRole("button", { name: "حفظ" })).toBeNull();
    await userEvent.click(screen.getByRole("checkbox", { name: /تفعيل الإجازات/ }));
    const days = screen.getByLabelText("أيام السنة");
    await userEvent.clear(days);
    await userEvent.type(days, "21");
    await userEvent.click(screen.getByRole("checkbox", { name: /احتساب العمل الإضافي/ }));
    await userEvent.click(screen.getByRole("checkbox", { name: "راتب شهري" }));
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(sent[0]?.body).toMatchObject({ leaves: true, overtime: true, overtimeTypes: ["Daily", "Hourly"], absenceCut: true, leaveTypes: [{ label: "إجازة سنوية", paid: true, days: 21 }] }));
  });

  it("closes the old-system window with its × button", async () => {
    serve({ "/manage/employees/a/legacy": () => ({ rows: [{ id: "1", kind: "Advance", label: "سلفة", date: "2026-07-28", amount: 120 }] }) });
    const close = vi.fn();
    render(<LegacyDialog client={createPayrollClient(session)} employee={{ id: "a", name: "موظف a" }} onClose={close} />);
    await screen.findByText(/السلف والأقساط/);
    await userEvent.click(screen.getByRole("button", { name: "إغلاق" }));
    expect(close).toHaveBeenCalledTimes(1);
  });

  it("shows no approve or pay button to whoever only views", async () => {
    serve({ "/manage/current": () => current([person("a", { unpaid: 10 })]), "/manage/waiting": waiting });
    render(<PayrollScreen session={session} user={{ ...manager, permissions: ["Payroll.View"] } as CurrentUser} onBack={() => undefined} />);
    await screen.findByRole("button", { name: "التفاصيل" });
    expect(screen.queryByRole("button", { name: "دفع" })).toBeNull();
    expect(screen.queryByLabelText(/كل الجاهزين/)).toBeNull();
  });
});

describe("«مستحقاتي»", () => {
  const paid = { id: "p", number: 7, employeeId: "a", employeeName: "موظف a", kind: "Wage", method: "Cash", amount: 200, status: "Confirmed", at: "2027-01-03T10:00:00Z", by: "المدير", documentId: "doc", ack: "Pending" };

  it("enabling the fingerprint is not a signature: a second one signs this receipt", async () => {
    let enabled = false;
    const sent = serve({
      "/mine": () => account(person("a"), [paid]), "/mine/documents/doc": () => receipt,
      "/mine/documents/doc/challenge": () => { const reply = { available: true, enabled, challenge: enabled ? "second" : undefined }; enabled = true; return reply; },
      "/mine/documents/doc/sign": () => ({ ...receipt, ack: "Signed", ackAt: "2027-01-03T10:05:00Z" }),
    });
    render(<MyPayScreen session={session} client={createPayrollClient(session)} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: /وقّع استلام 200\.00/ }));
    await userEvent.click(await screen.findByRole("button", { name: "تأكيد الاستلام والتوقيع باستخدام Passkey" }));
    expect(await screen.findByText(/موثق إلكترونياً ببصمة الموظف/)).toBeTruthy();
    expect(sent.at(-1)).toMatchObject({ path: "/mine/documents/doc/sign", body: { challenge: "second" } });
    expect(screen.queryByRole("button", { name: /Passkey/ })).toBeNull();
  });

  it("says so when this device cannot sign", async () => {
    const sent = serve({ "/mine": () => account(person("a"), [paid]), "/mine/documents/doc": () => receipt, "/mine/documents/doc/challenge": () => ({ available: false, enabled: false }) });
    render(<MyPayScreen session={session} client={createPayrollClient(session)} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: /وقّع استلام/ }));
    await userEvent.click(await screen.findByRole("button", { name: /Passkey/ }));
    expect((await screen.findByRole("alert")).textContent).toContain("غير متاح على هذا الجهاز");
    expect(sent.some((entry) => entry.path.endsWith("/sign"))).toBe(false);
  });

  it("takes the scanned token once and removes it from the address", () => {
    window.history.replaceState(null, "", "/?payslip=abc&staff=1");
    expect(takePayslipToken()).toBe("abc");
    expect(window.location.search).toBe("?staff=1");
    expect(takePayslipToken()).toBeNull();
  });
});

describe("المستند والتقارير", () => {
  it("prints escaped text and never calls paper an electronic signature", () => {
    const html = documentPrintHtml(receipt);
    expect(html).toContain("المحل &lt;b&gt;");
    expect(html).toContain("200.00 ₪");
    expect(documentState({ ...receipt, ack: "Paper", ackNote: "في الملف", ackBy: "المدير" })).toContain("لا بالبصمة");
  });

  it("lists only unpaid approved wages in the bank sheet", () => {
    const report = payrollReport(current([person("a", { unpaid: 300 }), person("b")]), [{ employeeId: "a", startDate: null, fixedDate: null, endDate: null, jobTitle: null, bankName: "بنك", bankAccount: "77" }]);
    expect(report.rows).toEqual([["", "موظف a", "بنك", "77", "300"]]);
  });
});
