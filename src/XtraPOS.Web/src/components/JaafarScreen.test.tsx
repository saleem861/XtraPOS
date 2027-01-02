import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { JaafarScreen } from "./JaafarScreen";
import { monthLater } from "./JaafarStaffSettings";

const session = { deviceId: "device", deviceToken: "token", branchName: "الفرع" } as DeviceSession;
const spending = { capUsd: 100, spentUsd: 12.5, level: "ok" };
const status = { configured: true, keyHint: "…abcd", spending, running: null, canCommand: true, fullData: true };
const question = { id: 1, author: "user", body: "كم بعنا اليوم؟", createdAt: "2026-12-27T10:00:00Z" };
const answer = { id: 2, author: "jaafar", body: "بعنا 1500 شيكل.", createdAt: "2026-12-27T10:00:05Z" };

const command = {
  id: "k1", conversationId: "c1", messageId: 2, title: "تصحيح كمية معسل في الأول", rows: [{ label: "الكمية", before: "10", after: "12" }],
  note: null, needsProof: false, status: "Pending", canUndo: false, result: null, createdAt: answer.createdAt,
};

type Reply = { status?: number; body?: unknown };
let replies: Record<string, Reply | Reply[]>;
let fetchMock: ReturnType<typeof vi.fn>;

/** قائمة ردود لنفس المسار تُستهلك بالترتيب، ويبقى آخرها. */
function take(key: string): Reply {
  const reply = replies[key];
  if (!Array.isArray(reply)) return reply ?? { body: {} };
  return reply.length > 1 ? reply.shift()! : reply[0];
}

const sent = (key: string) => fetchMock.mock.calls.filter(([url, init]) => `${(init as RequestInit).method} ${url}` === key)
  .map(([, init]) => JSON.parse(String((init as RequestInit).body ?? "null")));

const show = () => render(<JaafarScreen session={session} onBack={() => undefined} pollMs={5} />);
const composer = () => screen.getByLabelText("رسالتك لجعفر") as HTMLTextAreaElement;

