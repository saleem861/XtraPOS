import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cloudAddAmount } from "../api/cloud";
import { readFollowerDevice } from "../api/centralHost";
import { CloudAccountButton } from "./CloudAccount";
import { CloudStartPage } from "./CloudStartPage";
import { VendorCloudShops } from "./VendorCloudShops";

const link = "https://wa.me/970590000000?text=VN-ABCDEFGH";
const shop = { shopName: "بقالة النور", state: "Trial", until: "2027-01-06", daysLeft: 7, cancelled: false, points: 1, devices: 1, usedDevices: 0 };
const session = { deviceId: "d1", deviceToken: "t1", businessId: "s1", businessName: "بقالة النور", branchId: "b1", branchName: "الفرع الرئيسي", deviceName: "نقطة 1" };

/** الخادم: كل مسار بجوابه، ويُسجَّل ما أُرسل. */
function serve(answers: Record<string, unknown>) {
  const sent: Record<string, unknown> = {};
  vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => {
    const path = String(input).split("?")[0];
    if (init?.body) sent[path] = JSON.parse(String(init.body));
    const all: Record<string, unknown> = {
      "/api/cloud/status": { available: true, newShops: true, pricePerDevice: 40, trialDays: 7, maxCount: 50 },
      "/api/cloud/entries": { id: "e1", link },
      ...answers,
    };
    return path in all ? new Response(JSON.stringify(all[path]), { status: 200 }) : new Response(JSON.stringify({ message: "?" }), { status: 404 });
  }));
  return sent;
}

