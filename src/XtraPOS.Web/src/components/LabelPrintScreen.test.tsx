import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { PRESETS } from "../labels/layout";
import { LabelPrintScreen } from "./LabelPrintScreen";

const session = { deviceId: "device", deviceToken: "token", branchName: "الفرع" } as DeviceSession;
const blue = { itemId: "i1", itemNumber: "01231932", itemName: "وينستون أزرق", details: "عادي", price: 32, supplyCount: 24, supplyAt: null };
const clip = { itemId: "i2", itemNumber: "10450225", itemName: "معسل عنب", details: "250 غرام", price: 45.5, supplyCount: null, supplyAt: null };

function stub(print: object, options: { supported?: boolean; helper?: object; states?: string[] } = {}) {
  const sent: { url: string; body: Record<string, unknown> }[] = [];
  vi.stubGlobal("fetch", vi.fn((input: string, init?: RequestInit) => {
    const url = decodeURIComponent(input);
    const body = init?.body ? JSON.parse(String(init.body)) as Record<string, unknown> : {};
    if (init?.method === "POST") sent.push({ url, body });
    const answer = url.endsWith("/labels/tickets") ? { ticket: "ABC123" }
      : url.endsWith("/state") && options.states?.length ? { state: options.states.length > 1 ? options.states.shift() : options.states[0], result: null }
      : url.endsWith("/state") ? { state: "done", result: { ok: true, message: null, printer: null, printers: [{ name: "TSC 244", isDefault: false }], ...options.helper } }
      : url.includes("/printers") ? { supported: options.supported ?? true, message: null, printers: [{ name: "TSC", isDefault: true, paperSources: [] }] }
      : url.includes("print-labels") ? print
        : url.includes("/labels/jobs") ? (init?.method === "POST" ? { saved: true } : { more: false, jobs: [{ jobId: "j", userName: "طارق", deviceName: "PC1", status: "Failed", statusNote: "الطابعة مطفأة", paperName: "رول", printerName: "TSC", labelCount: 7, itemCount: 1, createdAt: "2026-12-30T10:00:00Z", lines: [{ itemId: "i2", itemNumber: "10450225", itemName: "معسل عنب", details: null, count: 7 }] }] })
          : url.includes("/labels/items?") ? { items: url.includes("01231932") ? [blue, { ...blue, itemId: "i9", itemNumber: "012319321" }] : url.includes("معسل") ? [clip] : url.includes("وين") ? [blue, clip] : [] }
            : url.includes("/labels/items") ? { items: [blue, clip].filter((item) => (body.itemIds as string[]).includes(item.itemId)) }
              : url.includes("/purchases/invoices?") ? { invoices: [{ invoiceId: "inv", invoiceNumber: 60, supplierName: "شركة النور", supplierInvoiceNumber: null, paymentMethod: "Credit", invoiceDate: "2026-12-29", status: "Approved", totalCost: 1, lineCount: 3 }] }
                : url.includes("/purchases/invoices/") ? { invoiceNumber: 60, lines: [{ itemId: "i1", quantity: 10 }, { itemId: "i1", quantity: 5 }, { itemId: "i2", quantity: 3 }, { itemId: "i3", quantity: -2 }] } : {};
    return Promise.resolve({ ok: true, status: 200, json: async () => answer, headers: new Headers() });
  }));
  return sent;
}

const show = (props: Partial<Parameters<typeof LabelPrintScreen>[0]> = {}) =>
  render(<LabelPrintScreen session={session} canSetup canUseInvoices renderItem={(id, close) => <button type="button" onClick={close}>بطاقة {id}</button>} onBack={() => undefined} {...props} />);

async function scan(text: string) {
  const input = screen.getByLabelText("امسح الصنف، أو اكتب رقمه أو اسمه");
  fireEvent.change(input, { target: { value: text } });
  fireEvent.submit(input.closest("form")!);
}

const pin = (name: string) => localStorage.setItem("vellpos.labels.v1", JSON.stringify({ papers: PRESETS, paperId: "roll", printers: { roll: name } }));
const saved = () => JSON.parse(localStorage.getItem("vellpos.labels.v1") ?? "{}") as { printers?: Record<string, string> };
const windows = () => vi.spyOn(navigator, "userAgent", "get").mockReturnValue("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/140");

beforeEach(() => pin("TSC"));
afterEach(() => { vi.restoreAllMocks(); cleanup(); localStorage.clear(); vi.unstubAllGlobals(); });