beforeEach(() => {
  replies = {
    "GET /api/ai/jaafar/status": { body: status },
    "GET /api/ai/jaafar/conversations": { body: { conversations: [] } },
    "GET /api/ai/jaafar/staff": { body: { today: "2026-12-27", staff: [] } },
  };
  fetchMock = vi.fn(async (url: string, init: RequestInit) => {
    const reply = take(`${init.method} ${url}`);
    const code = reply.status ?? 200;
    return { ok: code < 400, status: code, json: async () => reply.body ?? {} };
  });
  vi.stubGlobal("fetch", fetchMock);
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("شاشة جعفر", () => {
  it("يرسل الرسالة ويعرض الجواب حين يجهز", async () => {
    replies["POST /api/ai/jaafar/messages"] = { body: { conversationId: "c1", turnId: "t1" } };
    replies["GET /api/ai/jaafar/turns/t1"] = [
      { body: { done: false, step: "أجمع المبيعات…", message: null, error: null } },
      { body: { done: true, step: "", message: answer, commands: [], error: null } },
    ];
    show();
    await screen.findByText("أهلاً، أنا جعفر");
    fireEvent.change(composer(), { target: { value: " كم بعنا اليوم؟ " } });
    fireEvent.keyDown(composer(), { key: "Enter" });
    expect(await screen.findByText("بعنا 1500 شيكل.")).toBeTruthy();
    expect(screen.getByText("كم بعنا اليوم؟")).toBeTruthy();
    expect(composer().value).toBe("");
    expect(sent("POST /api/ai/jaafar/messages")).toEqual([{ conversationId: null, text: "كم بعنا اليوم؟" }]);
  });

  it("يفتح آخر محادثة، ويعيد المحاولة على رسالة بلا جواب دون كتابتها من جديد", async () => {
    replies["GET /api/ai/jaafar/conversations"] = { body: { conversations: [{ id: "c1", title: "كم بعنا اليوم؟", updatedAt: question.createdAt }] } };
    replies["GET /api/ai/jaafar/conversations/c1"] = { body: { messages: [question], commands: [] } };
    replies["POST /api/ai/jaafar/messages"] = { body: { conversationId: "c1", turnId: "t1" } };
    replies["GET /api/ai/jaafar/turns/t1"] = { body: { done: true, step: "", message: answer, commands: [], error: null } };
    show();
    fireEvent.click(await screen.findByRole("button", { name: "حاول مرة ثانية" }));
    expect(await screen.findByText("بعنا 1500 شيكل.")).toBeTruthy();
    expect(sent("POST /api/ai/jaafar/messages")).toEqual([{ conversationId: "c1", retry: true }]);
  });

  it("يكمل انتظار جواب بدأ قبل إغلاق الشاشة، ويقرأ المحادثة إذا انقطع", async () => {
    replies["GET /api/ai/jaafar/status"] = { body: { ...status, running: { turnId: "t1", conversationId: "c1" } } };
    replies["GET /api/ai/jaafar/conversations/c1"] = [{ body: { messages: [question], commands: [] } }, { body: { messages: [question, answer], commands: [] } }];
    replies["GET /api/ai/jaafar/turns/t1"] = { status: 404, body: { message: "انقطع الجواب." } };
    show();
    expect(await screen.findByText("بعنا 1500 شيكل.")).toBeTruthy();
    expect(screen.queryByRole("alert")).toBeNull();
  });

  describe("بطاقات الأوامر", () => {
    const openWith = (card: object) => {
      replies["GET /api/ai/jaafar/conversations"] = { body: { conversations: [{ id: "c1", title: "أوامر", updatedAt: question.createdAt }] } };
      replies["GET /api/ai/jaafar/conversations/c1"] = { body: { messages: [question, answer], commands: [card] } };
      show();
    };

    it("تظهر تحت الجواب، وتُنفَّذ بالموافقة ثم يُتراجع عنها", async () => {
      replies["POST /api/ai/jaafar/commands/k1/confirm"] = { body: { ok: true, message: "صُحّحت الكمية.", command: { ...command, status: "Done", canUndo: true, result: "صُحّحت الكمية." } } };
      replies["POST /api/ai/jaafar/commands/k1/undo"] = { body: { ok: true, message: "تراجعت.", command: { ...command, status: "Undone", result: "تراجعت." } } };
      openWith(command);
      expect(await screen.findByText("10")).toBeTruthy();
      expect(screen.getByText("12")).toBeTruthy();
      fireEvent.click(screen.getByRole("button", { name: "موافق" }));
      fireEvent.click(await screen.findByRole("button", { name: "تراجع" }));
      expect(await screen.findByText("تراجعت عنه")).toBeTruthy();
      expect(screen.queryByRole("button", { name: "تراجع" })).toBeNull();
      expect(sent("POST /api/ai/jaafar/commands/proof")).toEqual([]);
    });

    it("رقم تغيّر قبل الموافقة: لا تنفيذ، والبطاقة بالرقم الجديد تنتظر", async () => {
      replies["POST /api/ai/jaafar/commands/k1/confirm"] = { body: { ok: false, message: "تغيّر الرقم منذ الاقتراح.", command: { ...command, rows: [{ label: "الكمية", before: "9", after: "12" }] } } };
      openWith(command);
      fireEvent.click(await screen.findByRole("button", { name: "موافق" }));
      expect((await screen.findByRole("alert")).textContent).toContain("تغيّر الرقم");
      expect(screen.getByText("9")).toBeTruthy();
      expect(screen.getByRole("button", { name: "موافق" })).toBeTruthy();
    });

    it("أمر المال يطلب كلمة المرور على جهاز بلا بصمة", async () => {
      const money = { ...command, needsProof: true };
      replies["POST /api/ai/jaafar/commands/proof"] = { body: { available: false, enabled: false } };
      replies["POST /api/ai/jaafar/commands/k1/confirm"] = [
        { status: 403, body: { message: "كلمة المرور غير صحيحة." } },
        { body: { ok: true, message: "تغيّر السعر.", command: { ...money, status: "Done", canUndo: true, result: "تغيّر السعر." } } },
      ];
      openWith(money);
      fireEvent.click(await screen.findByRole("button", { name: "موافق" }));
      const field = await screen.findByLabelText("هذا أمر مال، أكّده بكلمة مرورك");
      expect(sent("POST /api/ai/jaafar/commands/k1/confirm")).toEqual([]);
      fireEvent.change(field, { target: { value: "one" } });
      fireEvent.click(screen.getByRole("button", { name: "أكّد التنفيذ" }));
      expect(await screen.findByText("كلمة المرور غير صحيحة.")).toBeTruthy();
      fireEvent.change(field, { target: { value: "two" } });
      fireEvent.click(screen.getByRole("button", { name: "أكّد التنفيذ" }));
      expect(await screen.findByText("تغيّر السعر.")).toBeTruthy();
      expect(sent("POST /api/ai/jaafar/commands/k1/confirm")).toEqual([{ password: "one" }, { password: "two" }]);
    });

    it("السجل يعرض كل الأوامر", async () => {
      replies["GET /api/ai/jaafar/commands"] = { body: { commands: [{ ...command, status: "Cancelled", result: "أُلغيت." }] } };
      show();
      fireEvent.click(await screen.findByRole("button", { name: "السجل" }));
      expect(await screen.findByText(command.title)).toBeTruthy();
      expect(screen.getByText("أُلغي")).toBeTruthy();
    });
  });

  it("يتوقف عند السقف، ويعمل بعد رفعه من الإعدادات", async () => {
    const stopped = { capUsd: 100, spentUsd: 100.2, level: "stopped" };
    replies["GET /api/ai/jaafar/status"] = { body: { ...status, spending: stopped } };
    replies["PUT /api/ai/jaafar/cap"] = { body: { spending: { ...stopped, capUsd: 150, level: "ok" } } };
    show();
    expect(await screen.findByText(/توقف جعفر حتى ترفع السقف/)).toBeTruthy();
    fireEvent.change(composer(), { target: { value: "مرحبا" } });
    expect((screen.getByRole("button", { name: "إرسال" }) as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "الإعدادات" }));
    fireEvent.change(screen.getByLabelText("السقف الشهري بالدولار"), { target: { value: "150" } });
    fireEvent.click(screen.getByRole("button", { name: "حفظ السقف" }));
    await screen.findByText("حُفظ السقف.");
    expect(sent("PUT /api/ai/jaafar/cap")).toEqual([{ capUsd: 150 }]);
    fireEvent.click(screen.getByRole("button", { name: "الإعدادات" }));
    expect(composer().value).toBe("مرحبا");
    expect((screen.getByRole("button", { name: "إرسال" }) as HTMLButtonElement).disabled).toBe(false);
  });

  describe("الموظفين المسموح لهم", () => {
    const off = { userId: "u1", name: "أحمد", branches: "الأول", enabled: false, limitUsd: null, spentUsd: 0, startsOn: null, endsOn: null, canCommand: false, fullData: false, state: "off" };
    const on = { ...off, enabled: true, limitUsd: 8, spentUsd: 1.25, startsOn: "2026-12-27", endsOn: "2027-01-27", fullData: true, state: "active" };

    it("يختار المدير موظفاً برصيد ومدة، ثم يوقفه", async () => {
      replies["GET /api/ai/jaafar/staff"] = { body: { today: "2026-12-27", staff: [off] } };
      replies["PUT /api/ai/jaafar/staff/u1"] = [{ body: { today: "2026-12-27", staff: [on] } }, { body: { today: "2026-12-27", staff: [{ ...on, enabled: false, state: "off" }] } }];
      show();
      fireEvent.click(await screen.findByRole("button", { name: "الإعدادات" }));
      fireEvent.change(await screen.findByLabelText("أضف موظفاً"), { target: { value: "u1" } });
      fireEvent.change(screen.getByLabelText("الرصيد بالدولار كل شهر"), { target: { value: "8" } });
      fireEvent.click(screen.getByLabelText(/يشوف كل البيانات/));
      fireEvent.click(screen.getByRole("button", { name: "تفعيل" }));
      fireEvent.click(await screen.findByRole("button", { name: /أحمد/ }));
      expect(screen.getByText("صرف $1.25 من $8 · لغاية 27/01/2027 · سؤال فقط · كل البيانات")).toBeTruthy();
      fireEvent.click(screen.getByRole("button", { name: "إيقاف" }));
      expect(await screen.findByText("لا أحد حتى الآن.")).toBeTruthy();
      const grant = { enabled: true, limitUsd: 8, startsOn: "2026-12-27", endsOn: "2027-01-27", canCommand: false, fullData: true };
      expect(sent("PUT /api/ai/jaafar/staff/u1")).toEqual([grant, { ...grant, enabled: false }]);
    });

    it("شهر بعد اليوم لا يتجاوز آخر الشهر", () => {
      expect(monthLater("2026-12-27")).toBe("2027-01-27");
      expect(monthLater("2027-01-31")).toBe("2027-02-28");
    });

    it("طلب الموظف يظهر للمدير باسمه ويرفضه", async () => {
      const request = { ...command, requestedBy: "أحمد" };
      replies["GET /api/ai/jaafar/status"] = [{ body: { ...status, waiting: 1 } }, { body: { ...status, waiting: 0 } }];
      replies["GET /api/ai/jaafar/commands"] = { body: { commands: [request] } };
      replies["POST /api/ai/jaafar/commands/k1/cancel"] = { body: { ok: true, message: "رُفض الطلب.", command: { ...request, status: "Cancelled", result: "رفضه المدير." } } };
      show();
      fireEvent.click(await screen.findByRole("button", { name: "طلب موظف ينتظر موافقتك" }));
      expect(await screen.findByText("طلب من أحمد")).toBeTruthy();
      expect(screen.getByRole("button", { name: "موافق" })).toBeTruthy();
      fireEvent.click(screen.getByRole("button", { name: "رفض" }));
      expect(await screen.findByText("رفضه المدير.")).toBeTruthy();
    });
  });

  describe("شاشة الموظف", () => {
    const staffStatus = { ...status, keyHint: "", staff: true, blocked: null, endsOn: "2027-01-27", canCommand: true, waiting: 0, spending: { capUsd: 5, spentUsd: 1, level: "ok" } };

    it("يرى رصيده ومدته، ولا إعدادات له، وطلبه ينتظر المدير", async () => {
      replies["GET /api/ai/jaafar/status"] = { body: staffStatus };
      replies["GET /api/ai/jaafar/conversations"] = { body: { conversations: [{ id: "c1", title: "طلب", updatedAt: question.createdAt }] } };
      replies["GET /api/ai/jaafar/conversations/c1"] = { body: { messages: [question, answer], commands: [{ ...command, requestedBy: "أحمد" }] } };
      show();
      expect(await screen.findByText("رصيدك هذا الشهر: صرفت $1.00 من $5، ومدتك لغاية 27/01/2027")).toBeTruthy();
      expect(await screen.findByText("بانتظار موافقة المدير")).toBeTruthy();
      expect(screen.queryByRole("button", { name: "موافق" })).toBeNull();
      expect(screen.getByRole("button", { name: "إلغاء الطلب" })).toBeTruthy();
      expect(screen.queryByRole("button", { name: "الإعدادات" })).toBeNull();
      expect(screen.getByRole("button", { name: "طلباتي" })).toBeTruthy();
    });

    it("يتوقف عند انتهاء الرصيد", async () => {
      replies["GET /api/ai/jaafar/status"] = { body: { ...staffStatus, canCommand: false, blocked: "خلص رصيدك من جعفر هذا الشهر." } };
      show();
      expect(await screen.findByText("خلص رصيدك من جعفر هذا الشهر.")).toBeTruthy();
      fireEvent.change(composer(), { target: { value: "مرحبا" } });
      expect((screen.getByRole("button", { name: "إرسال" }) as HTMLButtonElement).disabled).toBe(true);
      expect(screen.queryByRole("button", { name: "طلباتي" })).toBeNull();
    });
  });

  it("يعرض الذاكرة ويمسح منها", async () => {
    replies["GET /api/ai/jaafar/memories"] = { body: { memories: [{ id: 7, body: "الجمعة إجازة", createdAt: question.createdAt }] } };
    replies["DELETE /api/ai/jaafar/memories/7"] = { status: 204 };
    show();
    fireEvent.click(await screen.findByRole("button", { name: "الذاكرة" }));
    fireEvent.click(await screen.findByRole("button", { name: "مسح الجمعة إجازة" }));
    await waitFor(() => expect(screen.queryByText("الجمعة إجازة")).toBeNull());
    expect(screen.getByText("الذاكرة فارغة.")).toBeTruthy();
  });

  it("خطة الشراء: اليوم مفتوح، وبجانب المخطط ما سُجّل فعلاً", async () => {
    replies["GET /api/ai/jaafar/status"] = { body: { ...status, plan: true } };
    replies["GET /api/ai/jaafar/plan"] = {
      body: {
        title: "خطة الأسبوع", notes: null, from: "2027-01-02", to: "2027-01-03", today: "2027-01-03", updatedAt: "2027-01-02T12:00:00Z",
        days: [
          { date: "2027-01-02", opening: 1000, due: 0, purchases: 410, income: 400, target: 700, closing: 590, sales: 620, dues: [] },
          { date: "2027-01-03", opening: 990, due: 200, purchases: 0, income: 500, target: null, closing: 790, sales: 150, dues: [{ label: "دفعة الغول", amount: 200, paid: 120 }] },
        ],
        orders: [{ date: "2027-01-02", supplier: "الغول", amount: 410, lines: [{ item: "ال ام أحمر", number: "0285", quantity: 1.5, unit: "كروز", amount: 410, stock: 0, dailySales: 1.8 }] }],
        suppliers: [{ supplier: "الغول", planned: 410, invoiced: 390, paid: 300 }, { supplier: "شراء نقدي", planned: 40, invoiced: null, paid: null }],
      },
    };
    show();
    fireEvent.click(await screen.findByRole("button", { name: "خطة الشراء" }));
    expect(await screen.findByText("خطة الأسبوع")).toBeTruthy();
    expect(screen.getByText("390")).toBeTruthy();
    expect(screen.getByText(/لا يُتابع/)).toBeTruthy();
    expect((screen.getByText("الأحد 03/01 (اليوم)").closest("details") as HTMLDetailsElement).open).toBe(true);
    expect((screen.getByText("السبت 02/01").closest("details") as HTMLDetailsElement).open).toBe(false);
    expect(screen.getByText("المدفوع منذ بداية الخطة: 120")).toBeTruthy();
    expect(screen.getByText("1.5 كروز")).toBeTruthy();
  });

  it("بلا خطة أو بلا إذن لا يظهر زرها", async () => {
    show();
    await screen.findByText("أهلاً، أنا جعفر");
    expect(screen.queryByRole("button", { name: "خطة الشراء" })).toBeNull();
  });
});