beforeEach(() => localStorage.clear());
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("CloudStartPage", () => {
  it("gives a phone a link and a computer a QR code", async () => {
    serve({ "/api/cloud/entries/e1": { status: "Pending" } });
    const phone = render(<CloudStartPage mobile="android" />);
    expect((await screen.findByRole("link", { name: "إرسال رسالة واتساب" })).getAttribute("href")).toBe(link);
    expect(screen.queryByRole("img", { name: /رمز QR/ })).toBeNull();
    phone.unmount();
    localStorage.clear();
    render(<CloudStartPage mobile={null} />);
    expect(await screen.findByRole("img", { name: /رمز QR/ })).toBeTruthy();
    expect(screen.queryByRole("link", { name: "إرسال رسالة واتساب" })).toBeNull();
  });

  it("starts a trial with one device whatever was counted, then opens the shop on this device", async () => {
    const sent = serve({
      "/api/cloud/entries/e1": { status: "Verified", shop: null, staffOf: [] },
      "/api/cloud/entries/e1/shop": { status: "Verified", shopId: "s1", shop },
      "/api/cloud/entries/e1/open": { session, user: { userId: "u1", roles: [] } },
    });
    const navigate = vi.fn();
    render(<CloudStartPage mobile={null} navigate={navigate} />);
    await userEvent.type(await screen.findByLabelText("اسم المحل"), "بقالة النور");
    const start = () => screen.getByRole("button", { name: "ابدأ التجربة" }) as HTMLButtonElement;
    expect(start().disabled).toBe(true);
    await userEvent.type(screen.getByLabelText("اسم الفرع"), "المخزن");
    await userEvent.click(screen.getByRole("button", { name: "زيادة الفروع أو المخازن" }));
    expect(screen.getByRole("radio", { name: /80 شيكل/ })).toBeTruthy();
    await userEvent.click(start());
    // أكثر من جهاز مع التجربة: يعرف حدودها أولاً.
    expect(screen.getByRole("alertdialog").textContent).toContain("النسخة المجانية تعمل على جهاز واحد في فرع واحد");
    expect(sent["/api/cloud/entries/e1/shop"]).toBeUndefined();
    await userEvent.click(screen.getByRole("button", { name: "أكمل مجاناً بجهاز واحد" }));
    await userEvent.click(await screen.findByRole("button", { name: "افتح المحل على هذا الجهاز" }));
    await waitFor(() => expect(navigate).toHaveBeenCalledWith("/"));
    expect(sent["/api/cloud/entries/e1/shop"]).toEqual({ shopName: "بقالة النور", pointNames: ["المخزن"], points: 1, devices: 1, buy: false, another: false });
    expect(readFollowerDevice()?.deviceId).toBe("d1");
  });

  it("forgets a message sent from the wrong number and waits for another one", async () => {
    let started = 0;
    vi.stubGlobal("fetch", vi.fn(async (input: string) => {
      const path = String(input).split("?")[0];
      if (path === "/api/cloud/status") return new Response(JSON.stringify({ available: true, newShops: true, pricePerDevice: 40, trialDays: 7, maxCount: 50 }));
      if (path === "/api/cloud/entries") return new Response(JSON.stringify({ id: `e${++started}`, link }));
      return new Response(JSON.stringify(path.endsWith("/e1") ? { status: "Verified", phone: "0590000001", shop: null, staffOf: [] } : { status: "Pending" }));
    }));
    render(<CloudStartPage mobile={null} />);
    expect(await screen.findByText("0590000001")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "استخدام رقم آخر" }));
    expect(await screen.findByRole("img", { name: /رمز QR/ })).toBeTruthy();
    expect(started).toBe(2);
    expect(localStorage.getItem("vellpos-cloud-entry")).toContain("e2");
  });

  it("opens the owner's company for a registered employee instead of a new shop", async () => {
    const sent = serve({
      "/api/cloud/entries/e1": { status: "Verified", shop: null, staffOf: [{ shopId: "s9", shopName: "شركة ألف" }] },
      "/api/cloud/entries/e1/open": { session, user: { userId: "u2", roles: [] } },
    });
    const navigate = vi.fn();
    render(<CloudStartPage mobile={null} navigate={navigate} />);
    expect(await screen.findByText("شركة ألف")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "ادخل على هذا الجهاز" }));
    await waitFor(() => expect(navigate).toHaveBeenCalledWith("/"));
    expect(sent["/api/cloud/entries/e1/open"]).toEqual({ platform: "windows", shopId: "s9" });
  });

  it("lets a linked phone go back to its sign-in screen, and forgets the unfinished message", async () => {
    serve({ "/api/cloud/entries/e1": { status: "Pending" } });
    localStorage.setItem("xtrapos.centralHost.device", JSON.stringify(session));
    const navigate = vi.fn();
    render(<CloudStartPage mobile="ios" navigate={navigate} />);
    await userEvent.click(await screen.findByRole("link", { name: "إرسال رسالة واتساب" }));
    expect(JSON.parse(localStorage.getItem("vellpos-cloud-entry")!).sent).toBe(true);
    await userEvent.click(await screen.findByRole("button", { name: "رجوع إلى شاشة الدخول" }));
    expect(navigate).toHaveBeenCalledWith("/");
    expect(localStorage.getItem("vellpos-cloud-entry")).toBeNull();
  });

  it("lists the owner's older company beside the cloud shops and returns to its point on this device", async () => {
    const sent = serve({
      "/api/cloud/entries/e1": { status: "Verified", shopId: null, shop: null, shops: [{ shopId: "s1", shop }], staffOf: [{ shopId: "c9", shopName: "شركة ألف", owner: true }] },
      "/api/cloud/entries/e1/open": { session: { ...session, deviceId: "d17", deviceToken: "t17", businessId: "s9" }, user: { userId: "u1", roles: [] } },
    });
    localStorage.setItem("xtrapos.centralHost.device", JSON.stringify(session));
    const navigate = vi.fn();
    const first = render(<CloudStartPage mobile="android" navigate={navigate} />);
    expect(await screen.findByRole("button", { name: /بقالة النور/ })).toBeTruthy();
    const company = screen.getByRole("button", { name: /شركة ألف/ });
    expect(company.textContent).toContain("شركتك");
    await userEvent.click(company);
    await waitFor(() => expect(navigate).toHaveBeenCalledWith("/"));
    expect(sent["/api/cloud/entries/e1/open"]).toMatchObject({ shopId: "c9" });
    expect(readFollowerDevice()?.deviceId).toBe("d17");
    first.unmount();
    // العودة إلى المحل الأول: برمز نقطته المحفوظة، لا بنقطة جديدة.
    render(<CloudStartPage mobile="android" navigate={navigate} />);
    await userEvent.click(await screen.findByRole("button", { name: /بقالة النور/ }));
    await userEvent.click(await screen.findByRole("button", { name: /افتح|افصله/ }));
    await waitFor(() => expect(navigate).toHaveBeenCalledTimes(2));
    const opens = vi.mocked(fetch).mock.calls.filter(([url]) => String(url).endsWith("/open"));
    expect(new Headers(opens[1][1]?.headers).get("X-Device-Id")).toBe("d1");
  });

  it("names an unused branch beside it, without leaving «أين يعمل هذا الجهاز؟»", async () => {
    const active = { ...shop, state: "Active", devices: 2, points: 2 };
    const sent = serve({
      "/api/cloud/entries/e1": { status: "Verified", shopId: "s1", shop: active },
      "/api/cloud/entries/e1/open": { canRename: true, branches: [{ branchId: "b1", branchName: "الفرع الأول", isNew: false }, { branchId: "b2", branchName: "نقطة 2", isNew: true }] },
      "/api/cloud/entries/e1/points": { points: [{ branchId: "b1", branchName: "الفرع الأول" }, { branchId: "b2", branchName: "المخزن" }] },
    });
    render(<CloudStartPage mobile={null} />);
    await userEvent.click(await screen.findByRole("button", { name: "افتح المحل على هذا الجهاز" }));
    expect((await screen.findByRole("button", { name: /^نقطة 2/ })).textContent).toContain("(غير معد حتى الآن)");
    expect(screen.getByRole("button", { name: "الفرع الأول" })).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "إعادة تسمية نقطة 2" }));
    await userEvent.clear(screen.getByLabelText("اسم الفرع"));
    await userEvent.type(screen.getByLabelText("اسم الفرع"), "المخزن");
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await userEvent.click(await screen.findByRole("button", { name: /^المخزن/ }));
    expect(sent["/api/cloud/entries/e1/points"]).toEqual({ branchId: "b2", name: "المخزن", shopId: "s1" });
    await waitFor(() => expect(sent["/api/cloud/entries/e1/open"]).toMatchObject({ branchId: "b2" }));
  });

  it("adds a device to a running subscription for the days left", async () => {
    const active = { ...shop, state: "Active", daysLeft: 15, devices: 2, points: 1 };
    const sent = serve({
      "/api/cloud/entries/e1": { status: "Verified", shopId: "s1", shop: active },
      "/api/cloud/entries/e1/order": { status: "Verified", shopId: "s1", shop: { ...active, order: { orderId: "o", number: 7, kind: "Add", points: 1, devices: 3, amount: 20 } } },
    });
    render(<CloudStartPage mobile={null} />);
    await userEvent.click(await screen.findByRole("button", { name: "إضافة جهاز أو فرع" }));
    expect((screen.getByRole("button", { name: "إنقاص الأجهزة (نقاط البيع)" }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.click(screen.getByRole("button", { name: "زيادة الأجهزة (نقاط البيع)" }));
    await userEvent.click(screen.getByRole("button", { name: "إضافة: 20 شيكل" }));
    expect(await screen.findByText(/طلب رقم 7/)).toBeTruthy();
    expect(sent["/api/cloud/entries/e1/order"]).toEqual({ points: 1, devices: 3, add: true, shopId: "s1" });
  });

  it("lists the shops of one number, and activates the paid service of the chosen one at once", async () => {
    const other = { ...shop, shopName: "معرض السلام" };
    const shops = [{ shopId: "s1", shop }, { shopId: "s2", shop: other }];
    const paid = { ...other, state: "Active", until: "2027-02-06", claim: { orderId: "o", number: 9, kind: "Month", amount: 40, claimedAt: "2026-12-30T10:00:00Z" } };
    const sent = serve({
      "/api/cloud/entries/e1": { status: "Verified", shopId: null, shop: null, shops, staffOf: [] },
      "/api/cloud/entries/e1/order": { status: "Verified", shopId: "s2", shop: paid, shops: [shops[0], { shopId: "s2", shop: paid }], transferText: "إلى حساب التجربة" },
    });
    render(<CloudStartPage mobile={null} />);
    expect(await screen.findByRole("button", { name: "فتح محل جديد" })).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: /معرض السلام/ }));
    await userEvent.click(screen.getByRole("button", { name: "تفعيل الخدمة المدفوعة" }));
    await userEvent.click(screen.getByRole("button", { name: "تفعيل الخدمة المدفوعة" }));
    expect((await screen.findByRole("status", { name: "الخدمة المدفوعة" })).textContent).toContain("معك 24 ساعة لتحويل 40 شيكل إلى حساب التجربة");
    expect(screen.queryByRole("button", { name: "تجديد الاشتراك" })).toBeNull();
    expect(sent["/api/cloud/entries/e1/order"]).toEqual({ points: 1, devices: 1, add: false, shopId: "s2" });
  });

  it("charges like the server", () => {
    expect([[1, 15], [1, 38], [1, 0], [1, 10], [0, 10]].map(([added, days]) => cloudAddAmount(40, added, days))).toEqual([20, 40, 2, 14, 0]);
  });
});