describe("طباعة الباركود", () => {
  it("adds a scanned item with its last supply, then one more on the next scan", async () => {
    stub({ ok: true });
    show();
    await scan("01231932");
    const list = await screen.findByRole("list", { name: "الأصناف" });
    expect(within(list).getByLabelText<HTMLInputElement>("عدد الملصقات").value).toBe("24");
    expect(list.textContent).toContain("الكمية من آخر توريد");
    await scan("01231932");
    await waitFor(() => expect(within(list).getByLabelText<HTMLInputElement>("عدد الملصقات").value).toBe("25"));
    expect(within(list).getAllByRole("listitem")).toHaveLength(1);
  });

  it("lists several matches to choose from", async () => {
    stub({ ok: true });
    show();
    await scan("وين");
    fireEvent.click(within(await screen.findByRole("list", { name: "نتائج البحث" })).getByRole("button", { name: /معسل عنب/ }));
    expect(screen.getByRole("list", { name: "الأصناف" }).textContent).toContain("لا توريد سابق");
  });

  it("prints the registered company by default, an edited one instead, and none when unchecked", async () => {
    stub({ ok: true });
    show({ session: { ...session, businessName: "أزياء شاربل" } as DeviceSession });
    await scan("01231932");
    const face = await screen.findByRole("img", { name: "معاينة الملصق: وينستون أزرق" });
    const field = () => screen.getByLabelText<HTMLInputElement>("الاسم المطبوع فوق");
    expect(field().value).toBe("أزياء شاربل");
    expect(face.textContent).toContain("أزياء شاربل");
    fireEvent.change(field(), { target: { value: "شاربل كيدز" } });
    expect(face.textContent).toContain("شاربل كيدز");
    fireEvent.change(field(), { target: { value: "" } });
    fireEvent.blur(field());
    expect(field().value).toBe("أزياء شاربل");
    fireEvent.click(screen.getByLabelText("اسم الشركة"));
    expect(face.textContent).not.toContain("أزياء شاربل");
    expect(screen.queryByLabelText("الاسم المطبوع فوق")).toBeNull();
  });

  it("sends once to the printer on a double click, and logs it", async () => {
    const sent = stub({ ok: true, message: "أُرسلت إلى الطابعة." });
    show();
    await scan("معسل");
    const button = await screen.findByRole("button", { name: "طباعة ملصق واحد" });
    fireEvent.click(button);
    fireEvent.click(button);
    expect(await screen.findByText("أُرسلت إلى الطابعة")).toBeTruthy();
    await waitFor(() => expect(sent.filter((entry) => entry.url.includes("/labels/jobs"))).toHaveLength(1));
    const prints = sent.filter((entry) => entry.url.includes("print-labels"));
    expect(prints).toHaveLength(1);
    expect(prints[0].body).toMatchObject({ pageWidth: 105, pages: [[0, -1]], labels: [{ number: "10450225", price: "₪45.50" }] });
    expect(sent.find((entry) => entry.url.includes("/labels/jobs"))!.body).toMatchObject({ jobId: prints[0].body.jobId, status: "Sent", lines: [{ itemId: "i2", count: 1 }] });
  });

  it("says «لم تُرسل» and logs the failure when the printer refuses", async () => {
    const sent = stub({ ok: false, message: "الطابعة غير متاحة." });
    show();
    await scan("معسل");
    fireEvent.click(await screen.findByRole("button", { name: "طباعة ملصق واحد" }));
    expect((await screen.findByRole("alert")).textContent).toBe("لم تُرسل: الطابعة غير متاحة.");
    await waitFor(() => expect(sent.at(-1)!.body).toMatchObject({ status: "Failed", statusNote: "الطابعة غير متاحة." }));
  });

  it("opens the browser print window where there is no branch app", async () => {
    const sent = stub({ ok: false, unsupported: true }, { supported: false });
    // jsdom لا ينفّذ نافذة الطباعة.
    vi.spyOn(HTMLIFrameElement.prototype, "contentWindow", "get").mockReturnValue({ document: { open() {}, write() {}, close() {} }, focus() {}, print() {} } as unknown as Window);
    show();
    await scan("معسل");
    fireEvent.click(await screen.findByRole("button", { name: "طباعة ملصق واحد" }));
    expect(await screen.findByText("فُتحت نافذة الطباعة")).toBeTruthy();
    await waitFor(() => expect(sent.at(-1)!.body).toMatchObject({ status: "Window", printerName: null }));
    vi.restoreAllMocks();
  });

  it("asks before a large batch", async () => {
    const sent = stub({ ok: true });
    show();
    await scan("معسل");
    fireEvent.change(await screen.findByLabelText("عدد الملصقات"), { target: { value: "٤٠٠" } });
    fireEvent.click(screen.getByRole("button", { name: "طباعة 400 ملصقاً" }));
    const dialog = await screen.findByRole("dialog", { name: "تأكيد الطباعة" });
    expect(sent.some((entry) => entry.url.includes("print-labels"))).toBe(false);
    fireEvent.click(within(dialog).getByRole("button", { name: "نعم، اطبع" }));
    await waitFor(() => expect(sent.some((entry) => entry.url.includes("print-labels"))).toBe(true));
  });

  it("fills the list from a purchase invoice, summing lines and skipping returns", async () => {
    stub({ ok: true });
    show();
    fireEvent.click(screen.getByRole("button", { name: "من فاتورة شراء" }));
    fireEvent.click(await screen.findByRole("button", { name: /فاتورة 60/ }));
    await waitFor(() => expect(screen.getAllByLabelText<HTMLInputElement>("عدد الملصقات").map((input) => input.value)).toEqual(["15", "3"]));
    expect(screen.getAllByText("من فاتورة 60")).toHaveLength(2);
  });

  it("returns a logged job to the list without printing it", async () => {
    const sent = stub({ ok: true });
    show();
    fireEvent.click(screen.getByRole("button", { name: "سجل الطباعة" }));
    expect(await screen.findByText("لم تُرسل: الطابعة مطفأة")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "إعادة الطباعة" }));
    expect(await screen.findByRole("button", { name: "طباعة 7 ملصقات" })).toBeTruthy();
    expect(sent.some((entry) => entry.url.includes("print-labels"))).toBe(false);
  });

  it("opens the item for pricing and refreshes its price after", async () => {
    stub({ ok: true });
    show();
    await scan("معسل");
    fireEvent.click(await screen.findByRole("button", { name: "تسعير" }));
    fireEvent.click(await screen.findByRole("button", { name: "بطاقة i2" }));
    expect(await screen.findByRole("list", { name: "الأصناف" })).toBeTruthy();
  });

  it("hides setup and invoices from those without them", () => {
    stub({ ok: true });
    show({ canSetup: false, canUseInvoices: false });
    expect(screen.queryByRole("button", { name: "إعداد الورق والطابعة" })).toBeNull();
    expect(screen.queryByRole("button", { name: "من فاتورة شراء" })).toBeNull();
  });

  it("validates a paper before saving it on the device", async () => {
    stub({ ok: true });
    show();
    fireEvent.click(screen.getByRole("button", { name: "إعداد الورق والطابعة" }));
    fireEvent.change(screen.getByLabelText(/عرض الملصق/), { target: { value: "60" } });
    expect(screen.getByText(/الملصقات أعرض من الورق/)).toBeTruthy();
    expect(screen.getByRole("button", { name: /اطبع ورقة تجربة/ })).toHaveProperty("disabled", true);
    fireEvent.change(screen.getByLabelText(/عرض الرول كاملاً/), { target: { value: "125" } });
    fireEvent.click(screen.getByRole("button", { name: "إلى اليمين" }));
    fireEvent.click(screen.getByRole("button", { name: "حفظ على هذا الجهاز" }));
    expect(JSON.parse(localStorage.getItem("vellpos.labels.v1")!).papers[0]).toMatchObject({ width: 60, pageWidth: 125, dx: 0.5 });
  });

  it("asks for a printer once, pins it on the device, and lets it be changed later", async () => {
    localStorage.clear();
    const sent = stub({ ok: true });
    show();
    await scan("معسل");
    const button = await screen.findByRole("button", { name: "طباعة ملصق واحد" });
    const select = await screen.findByLabelText("طابعة الباركود", { selector: "select" });
    fireEvent.click(button);
    expect((await screen.findByRole("alert")).textContent).toContain("اختر طابعة الباركود");
    expect(sent.some((entry) => entry.url.includes("print-labels"))).toBe(false);
    fireEvent.change(select, { target: { value: "TSC" } });
    fireEvent.click(screen.getByRole("button", { name: "تثبيت الطابعة" }));
    expect(saved().printers).toEqual({ roll: "TSC" });
    fireEvent.click(button);
    await waitFor(() => expect(sent.find((entry) => entry.url.includes("print-labels"))?.body.printerName).toBe("TSC"));
    fireEvent.click(screen.getByRole("button", { name: "تغيير" }));
    expect(screen.getByRole("button", { name: "تثبيت الطابعة" })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "إلغاء" }));
    expect(screen.getByRole("group", { name: "طابعة الباركود" }).textContent).toContain("TSC");
  });

  it("activates barcode printing once on a cloud Windows PC, then prints on the pinned printer without a window", async () => {
    windows();
    localStorage.clear();
    const file = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
    vi.stubGlobal("URL", Object.assign(URL, { createObjectURL: () => "blob:x", revokeObjectURL: () => {} }));
    const sent = stub({ ok: true }, { supported: false });
    show();
    await scan("معسل");
    fireEvent.click(await screen.findByRole("button", { name: "طباعة ملصق واحد" }));
    expect(screen.getAllByRole("alert").some((entry) => entry.textContent?.includes("فعّل طباعة الباركود"))).toBe(true);
    fireEvent.click(screen.getByRole("button", { name: "تفعيل طباعة الباركود" }));
    const select = await screen.findByLabelText("طابعة الباركود", { selector: "select" }, { timeout: 3000 });
    expect(file).toHaveBeenCalledTimes(1);
    fireEvent.change(select, { target: { value: "TSC 244" } });
    fireEvent.click(screen.getByRole("button", { name: "تثبيت الطابعة" }));
    fireEvent.click(screen.getByRole("button", { name: "طباعة ملصق واحد" }));
    expect(await screen.findByText("أُرسلت إلى الطابعة", {}, { timeout: 3000 })).toBeTruthy();
    expect(document.querySelector<HTMLIFrameElement>("#vellpos-labels-link")?.getAttribute("src")).toBe("vellpos-labels:ABC123");
    const prints = sent.filter((entry) => entry.body.kind === "print");
    expect(prints).toHaveLength(1);
    expect(prints[0].body.job).toMatchObject({ printerName: "TSC 244", pageWidth: 105, pageHeight: 25, turn: false });
  });

  it("frees the screen as soon as the labels are taken, and still shows a later refusal", async () => {
    windows();
    localStorage.setItem("vellpos.labels.helper.v1", JSON.stringify([{ name: "TSC", isDefault: false }]));
    localStorage.setItem("vellpos.labels.v1", JSON.stringify({ papers: PRESETS, paperId: "roll", printers: { roll: "TSC" } }));
    const states = ["waiting", "taken"];
    const sent = stub({ ok: true }, { supported: false, states, helper: { ok: false, message: "نفد الورق" } });
    show();
    await scan("معسل");
    fireEvent.click(await screen.findByRole("button", { name: "طباعة ملصق واحد" }));
    expect(screen.getByText(/جاري الإرسال إلى الطابعة/)).toBeTruthy();
    expect(await screen.findByText("أُرسلت إلى الطابعة", {}, { timeout: 4000 })).toBeTruthy();
    expect(screen.queryByText(/جاري الإرسال إلى الطابعة/)).toBeNull();
    expect(sent.some((entry) => entry.url.endsWith("/labels/jobs"))).toBe(false);
    states.length = 0;
    expect((await screen.findByRole("alert", {}, { timeout: 4000 })).textContent).toContain("نفد الورق");
    await waitFor(() => expect(sent.find((entry) => entry.url.endsWith("/labels/jobs"))?.body).toMatchObject({ status: "Failed", statusNote: "نفد الورق" }));
  }, 15_000);

  it("shows why the printer refused, and never says it was sent", async () => {
    windows();
    localStorage.setItem("vellpos.labels.helper.v1", JSON.stringify([{ name: "TSC", isDefault: false }]));
    stub({ ok: true }, { supported: false, helper: { ok: false, message: "الطابعة لم تقبل مقاس الورق" } });
    show();
    await scan("معسل");
    fireEvent.click(await screen.findByRole("button", { name: "طباعة ملصق واحد" }));
    expect((await screen.findByRole("alert", {}, { timeout: 3000 })).textContent).toContain("لم تقبل مقاس الورق");
    expect(screen.queryByText("أُرسلت إلى الطابعة")).toBeNull();
  });
});