describe("CloudAccountButton", () => {
  it("activates the paid service from inside the program", async () => {
    const paid = { ...shop, state: "Active", until: "2027-02-06", devices: 2, claim: { orderId: "o", number: 9, kind: "Month", amount: 80, claimedAt: "2026-12-30T10:00:00Z" } };
    const sent = serve({
      "/api/cloud/notice": { state: "Trial", daysLeft: 7, until: "2027-01-06", waiting: false },
      "/api/cloud/account": { shop, pricePerDevice: 40, maxCount: 50, transferText: "إلى حساب التجربة" },
      "/api/cloud/account/order": { shop: paid, pricePerDevice: 40, maxCount: 50, transferText: "إلى حساب التجربة" },
    });
    render(<CloudAccountButton session={session as never} />);
    await userEvent.click(await screen.findByRole("button", { name: "تفعيل الاشتراك" }));
    await userEvent.click(await screen.findByRole("button", { name: "تفعيل الخدمة المدفوعة" }));
    await userEvent.click(screen.getByRole("button", { name: "زيادة الأجهزة (نقاط البيع)" }));
    await userEvent.click(screen.getByRole("button", { name: "تفعيل الخدمة المدفوعة" }));
    expect((await screen.findByRole("status", { name: "الخدمة المدفوعة" })).textContent).toContain("معك 24 ساعة لتحويل 80 شيكل إلى حساب التجربة");
    expect(sent["/api/cloud/account/order"]).toEqual({ points: 1, devices: 2, add: false });
  });
});

describe("VendorCloudShops", () => {
  it("settles or stops a service activated on trust, and makes a shop permanent", async () => {
    const claim = { orderId: "o1", number: 5, kind: "Month", amount: 40, claimedAt: "2026-12-01T10:00:00Z" };
    const calls: string[] = [];
    const sent = serve({ "/api/vendor/cloud/": { available: true, canReply: true, transferText: "بنك", shops: [
      { accountId: "a", phone: "0591111111", createdAt: "2026-12-30T10:00:00Z", usedPoints: 1, paid: true, shop: { ...shop, state: "Active", claim } },
      { accountId: "b", phone: "0592222222", createdAt: "2026-12-30T10:00:00Z", usedPoints: 1, paid: false, shop: { ...shop, shopName: "شركة ألف" } },
    ] }, "/api/vendor/cloud/orders/o1/reject": {}, "/api/vendor/cloud/shops/b": {} });
    const inner = globalThis.fetch;
    vi.stubGlobal("fetch", (input: string, init?: RequestInit) => { calls.push(input); return inner(input, init); });
    render(<VendorCloudShops onError={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "حوّله إلى مدفوع" }));
    expect(screen.getByRole("button", { name: "مدفوع" }).getAttribute("aria-pressed")).toBe("true");
    await userEvent.click(screen.getByRole("button", { name: "دائم" }));
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(sent["/api/vendor/cloud/shops/b"]).toMatchObject({ paid: true, until: null }));
    await userEvent.click(await screen.findByRole("button", { name: "حوالات للفحص (1)" }));
    expect(screen.queryByText("شركة ألف")).toBeNull();
    expect(screen.getByText("مضت 24 ساعة.")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "لم تصل، أوقفه" }));
    expect(calls).not.toContain("/api/vendor/cloud/orders/o1/reject");
    await userEvent.click(screen.getByRole("button", { name: "نعم، لم تصل" }));
    await waitFor(() => expect(calls).toContain("/api/vendor/cloud/orders/o1/reject"));
  });

  it("shows who signed up with the active points, and asks before confirming a payment", async () => {
    const sent = vi.fn();
    serve({ "/api/vendor/cloud/": { available: true, canReply: true, transferText: "بنك", shops: [
      { accountId: "a", phone: "0591111111", createdAt: "2026-12-30T10:00:00Z", usedPoints: 1, shop: { ...shop, order: { orderId: "o1", number: 5, kind: "Month", points: 2, devices: 2, amount: 80 } } },
      { accountId: "b", phone: "0592222222", createdAt: "2026-12-30T10:00:00Z", usedPoints: 3, shop: { ...shop, shopName: "شركة ألف", state: "Active", points: 4 } },
    ] }, "/api/vendor/cloud/orders/o1/paid": {} });
    const inner = globalThis.fetch;
    vi.stubGlobal("fetch", (input: string, init?: RequestInit) => { sent(input); return inner(input, init); });
    render(<VendorCloudShops onError={() => undefined} />);
    expect(await screen.findByText("3 من 4")).toBeTruthy();
    expect(screen.getAllByText("30/12/2026")).toHaveLength(2);
    await userEvent.click(screen.getByRole("button", { name: "تجربة (1)" }));
    expect(screen.queryByText("شركة ألف")).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "وصل المبلغ" }));
    expect(sent).not.toHaveBeenCalledWith("/api/vendor/cloud/orders/o1/paid");
    await userEvent.click(screen.getByRole("button", { name: "نعم، وصل 80 شيكل" }));
    await waitFor(() => expect(sent).toHaveBeenCalledWith("/api/vendor/cloud/orders/o1/paid"));
  });

  it("turns a trial into a paid shop with the dates and the name the site owner writes", async () => {
    const sent = serve({ "/api/vendor/cloud/": { available: true, canReply: true, transferText: "بنك", shops: [
      { accountId: "a", phone: "0591111111", createdAt: "2026-12-30T10:00:00Z", usedPoints: 1, paid: false, shop },
    ] }, "/api/vendor/cloud/shops/a": {} });
    render(<VendorCloudShops onError={() => undefined} />);
    await userEvent.click(await screen.findByRole("button", { name: "تعديل المحل" }));
    await userEvent.click(screen.getByRole("button", { name: "مدفوع" }));
    expect((screen.getByLabelText("حتى تاريخ") as HTMLInputElement).value > "2026-12-30").toBe(true);
    fireEvent.change(screen.getByLabelText("من تاريخ"), { target: { value: "2027-01-01" } });
    fireEvent.change(screen.getByLabelText("حتى تاريخ"), { target: { value: "2027-07-01" } });
    fireEvent.change(screen.getByLabelText("اسم المحل"), { target: { value: "بقالة السلام" } });
    fireEvent.change(screen.getByLabelText("الأجهزة"), { target: { value: "3" } });
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(screen.queryByLabelText("اسم المحل")).toBeNull());
    expect(sent["/api/vendor/cloud/shops/a"]).toEqual({ shopName: "بقالة السلام", paid: true, startsOn: "2027-01-01", until: "2027-07-01", points: 1, devices: 3 });
  });
});
