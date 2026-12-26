import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { interpretFastEntry, sameItemNumber } from "../cart/fastEntry";
import { rankItemMatches, sortSearchResults } from "../cart/itemSearch";
import type { ItemListItem } from "../catalog/types";
import { DEVICE_TYPE_POS, type CurrentUser, type DeviceSession } from "../types/setup";
import { PosScreen } from "./PosScreen";

const session = {
  deviceId: "device",
  businessId: "business",
  branchId: "branch",
  stationId: "station",
  deviceName: "صندوق",
  deviceType: DEVICE_TYPE_POS,
  deviceToken: "token",
  registeredAt: "2026-10-22",
  businessName: "Smoker World",
  branchName: "فرع سوق الذهب",
  branchType: "Retail",
  stationName: "كاونتر 1",
  stationNumber: 1,
} satisfies DeviceSession;

const user = {
  userId: "cashier",
  username: "cashier",
  displayName: "سليم",
  roles: [],
  permissions: ["Items.View"],
  businessName: "Smoker World",
  branchName: "فرع سوق الذهب",
  stationName: "كاونتر 1",
  deviceName: "صندوق",
} satisfies CurrentUser;

function item(itemNumber: string, itemName = `صنف ${itemNumber}`): ItemListItem {
  return { itemId: `id-${itemNumber}`, itemNumber, itemName, isActive: true, isProhibited: false };
}

const catalog = [
  item("224", "صنف منخفض"),
  item("301", "صنف 301"),
  item("650", "اسم طويل جدًا يظهر في نفس الصف ويلتف داخل عمود الصنف دون نقل السعر والكمية إلى سطر مستقل"),
  item("1300", "معسل فرنسي 1 كيلو"),
  ...Array.from({ length: 14 }, (_, index) => item(`650${index}`, `اسم 650 ${index}`)),
];

describe("fast entry routing", () => {
  it("routes scale values, exact items, and forced item numbers", () => {
    expect(interpretFastEntry("20")).toEqual({ kind: "scale", value: "20" });
    expect(interpretFastEntry("300")).toEqual({ kind: "scale", value: "300" });
    expect(interpretFastEntry("0").kind).toBe("invalid");
    expect(interpretFastEntry("301")).toEqual({ kind: "item", itemNumber: "301" });
    expect(interpretFastEntry("#224")).toEqual({ kind: "item", itemNumber: "224" });
    expect(sameItemNumber("650", "650")).toBe(true);
    expect(sameItemNumber("0650", "650")).toBe(true);
    expect(sameItemNumber("650", "٦٥٠")).toBe(true);
    expect(sameItemNumber("651", "650")).toBe(false);
  });

  it("ranks exact, then starts-with, then name contains, and limits the first page", () => {
    const matches = [
      item("1650", "بعيد"),
      item("6501", "يبدأ"),
      item("650", "مطابق"),
      item("9", "فيه 650 بالاسم"),
    ];
    expect(rankItemMatches(matches, "650").map((entry) => entry.itemNumber)).toEqual(["650", "6501", "9", "1650"]);
  });

  it("sorts item numbers as text, names in Arabic, and prices numerically", () => {
    const rows = [
      item("20", "عصير"),
      item("100", "شيبس"),
      item("3", "مياه"),
    ];
    const price: Record<string, number> = { "3": 100, "20": 3, "100": 20 };
    expect(sortSearchResults(rows, "number", "asc", () => null).map((entry) => entry.itemNumber)).toEqual(["100", "20", "3"]);
    expect(sortSearchResults(rows, "name", "asc", () => null).map((entry) => entry.itemName)).toEqual(
      [...rows].sort((left, right) => left.itemName.localeCompare(right.itemName, "ar")).map((entry) => entry.itemName),
    );
    expect(sortSearchResults(rows, "price", "asc", (entry) => price[entry.itemNumber] ?? null).map((entry) => entry.itemNumber)).toEqual(["20", "100", "3"]);
    expect(sortSearchResults(rows, "price", "desc", (entry) => price[entry.itemNumber] ?? null).map((entry) => entry.itemNumber)).toEqual(["3", "100", "20"]);
  });
});

describe("POS cashier screen", () => {
  const calls: string[] = [];

  it("keeps the sale caret inside the item field", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      return new Response("missing", { status: 404 });
    }));

    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف") as HTMLInputElement;
    expect(fast.getAttribute("dir")).toBe("ltr");
    await waitFor(() => expect(document.activeElement).toBe(fast));
    expect(fast.selectionStart).toBe(fast.value.length);
    expect(fast.selectionEnd).toBe(fast.value.length);

    await cashier.type(fast, "224");
    expect(fast.selectionStart).toBe(3);
    expect(fast.selectionEnd).toBe(3);
    fast.setSelectionRange(0, 0);
    await cashier.click(screen.getByRole("button", { name: "مفتاح 5" }));
    await waitFor(() => expect(fast.value).toBe("2245"));
    expect(fast.selectionStart).toBe(fast.value.length);
    expect(fast.selectionEnd).toBe(fast.value.length);
    expect(document.activeElement).toBe(fast);

    const css = readFileSync(resolve("src/styles/app.css"), "utf8").replaceAll("\r\n", "\n");
    expect(css).toContain(".pos-screen .pos-fast input {\n  direction: ltr;\n  text-align: right;\n  padding-block: 0;\n  line-height: 1;\n}");
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    calls.length = 0;
  });

  it("shows a single back button over customer purchases opened from the sale", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const customer = { customerId: "c1", customerNumber: "77", name: "أحمد", phone: "059", classificationName: "ذهبي", priceCode: "Price1", variableValueDiscountPercent: 22, isActive: true };
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pos/membership-routing/c1")) return json({ action: "None", required: false, hasMembership: false });
      if (path.includes("/api/customers/c1/membership")) return json({ display: null });
      if (path.includes("/api/customers/c1")) return json(customer);
      if (path.includes("/api/customers")) return json({ customers: [customer], totalCount: 1, syncState: "Current" });
      return new Response("missing", { status: 404 });
    }));

    let backs = 0;
    render(
      <>
        <header className="topbar"><h1 className="topbar-title"><span id="app-title-slot" /></h1><div id="app-back-slot" /></header>
        <PosScreen session={session} user={user} onBack={() => { backs += 1; }} />
      </>,
    );
    await screen.findByLabelText("رقم الصنف");
    expect(screen.getAllByRole("button", { name: "رجوع" })).toHaveLength(1);

    // زر «مشتريات الزبون» في الإجراءات السريعة حُذف (المالك 20 ديسمبر 2026)؛ يبقى زر السلة بجانب رقم الزبون.
    expect(screen.queryByRole("button", { name: "مشتريات الزبون" })).toBeNull();
    await cashier.click(screen.getByRole("button", { name: /رقم الزبون/ }));
    await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "أح");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    await cashier.click(await screen.findByText("أحمد"));
    await cashier.click(await screen.findByRole("button", { name: "مشتريات الزبون السابقة" }));
    await screen.findByRole("region", { name: "مشتريات الزبون" });
    await waitFor(() => expect(screen.getAllByRole("button", { name: "رجوع" })).toHaveLength(1));

    await cashier.click(screen.getByRole("button", { name: "رجوع" }));
    await waitFor(() => expect(screen.queryByRole("region", { name: "مشتريات الزبون" })).toBeNull());
    expect(backs).toBe(0);
    expect(screen.getAllByRole("button", { name: "رجوع" })).toHaveLength(1);
  });

  it("keeps suggestions out of fast entry and preserves the draft", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      calls.push(`${init?.method ?? "GET"} ${path} ${init?.body ?? ""}`);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pricing/variable-value/resolve")) {
        const body = JSON.parse(String(init?.body ?? "{}")) as { enteredScaleValue?: number };
        return json({
          referenceItemId: "id-1300",
          referenceItemNumber: "1300",
          stockOwnerItemId: "owner",
          stockOwnerItemNumber: "1360",
          enteredScaleValue: body.enteredScaleValue ?? 0,
          referenceBasePrice: 180,
          referencePriceSource: "CentralDefault",
          weightKg: 0.1,
          weightGrams: 100,
          stockOwnerConversionFactor: 4,
          projectedStockOwnerQuantity: 0.4,
          variableValueDiscountPercent: 0,
          rawDiscountedValue: body.enteredScaleValue ?? 0,
          finalSellingPrice: body.enteredScaleValue ?? 0,
          roundingPolicy: "LegacyVariableValueV1",
          projectedCost: null,
          costSource: "Unavailable",
          branchId: "branch",
        });
      }
      if (path.includes("/api/pricing/items/")) {
        const itemId = path.split("/api/pricing/items/")[1]?.split("/")[0] ?? "missing";
        return json({
          itemId,
          priceTypeId: "price",
          priceTypeCode: "Price0",
          resolvedPrice: 15,
          priceSource: "CentralDefault",
        });
      }
      if (path.includes("/api/items")) {
        const search = new URL(path, "http://localhost").searchParams.get("search") ?? "";
        const items = catalog.filter((entry) => entry.itemNumber.includes(search) || entry.itemName.includes(search));
        return json({ items, totalCount: items.length, page: 1, pageSize: 25 });
      }
      return new Response("missing", { status: 404 });
    }));

    const view = render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف");
    expect(screen.queryByRole("list")).toBeNull();
    expect(screen.queryByLabelText("قيمة الميزان")).toBeNull();
    expect(screen.queryByRole("button", { name: "إضافة وزن" })).toBeNull();

    await cashier.type(fast, "650{Enter}");
    expect(await screen.findByText(/اسم طويل/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: /6501/ })).toBeNull();
    await waitFor(() => expect((fast as HTMLInputElement).value).toBe(""));
    expect(document.activeElement).toBe(fast);

    await cashier.type(fast, "20{Enter}");
    expect((await screen.findAllByText("وزن")).length).toBeGreaterThan(0);
    expect(screen.getByText(/100 غ للوحدة/)).toBeTruthy();
    const portion = screen.getByRole("button", { name: "كمية معسل فرنسي 1 كيلو" });
    expect(portion.textContent).toBe("1");
    const portionQty = portion.closest(".pos-qty");
    expect(portionQty?.getAttribute("dir")).toBe("ltr");
    expect(Array.from(portionQty?.querySelectorAll("button") ?? []).map((node) => node.textContent)).toEqual(["-", "1", "+"]);
    const pricingCalls = calls.filter((call) => call.includes("variable-value")).length;
    await cashier.click(screen.getByRole("button", { name: "زيادة معسل فرنسي 1 كيلو" }));
    expect(screen.getByRole("button", { name: "كمية معسل فرنسي 1 كيلو" }).textContent).toBe("2");
    expect(screen.getByRole("button", { name: "40" })).toBeTruthy();
    const itemName = screen.getByText(/معسل فرنسي 1 كيلو/);
    fast.blur();
    fireEvent.pointerDown(itemName, { clientX: 20, clientY: 20 });
    fireEvent.pointerMove(itemName, { clientX: 20, clientY: 48 });
    fireEvent.pointerUp(itemName, { clientX: 20, clientY: 48 });
    expect(document.activeElement).not.toBe(fast);
    const cartRegion = document.querySelector(".pos-cart-region");
    fast.blur();
    fireEvent.pointerDown(itemName, { clientX: 20, clientY: 20 });
    cartRegion?.dispatchEvent(new Event("scroll", { bubbles: true }));
    fireEvent.pointerUp(itemName, { clientX: 20, clientY: 20 });
    expect(document.activeElement).not.toBe(fast);
    fireEvent.pointerDown(itemName, { clientX: 20, clientY: 20 });
    fireEvent.pointerCancel(itemName);
    expect(document.activeElement).not.toBe(fast);
    fireEvent.pointerDown(itemName, { clientX: 20, clientY: 20, pointerType: "touch" });
    fireEvent.pointerUp(itemName, { clientX: 20, clientY: 20, pointerType: "touch" });
    expect(document.activeElement).not.toBe(fast);
    fireEvent.pointerDown(itemName, { clientX: 20, clientY: 20, pointerType: "mouse" });
    fireEvent.pointerUp(itemName, { clientX: 22, clientY: 21, pointerType: "mouse" });
    await waitFor(() => expect(document.activeElement).toBe(fast));
    fast.blur();
    fireEvent.keyDown(window, { key: "7" });
    expect((fast as HTMLInputElement).value).toBe("7");
    await cashier.clear(fast);
    await cashier.click(screen.getByRole("button", { name: "إنقاص معسل فرنسي 1 كيلو" }));
    expect(screen.getByRole("button", { name: "كمية معسل فرنسي 1 كيلو" }).textContent).toBe("1");
    await cashier.click(screen.getByRole("button", { name: "إنقاص معسل فرنسي 1 كيلو" }));
    expect(screen.getByRole("button", { name: "كمية معسل فرنسي 1 كيلو" }).textContent).toBe("1");
    expect(calls.filter((call) => call.includes("variable-value"))).toHaveLength(pricingCalls);
    expect(screen.getByText((_, node) => node?.textContent === "المجموع")).toBeTruthy();
    expect(document.querySelector(".pos-summary")?.className).toContain("pos-summary");
    expect(calls.some((call) => call.includes("variable-value") && call.includes("20"))).toBe(true);

    await cashier.type(fast, "300{Enter}");
    await waitFor(() => expect(calls.some((call) => call.includes("variable-value") && call.includes("300"))).toBe(true));

    await cashier.type(fast, "0{Enter}");
    expect(await screen.findByText("قيمة الميزان يجب أن تكون أكبر من صفر.")).toBeTruthy();
    expect(calls.filter((call) => call.includes("variable-value"))).toHaveLength(2);

    await cashier.clear(fast);
    await cashier.type(fast, "301{Enter}");
    await waitFor(() => expect(calls.some((call) => call.includes("search=301"))).toBe(true));
    expect(calls.filter((call) => call.includes("variable-value"))).toHaveLength(2);

    await cashier.clear(fast);
    await cashier.type(fast, "#224{Enter}");
    expect(await screen.findByText(/صنف منخفض/)).toBeTruthy();
    expect(calls.filter((call) => call.includes("variable-value"))).toHaveLength(2);

    await cashier.click(screen.getByRole("button", { name: "بحث عن صنف" }));
    await cashier.type(screen.getByLabelText("بحث عن صنف"), "650");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    await waitFor(() => expect(screen.getAllByRole("button", { name: /650/ }).length).toBe(12));
    await cashier.click(screen.getByRole("button", { name: "المزيد" }));
    await waitFor(() => expect(screen.getAllByRole("button", { name: /650/ }).length).toBeGreaterThan(12));
    expect(screen.getByRole("columnheader", { name: /رقم الصنف/ })).toBeTruthy();
    expect(screen.getByRole("columnheader", { name: /اسم الصنف/ })).toBeTruthy();
    expect(screen.getByRole("columnheader", { name: (name) => name === "السعر" })).toBeTruthy();
    expect(screen.queryByRole("columnheader", { name: "الباركود" })).toBeNull();
    expect(screen.queryByRole("columnheader", { name: "المخزون" })).toBeNull();
    expect(document.querySelector(".pos-search-keys")).toBeNull();
    await cashier.click(screen.getByRole("columnheader", { name: /رقم الصنف/ }));
    expect(screen.getByRole("columnheader", { name: /رقم الصنف/ }).getAttribute("aria-sort")).toBe("ascending");
    await cashier.click(screen.getByRole("columnheader", { name: /رقم الصنف/ }));
    expect(screen.getByRole("columnheader", { name: /رقم الصنف/ }).getAttribute("aria-sort")).toBe("descending");

    const row = document.querySelector(".pos-cart .pos-item-name")?.closest(".pos-line");
    expect(row?.className).toContain("pos-line");
    expect(row?.querySelector(".pos-item-name")).toBeTruthy();
    expect(row?.querySelectorAll("[role='cell']").length).toBe(7);

    const css = readFileSync(resolve("src/styles/app.css"), "utf8");
    expect(css).toContain("grid-template-columns: var(--pos-cart-columns)");
    expect(css).toContain("overflow-wrap: anywhere");
    expect(css).toContain("white-space: normal");
    expect(css).toContain("@media (max-width: 760px)");
    expect(css).toContain("(orientation: landscape) and (max-height: 600px) and (pointer: coarse)");
    expect(css).toContain("(pointer: coarse) and (max-width: 1199px)");
    expect(css).toContain("grid-template-areas: \"main sidebar\"");
    expect(css).toContain("--pos-cart-columns: minmax(16rem, 1fr) 7.5rem 180px 8.5rem 7.5rem 6.5rem");
    expect(css).toContain("flex: 0 0 auto");
    expect(css).toContain("grid-template-rows: repeat(5, minmax(0, 1fr))");
    expect(css).toContain(".pos-overlay-top");
    expect(css).toContain("height: 52px;");
    expect(css).toContain("minmax(172px, 180px) minmax(120px, 136px) minmax(120px, 136px) 76px");
    expect(css).toContain("flex-direction: column");
    expect(css).toContain("position: sticky");
    expect(css).toContain("direction: ltr");
    expect(css).toContain("grid-template-columns: minmax(0, 1fr) clamp(260px, 24%, 330px)");

    expect(calls.some((call) => /\/api\/(stock|sales|payments)/.test(call))).toBe(false);
    view.unmount();
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    expect(await screen.findByText(/اسم طويل/)).toBeTruthy();
    expect((await screen.findAllByText("وزن")).length).toBeGreaterThan(0);
  });

  it("closes item search only after a successful add and keeps it open after a failure", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pricing/items/")) {
        const itemId = path.split("/api/pricing/items/")[1]?.split("/")[0] ?? "";
        if (itemId === "id-651") {
          return new Response(JSON.stringify({ message: "الصنف غير متاح للبيع." }), { status: 409, headers: { "Content-Type": "application/json" } });
        }
        return json({ itemId, priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 15, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) {
        const search = new URL(path, "http://localhost").searchParams.get("search") ?? "";
        const items = search === "224"
          ? [item("224", "صنف منخفض")]
          : [item("650", "صنف بحث"), item("651", "صنف مرفوض")];
        return json({ items, totalCount: items.length, page: 1, pageSize: 25 });
      }
      return new Response("missing", { status: 404 });
    }));

    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف");
    await cashier.type(fast, "#224{Enter}");
    expect(await screen.findByText(/صنف منخفض/)).toBeTruthy();

    await cashier.click(screen.getByRole("button", { name: "بحث عن صنف" }));
    const query = screen.getByLabelText("بحث عن صنف");
    await cashier.type(query, "650");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    expect(await screen.findByRole("button", { name: /صنف بحث/ })).toBeTruthy();

    await cashier.click(screen.getByRole("button", { name: /651/ }));
    expect(await screen.findByText("الصنف غير متاح للبيع.")).toBeTruthy();
    expect(screen.getByLabelText("بحث عن صنف")).toBeTruthy();
    expect((screen.getByLabelText("بحث عن صنف") as HTMLInputElement).value).toBe("650");
    expect(screen.getByRole("button", { name: /صنف بحث/ })).toBeTruthy();
    expect(screen.getByText(/صنف منخفض/)).toBeTruthy();

    await cashier.click(screen.getByRole("button", { name: /صنف بحث/ }));
    await waitFor(() => expect(screen.queryByLabelText("بحث عن صنف")).toBeNull());
    expect(screen.queryByRole("button", { name: "650 — صنف بحث" })).toBeNull();
    expect(screen.getByText("صنف بحث")).toBeTruthy();
    expect(screen.getByText(/صنف منخفض/)).toBeTruthy();
    await waitFor(() => expect(document.activeElement).toBe(screen.getByLabelText("رقم الصنف")));

    await cashier.click(screen.getByRole("button", { name: "بحث عن صنف" }));
    await cashier.type(screen.getByLabelText("بحث عن صنف"), "999");
    await cashier.click(screen.getByRole("button", { name: "إغلاق" }));
    expect(screen.queryByLabelText("بحث عن صنف")).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(screen.getByLabelText("رقم الصنف")));
  });

  it("keeps search open on Enter and commits only from the row or إدخال", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const calls: string[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      const path = String(url);
      calls.push(path);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pricing/items/")) return json({ itemId: "id-443", priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 0.5, priceSource: "CentralDefault" });
      if (path.includes("/api/items")) {
        const search = new URL(path, "http://localhost").searchParams.get("search") ?? "";
        const items = search === "443" ? [item("443", "جلدة راس")] : [item("650", "صنف بحث"), item("651", "صنف آخر")];
        return json({ items, totalCount: items.length, page: 1, pageSize: 25 });
      }
      return new Response("missing", { status: 404 });
    }));

    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    await screen.findByLabelText("رقم الصنف");
    await cashier.click(screen.getByRole("button", { name: "بحث عن صنف" }));
    const query = screen.getByLabelText("بحث عن صنف");
    await cashier.type(query, "443{Enter}");
    expect(await screen.findByRole("button", { name: /جلدة راس/ })).toBeTruthy();
    expect(screen.getByLabelText("بحث عن صنف")).toBeTruthy();
    expect(calls.some((call) => call.includes("/api/pricing/"))).toBe(false);
    const dialog = screen.getByRole("dialog", { name: "نافذة البحث" });
    const confirm = within(dialog).getByRole("button", { name: "إدخال" }) as HTMLButtonElement;
    expect(confirm.disabled).toBe(true);

    await cashier.type(query, "{ArrowDown}");
    expect(confirm.disabled).toBe(false);
    await cashier.click(confirm);
    await waitFor(() => expect(screen.queryByLabelText("بحث عن صنف")).toBeNull());
    expect(screen.getByText("جلدة راس")).toBeTruthy();
  });

  it("sells right after login with no shift start or close controls", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      calls.push(`${init?.method ?? "GET"} ${path} ${init?.body ?? ""}`);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: openSession("0"), expectedCashPreview: null });
      if (path.includes("/api/pricing/items/")) {
        return json({ itemId: "id-224", priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 10, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const commit = await screen.findByRole("button", { name: "إتمام البيع" });
    expect((commit as HTMLButtonElement).disabled).toBe(true);
    expect(screen.queryByRole("button", { name: "بدء الوردية" })).toBeNull();
    expect(screen.queryByRole("button", { name: "إغلاق الوردية" })).toBeNull();
    expect(screen.queryByText(/الوردية مغلقة|الوردية مفتوحة/)).toBeNull();
    await cashier.type(screen.getByLabelText("رقم الصنف"), "#224{Enter}");
    expect(await screen.findByText(/صنف منخفض/)).toBeTruthy();
    expect((screen.getByRole("button", { name: "إتمام البيع" }) as HTMLButtonElement).disabled).toBe(false);
    expect(calls.some((call) => /cash-session\/(open|close)/.test(call))).toBe(false);
    const source = readFileSync(resolve("src/api/cashSession.ts"), "utf8");
    expect(source.includes("indexedDB")).toBe(false);
  });

  it("returns an item with a negative quantity and pays the refund back in cash", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const bodies: string[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: openSession("0"), expectedCashPreview: null });
      if (path.includes("/api/pricing/items/")) {
        return json({ itemId: "id-224", priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 10, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      if (path.includes("/api/pos/checkout")) {
        bodies.push(String(init?.body ?? ""));
        return json({ saleId: "sale-r", saleNumber: 7, total: -10, payments: [{ method: "Cash", amount: -10, tenderedAmount: -10, changeAmount: 0 }], idempotentReplay: false });
      }
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    await cashier.type(await screen.findByLabelText("رقم الصنف"), "#224{Enter}");
    const qty = await screen.findByRole("button", { name: "كمية صنف منخفض" });
    await cashier.click(screen.getByRole("button", { name: "إنقاص صنف منخفض" }));
    expect(qty.textContent).toBe("1");
    for (const [name, expected] of [["إنقاص", "-1"], ["إنقاص", "-2"], ["زيادة", "-1"], ["زيادة", "1"]]) {
      await cashier.pointer({ keys: "[TouchA]", target: screen.getByRole("button", { name: `${name} صنف منخفض` }) });
      await waitFor(() => expect(screen.getByRole("button", { name: "كمية صنف منخفض" }).textContent).toBe(expected));
    }
    await cashier.click(qty);
    await cashier.click(within(screen.getByRole("dialog", { name: "تعديل الكمية" })).getByRole("button", { name: "سالب / موجب" }));
    await cashier.click(screen.getByRole("button", { name: "تأكيد" }));
    await waitFor(() => expect(qty.textContent).toBe("-1"));
    expect(screen.getAllByText("مرتجع").length).toBeGreaterThan(0);
    await cashier.click(screen.getByRole("button", { name: "إتمام البيع" }));
    expect(await screen.findByText(/المبلغ المسترجع للزبون نقداً/)).toBeTruthy();
    await cashier.click(screen.getByRole("button", { name: "تأكيد الإرجاع" }));
    await waitFor(() => expect(bodies.length).toBe(1));
    expect(bodies[0]).toContain('"quantity":-1');
    expect(bodies[0]).toMatch(/"method":"Cash","amount":-10,"tenderedAmount":-10/);
  });

  it("prints the open sale from «إيصال», and the previous sale only while the cart is empty", async () => {
    installFakeIndexedDb();
    localStorage.clear();
    const cashier = userEvent.setup();
    const printed: { saleNumber: number | null; lines: { name: string }[] }[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/device-settings/current")) return json({ settings: [{ key: "receiptPrinter.enabled", value: true }] });
      if (path.includes("/api/local-printer/print-receipt")) {
        printed.push(JSON.parse(String(init?.body)));
        return json({ ok: true, message: "" });
      }
      if (path.includes("/api/local-printer/")) return json({ ok: true, message: "" });
      if (path.includes("/api/pos/cash-session/current")) return json({ session: openSession("0"), expectedCashPreview: null });
      if (path.includes("/api/pricing/items/")) {
        const id = path.includes("id-301") ? "id-301" : "id-224";
        return json({ itemId: id, priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 10, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض"), item("301", "صنف 301")], totalCount: 2, page: 1, pageSize: 25 });
      if (path.includes("/api/pos/checkout")) {
        return json({ saleId: "sale-p", saleNumber: 12, total: 10, payments: [{ method: "Cash", amount: 10, tenderedAmount: 10, changeAmount: 0 }], idempotentReplay: false });
      }
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    await cashier.type(await screen.findByLabelText("رقم الصنف"), "#224{Enter}");
    await screen.findByRole("button", { name: "كمية صنف منخفض" });
    await cashier.click(screen.getByRole("button", { name: "إتمام البيع" }));
    await cashier.clear(await screen.findByLabelText("المبلغ المستلم"));
    await cashier.type(screen.getByLabelText("المبلغ المستلم"), "10");
    await cashier.click(await screen.findByRole("button", { name: "تأكيد الدفع" }));
    await waitFor(() => expect(screen.queryByRole("button", { name: "كمية صنف منخفض" })).toBeNull());

    await cashier.click(screen.getByRole("button", { name: "إيصال" }));
    await waitFor(() => expect(printed).toHaveLength(1));
    expect(printed[0].saleNumber).toBe(12);
    expect(printed[0].lines.map((line) => line.name)).toEqual(["صنف منخفض"]);

    await cashier.type(screen.getByLabelText("رقم الصنف"), "#301{Enter}");
    await screen.findByRole("button", { name: "كمية صنف 301" });
    await cashier.click(screen.getByRole("button", { name: "إيصال" }));
    await waitFor(() => expect(printed).toHaveLength(2));
    expect(printed[1].saleNumber).toBeNull();
    expect(printed[1].lines.map((line) => line.name)).toEqual(["صنف 301"]);
  });

  it("closes payment after an exchange is sold even when the browser cannot save the draft", async () => {
    installFakeIndexedDb();
    localStorage.clear();
    const cashier = userEvent.setup();
    const bodies: string[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: openSession("0"), expectedCashPreview: null });
      if (path.includes("/api/pricing/items/")) {
        const id = path.includes("id-301") ? "id-301" : "id-224";
        return json({ itemId: id, priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 10, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض"), item("301", "صنف 301")], totalCount: 2, page: 1, pageSize: 25 });
      if (path.includes("/api/pos/checkout")) {
        bodies.push(String(init?.body ?? ""));
        // من هنا تتعطل ذاكرة المتصفح، كما حدث على كاونتر الفرع.
        vi.stubGlobal("indexedDB", { open: () => { throw new Error("storage down"); } });
        return json({ saleId: "sale-x", saleNumber: 9, total: 0, payments: [], idempotentReplay: false });
      }
      return new Response("missing", { status: 404 });
    }));
    const view = render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const field = await screen.findByLabelText("رقم الصنف");
    await cashier.type(field, "#224{Enter}");
    await screen.findByRole("button", { name: "كمية صنف منخفض" });
    await cashier.pointer({ keys: "[TouchA]", target: screen.getByRole("button", { name: "إنقاص صنف منخفض" }) });
    await waitFor(() => expect(screen.getByRole("button", { name: "كمية صنف منخفض" }).textContent).toBe("-1"));
    await cashier.type(field, "#301{Enter}");
    await screen.findByRole("button", { name: "كمية صنف 301" });
    await cashier.click(screen.getByRole("button", { name: "إتمام البيع" }));
    await screen.findByText("الإجمالي صفر: تبديل أصناف بلا دفع.");
    const stored = indexedDB;
    await cashier.click(screen.getByRole("button", { name: "تأكيد الدفع" }));
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "إتمام البيع" })).toBeNull());
    expect(bodies).toHaveLength(1);
    expect(bodies[0]).toContain('"payments":[]');
    expect(screen.queryByText(/تعذر إتمام البيع/)).toBeNull();

    // المسودة القديمة بقيت في المتصفح: السلة المباعة لا تعود بعد إعادة فتح الشاشة.
    view.unmount();
    vi.stubGlobal("indexedDB", stored);
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    await screen.findByLabelText("رقم الصنف");
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(screen.queryByRole("button", { name: "كمية صنف 301" })).toBeNull();
  });

  it("applies «three for ten» by itself, hints what is missing, and refreshes offers the server refused", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const bodies: string[] = [];
    let price = 10;
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: openSession("0"), expectedCashPreview: null });
      if (path.includes("/api/offers/current")) {
        return json({ now: new Date().toISOString(), offers: [{ offerId: "o1", name: "الثلاثة بعشرة", price, components: [{ quantity: 3, items: [{ itemId: "id-224", itemNumber: "224", itemName: "صنف منخفض" }] }], maxPerSale: null, startDate: "2020-01-01", endDate: "2099-01-01" }] });
      }
      if (path.includes("/api/pricing/items/")) {
        return json({ itemId: "id-224", priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 4, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      if (path.includes("/api/pos/checkout")) {
        bodies.push(String(init?.body ?? ""));
        if (bodies.length === 1) {
          price = 11;
          return new Response(JSON.stringify({ code: "OFFERS_CHANGED", message: "تغيّر العرض" }), { status: 409 });
        }
        return json({ saleId: "sale-o", saleNumber: 8, total: 11, payments: [{ method: "Cash", amount: 11, tenderedAmount: 11, changeAmount: 0 }], idempotentReplay: false });
      }
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    // السلة فارغة: عروض اليوم ظاهرة للبائع.
    expect((await screen.findByLabelText("عروض اليوم")).textContent).toContain("الثلاثة بعشرة");
    await cashier.type(await screen.findByLabelText("رقم الصنف"), "#224{Enter}");
    // بقي اثنان: تنبيه وزر يضيفهما.
    expect((await screen.findByText(/ينقص:/)).textContent).toContain("2");
    await cashier.click(screen.getByRole("button", { name: "أضف" }));
    await waitFor(() => expect(screen.getByRole("button", { name: "كمية صنف منخفض" }).textContent).toBe("3"));
    const applied = await screen.findByText("الثلاثة بعشرة");
    expect(applied.closest(".pos-offer-row")!.textContent).toMatch(/-2/);
    expect(screen.queryByText(/ينقص:/)).toBeNull();

    await cashier.click(screen.getByRole("button", { name: "إتمام البيع" }));
    await cashier.clear(await screen.findByLabelText("المبلغ المستلم"));
    await cashier.type(screen.getByLabelText("المبلغ المستلم"), "10");
    await cashier.click(screen.getByRole("button", { name: "تأكيد الدفع" }));
    await waitFor(() => expect(bodies.length).toBe(1));
    expect(bodies[0]).toContain('"offers":[{"offerId":"o1","count":1,"discount":2}]');
    expect(bodies[0]).toMatch(/"method":"Cash","amount":10,/);
    // تغيّر العرض: السلة بالسعر الجديد، والبائع يعيد التأكيد.
    await waitFor(() => expect(document.querySelector(".pos-offer-row")!.textContent).toMatch(/-1/));
  });

  it("enables selling even when the cash session cannot be read", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return new Response("down", { status: 503 });
      if (path.includes("/api/pricing/items/")) {
        return json({ itemId: "id-224", priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 10, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    await cashier.type(await screen.findByLabelText("رقم الصنف"), "#224{Enter}");
    expect(await screen.findByText(/صنف منخفض/)).toBeTruthy();
    expect((screen.getByRole("button", { name: "إتمام البيع" }) as HTMLButtonElement).disabled).toBe(false);
  });

  it("opens checkout with F9 and clears the cart with F8 twice", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pricing/items/")) {
        return json({ itemId: "id-224", priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 10, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    await cashier.type(await screen.findByLabelText("رقم الصنف"), "#224{Enter}");
    await screen.findByRole("button", { name: "كمية صنف منخفض" });
    expect(screen.getByRole("button", { name: "إتمام البيع" }).getAttribute("aria-keyshortcuts")).toBe("F9");
    await cashier.keyboard("{F9}");
    const dialog = await screen.findByRole("dialog", { name: "إتمام البيع" });
    expect(within(dialog).getByRole("button", { name: "تأكيد الدفع" }).getAttribute("aria-keyshortcuts")).toBe("F9");
    await cashier.click(within(dialog).getByRole("button", { name: "إلغاء" }));
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "إتمام البيع" })).toBeNull());
    await cashier.keyboard("{F8}");
    expect(await screen.findByRole("button", { name: "تأكيد مسح السلة" })).toBeTruthy();
    await cashier.keyboard("{F8}");
    await waitFor(() => expect(screen.queryByRole("button", { name: "كمية صنف منخفض" })).toBeNull());
  });

  it("opens the customer number search with F3", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const chip = await screen.findByRole("button", { name: /رقم الزبون/ });
    expect(chip.getAttribute("aria-keyshortcuts")).toBe("F3");
    await cashier.keyboard("{F3}");
    const input = await screen.findByLabelText("بحث عن زبون", { selector: "input" });
    await waitFor(() => expect(document.activeElement).toBe(input));
  });

  it("removes the chosen customer from the sale with the clear button and F4", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const customer = { customerId: "c1", customerNumber: "77", name: "أحمد", phone: "059", classificationName: "ذهبي", priceCode: "Price1", variableValueDiscountPercent: 22, isActive: true };
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pos/membership-routing/c1")) return json({ action: "None", required: false, hasMembership: false });
      if (path.includes("/api/customers/c1/membership")) return json({ display: null });
      if (path.includes("/api/customers/c1")) return json(customer);
      if (path.includes("/api/customers")) return json({ customers: [customer], totalCount: 1, syncState: "Current" });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const clear = await screen.findByRole("button", { name: "حذف الزبون" });
    expect(clear.getAttribute("aria-keyshortcuts")).toBe("F4");
    expect((clear as HTMLButtonElement).disabled).toBe(true);

    const pick = async () => {
      await cashier.click(screen.getByRole("button", { name: /رقم الزبون/ }));
      await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "أح");
      await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
      await cashier.click(await screen.findByText("أحمد"));
      await waitFor(() => expect(screen.getByRole("button", { name: /اسم الزبون/ }).textContent).toContain("أحمد"));
    };

    expect((screen.getByRole("button", { name: "مشتريات الزبون السابقة" }) as HTMLButtonElement).disabled).toBe(true);
    await pick();
    expect((screen.getByRole("button", { name: "حذف الزبون" }) as HTMLButtonElement).disabled).toBe(false);
    // زر «مشتريات الزبون» بين رقم الزبون والحذف يفتح مشتريات الزبون المختار.
    const history = screen.getByRole("button", { name: "مشتريات الزبون السابقة" });
    expect((history as HTMLButtonElement).disabled).toBe(false);
    expect(history.previousElementSibling?.className).toBe("pos-customer-number");
    expect(history.nextElementSibling?.className).toBe("pos-customer-clear");
    await cashier.click(screen.getByRole("button", { name: "حذف الزبون" }));
    await waitFor(() => expect(screen.getByRole("button", { name: /اسم الزبون/ }).textContent).toContain("زبون عادي"));
    // بعد النقر يعود التركيز إلى خانة رقم الصنف فتعمل Backspace (كان الزر المعطّل يحتفظ بالتركيز).
    const entry = screen.getByLabelText("رقم الصنف", { selector: "input" }) as HTMLInputElement;
    await waitFor(() => expect(document.activeElement).toBe(entry));
    await cashier.keyboard("123{Backspace}");
    await waitFor(() => expect(entry.value).toBe("12"));
    // حتى لو بقي التركيز على الصفحة، Backspace يحذف من خانة رقم الصنف ويعيد التركيز إليها.
    entry.blur();
    await cashier.keyboard("{Backspace}");
    await waitFor(() => expect(entry.value).toBe("1"));
    expect(document.activeElement).toBe(entry);
    await cashier.clear(entry);

    await pick();
    await cashier.keyboard("{F4}");
    await waitFor(() => expect(screen.getByRole("button", { name: /اسم الزبون/ }).textContent).toContain("زبون عادي"));
    expect((screen.getByRole("button", { name: "حذف الزبون" }) as HTMLButtonElement).disabled).toBe(true);
    await waitFor(() => expect(document.activeElement).toBe(entry));
    // أي فقدان للتركيز على شاشة البيع يعيد المؤشر إلى خانة رقم الصنف.
    entry.blur();
    await waitFor(() => expect(document.activeElement).toBe(entry));
  });

  it("opens the item search with F2", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const button = await screen.findByRole("button", { name: /بحث عن صنف/ });
    expect(button.getAttribute("aria-keyshortcuts")).toBe("F2");
    await cashier.keyboard("{F2}");
    const input = await screen.findByLabelText("بحث عن صنف", { selector: "input" });
    await waitFor(() => expect(document.activeElement).toBe(input));
  });

  it("edits quantity from the current value with the keyboard and keypad", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return new Response("ok");
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pricing/variable-value/resolve")) {
        const body = JSON.parse(String(init?.body ?? "{}")) as { enteredScaleValue?: number };
        return json({
          referenceItemId: "id-1300", referenceItemNumber: "1300", stockOwnerItemId: "owner", stockOwnerItemNumber: "1360",
          enteredScaleValue: body.enteredScaleValue ?? 0, referenceBasePrice: 180, referencePriceSource: "CentralDefault",
          weightKg: 0.1, weightGrams: 100, stockOwnerConversionFactor: 4, projectedStockOwnerQuantity: 0.4,
          variableValueDiscountPercent: 0, rawDiscountedValue: body.enteredScaleValue ?? 0, finalSellingPrice: body.enteredScaleValue ?? 0,
          roundingPolicy: "LegacyVariableValueV1", projectedCost: null, costSource: "Unavailable", branchId: "branch",
        });
      }
      if (path.includes("/api/pricing/items/")) {
        return json({ itemId: "id-224", priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 10, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) {
        const search = new URL(path, "http://localhost").searchParams.get("search") ?? "";
        const items = catalog.filter((entry) => entry.itemNumber.includes(search) || entry.itemName.includes(search));
        return json({ items, totalCount: items.length, page: 1, pageSize: 25 });
      }
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف");
    await cashier.type(fast, "#224{Enter}");
    const fixedQty = await screen.findByRole("button", { name: "كمية صنف منخفض" });
    await cashier.click(screen.getByRole("button", { name: "زيادة صنف منخفض" }));
    await cashier.click(screen.getByRole("button", { name: "زيادة صنف منخفض" }));
    await cashier.click(screen.getByRole("button", { name: "زيادة صنف منخفض" }));
    expect(fixedQty.textContent).toBe("4");
    await cashier.click(fixedQty);
    const dialog = screen.getByRole("dialog", { name: "تعديل الكمية" });
    const editor = within(dialog).getByLabelText("الكمية") as HTMLInputElement;
    expect(editor.value).toBe("4");
    expect(editor.value).not.toBe("0");
    expect(dialog.querySelector(".pos-qty-title")?.className).toContain("pos-qty-title");
    expect(editor.className).toContain("pos-qty-figure");
    expect(dialog.querySelector(".pos-qty-actions")).toBeTruthy();
    await cashier.keyboard("7");
    expect(editor.value).toBe("7");
    await cashier.keyboard("5");
    expect(editor.value).toBe("75");
    await cashier.keyboard("{Backspace}");
    expect(editor.value).toBe("7");
    await cashier.keyboard("{Escape}");
    expect(screen.queryByRole("dialog", { name: "تعديل الكمية" })).toBeNull();
    expect(fixedQty.textContent).toBe("4");
    await waitFor(() => expect(document.activeElement).toBe(fast));

    await cashier.click(fixedQty);
    const again = within(screen.getByRole("dialog", { name: "تعديل الكمية" })).getByLabelText("الكمية") as HTMLInputElement;
    expect(again.value).toBe("4");
    await cashier.click(screen.getByRole("button", { name: "2" }));
    expect(again.value).toBe("2");
    await cashier.click(screen.getByRole("button", { name: "4" }));
    expect(again.value).toBe("24");
    await cashier.keyboard("{Enter}");
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(fixedQty.textContent).toBe("24");
    await waitFor(() => expect(document.activeElement).toBe(fast));

    await cashier.click(fixedQty);
    const kept = within(screen.getByRole("dialog", { name: "تعديل الكمية" })).getByLabelText("الكمية");
    await cashier.keyboard("{Enter}");
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(fixedQty.textContent).toBe("24");
    expect(kept).toBeTruthy();

    await cashier.click(fixedQty);
    await cashier.click(screen.getByRole("button", { name: "مسح" }));
    await cashier.keyboard("{Enter}");
    expect(screen.getByText("أدخل كمية صحيحة غير الصفر (السالب مرتجع)")).toBeTruthy();
    await cashier.click(screen.getByRole("button", { name: "0" }));
    await cashier.keyboard("{NumpadEnter}");
    expect(screen.getByRole("dialog", { name: "تعديل الكمية" })).toBeTruthy();
    await cashier.click(screen.getByRole("button", { name: "1" }));
    await cashier.click(screen.getByRole("button", { name: "0" }));
    expect((screen.getByLabelText("الكمية") as HTMLInputElement).value).toBe("10");
    await cashier.click(screen.getByRole("button", { name: "تأكيد" }));
    expect(fixedQty.textContent).toBe("10");

    await cashier.type(fast, "20{Enter}");
    const weighed = await screen.findByRole("button", { name: "كمية معسل فرنسي 1 كيلو" });
    expect(weighed.textContent).toBe("1");
    await cashier.click(weighed);
    expect((screen.getByLabelText("الكمية") as HTMLInputElement).value).toBe("1");
    await cashier.keyboard("3");
    await cashier.click(screen.getByRole("button", { name: "تأكيد" }));
    expect(weighed.textContent).toBe("3");
    expect(screen.getByText(/100 غ للوحدة/)).toBeTruthy();

    const css = readFileSync(resolve("src/styles/app.css"), "utf8");
    expect(css).toContain("text-align: center");
    expect(css).toContain("font-size: 26px");
    expect(css).toContain("font-size: 34px");
    expect(css).toContain("width: min(400px, calc(100vw - 32px))");
    expect(css).toContain(".pos-qty-actions");
    expect(css).toContain("width: 48px;");
    expect(css).toContain("height: 48px;");
    expect(css).toContain("width: 60px;");
    expect(css).toContain("--pos-cart-columns:");
    expect(css).toContain("grid-template-columns: var(--pos-cart-columns)");
    expect(css).toContain(".pos-col-item");
    expect(css).toContain("text-align: center");
    expect(css).toContain("justify-content: center");
  });

  it("sizes the desktop complete-sale button like the clear-cart and refresh-prices buttons", () => {
    const css = readFileSync(resolve("src/styles/app.css"), "utf8");
    const rule = css.match(/\n\.pos-action-bar \.pos-commit \{([^}]*)\}/)?.[1] ?? "";
    expect(rule).toContain("height: 48px;");
    expect(rule).toContain("min-height: 48px;");
    expect(rule).toContain("font-size: 18px;");
  });

  it("shows a large, high-contrast F9 badge on the complete-sale and confirm-payment buttons", () => {
    const css = readFileSync(resolve("src/styles/app.css"), "utf8");
    const rule = css.match(/\n\.pos-key-hint\.pos-key-hint-f9 \{([^}]*)\}/)?.[1] ?? "";
    expect(rule).toContain("background: #fff;");
    expect(rule).toContain("font-size: 19px;");
    expect(rule).toContain("opacity: 1;");
    const source = readFileSync(resolve("src/components/PosScreen.tsx"), "utf8");
    expect(source.match(/pos-key-hint pos-key-hint-f9" aria-hidden="true">F9</g)?.length).toBe(2);
  });

  it("shows the entered number when an item does not exist and leaves the cart unchanged", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    let itemCalls = 0;
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      const path = String(url);
      if (path.endsWith("/health")) return json({ status: "Healthy" });
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/items") && path.includes("999999")) {
        itemCalls += 1;
        return json({ items: [], totalCount: 0, page: 1, pageSize: 25 });
      }
      if (path.includes("/api/items") && path.includes("888888")) {
        return json({ items: [], totalCount: 0, page: 1, pageSize: 25 });
      }
      if (path.includes("/api/items") && path.includes("server-down")) {
        return new Response("down", { status: 500 });
      }
      if (path.includes("/api/pricing/items/")) {
        return json({ itemId: "id-224", priceTypeId: "price", priceTypeCode: "Price0", resolvedPrice: 10, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) {
        return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      }
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف");
    await cashier.type(fast, "#224{Enter}");
    expect(await screen.findByText("صنف منخفض")).toBeTruthy();

    await cashier.type(fast, "999999{Enter}");
    expect(await screen.findByRole("dialog", { name: "تنبيه" })).toBeTruthy();
    expect(screen.getByText("الصنف رقم 999999 غير موجود")).toBeTruthy();
    expect(screen.getByText("صنف منخفض")).toBeTruthy();
    await cashier.keyboard("{Enter}");
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "تنبيه" })).toBeNull());
    expect((fast as HTMLInputElement).value).toBe("");
    await waitFor(() => expect(document.activeElement).toBe(fast));

    await cashier.type(fast, "{Enter}");
    expect(screen.queryByText(/الصنف رقم/)).toBeNull();

    await cashier.type(fast, "888888");
    await cashier.click(screen.getByRole("button", { name: "إضافة" }));
    expect(await screen.findByText("الصنف رقم 888888 غير موجود")).toBeTruthy();
    await cashier.click(screen.getByRole("button", { name: "موافق" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());

    await cashier.type(fast, "server-down{Enter}");
    expect(await screen.findByText("تعذر تحميل الأصناف.")).toBeTruthy();
    expect(screen.queryByText(/غير موجود/)).toBeNull();
    expect(itemCalls).toBe(1);
  });

  it("asks to verify a routed customer and prices one tier lower after the customer refuses", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const pricingCalls: string[] = [];
    const events: { outcome: string; ruleName: string }[] = [];
    const customer = { customerId: "c1", customerNumber: "1", name: "أحمد", phone: "059", classificationName: "ذهبي", priceCode: "Price1", variableValueDiscountPercent: 22, isActive: true };
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return json({ status: "Healthy" });
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/membership-routing/events")) {
        events.push(JSON.parse(String(init?.body)));
        return json({ recorded: true });
      }
      if (path.includes("/api/pos/membership-routing/c1")) return json({ action: "Verify", required: true, ruleName: "كبار الزبائن", hasMembership: false });
      if (path.includes("/api/pricing/items/")) {
        pricingCalls.push(path);
        const itemId = path.split("/api/pricing/items/")[1]?.split("/")[0] ?? "";
        const lower = path.includes("stepDown=true");
        return json({ itemId, priceTypeId: lower ? "p2" : "p1", priceTypeCode: lower ? "Price2" : "Price1", resolvedPrice: lower ? 18 : 15, basePrice: 20, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      if (path.includes("/api/customers/c1/membership")) return json({ display: null });
      if (path.includes("/api/customers/c1")) return json(customer);
      if (path.includes("/api/customers")) return json({ customers: [customer], totalCount: 1, syncState: "Current" });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف");
    await cashier.type(fast, "#224{Enter}");
    expect(await screen.findByText(/صنف منخفض/)).toBeTruthy();
    await cashier.click(screen.getByRole("button", { name: /رقم الزبون/ }));
    await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "أح");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    await cashier.click(await screen.findByText("أحمد"));
    const dialog = await screen.findByRole("dialog", { name: "توجيه التحقق" });
    expect(within(dialog).getByText("يجب التحقق من عضوية هذا الزبون")).toBeTruthy();

    await cashier.click(within(dialog).getByRole("button", { name: "متابعة البيع" }));
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "توجيه التحقق" })).toBeNull());
    expect(screen.getByText("تحقق إجباري")).toBeTruthy();
    await cashier.click(screen.getByRole("button", { name: "إظهار" }));
    expect(await screen.findByRole("dialog", { name: "توجيه التحقق" })).toBeTruthy();

    await cashier.click(screen.getByRole("button", { name: "الزبون رفض" }));
    await waitFor(() => expect(pricingCalls.some((call) => call.includes("stepDown=true"))).toBe(true));
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "توجيه التحقق" })).toBeNull());
    expect(await screen.findByLabelText("رفض التحقق: تسعير أدنى")).toBeTruthy();
    await waitFor(() => expect(events.map((event) => event.outcome)).toEqual(["Shown", "Refused"]));
    expect(events[0].ruleName).toBe("كبار الزبائن");
  });

  it("shows «يجب مسح بطاقة هذا الزبون» for a customer who has a card and continues with the full discount", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const pricingCalls: string[] = [];
    const events: { outcome: string; ruleName: string }[] = [];
    const customer = { customerId: "c1", customerNumber: "1", name: "أحمد", phone: "059", classificationName: "ذهبي", priceCode: "Price1", variableValueDiscountPercent: 22, isActive: true };
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return json({ status: "Healthy" });
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/membership-routing/events")) {
        events.push(JSON.parse(String(init?.body)));
        return json({ recorded: true });
      }
      if (path.includes("/api/pos/membership-routing/c1")) return json({ action: "Verify", required: true, ruleName: "كبار الزبائن", hasMembership: true });
      if (path.includes("/api/pricing/items/")) {
        pricingCalls.push(path);
        const itemId = path.split("/api/pricing/items/")[1]?.split("/")[0] ?? "";
        const lower = path.includes("stepDown=true");
        return json({ itemId, priceTypeId: lower ? "p2" : "p1", priceTypeCode: lower ? "Price2" : "Price1", resolvedPrice: lower ? 18 : 15, basePrice: 20, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      if (path.includes("/api/customers/c1/membership")) return json({ display: null });
      if (path.includes("/api/customers/c1")) return json(customer);
      if (path.includes("/api/customers")) return json({ customers: [customer], totalCount: 1, syncState: "Current" });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف");
    await cashier.type(fast, "#224{Enter}");
    expect(await screen.findByText(/صنف منخفض/)).toBeTruthy();
    await cashier.click(screen.getByRole("button", { name: /رقم الزبون/ }));
    await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "أح");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    await cashier.click(await screen.findByText("أحمد"));
    const dialog = await screen.findByRole("dialog", { name: "توجيه التحقق" });
    // «متابعة البيع بالخصم» مفعّلة (الأصل): إشارة المسح تظهر، والمتابعة تبقي الخصم كاملاً بلا «الزبون رفض».
    expect(within(dialog).getByText("يجب مسح بطاقة هذا الزبون")).toBeTruthy();
    expect(within(dialog).queryByRole("button", { name: "الزبون رفض" })).toBeNull();
    await cashier.click(within(dialog).getByRole("button", { name: "متابعة البيع بالخصم" }));
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "توجيه التحقق" })).toBeNull());
    await waitFor(() => expect(events.map((event) => event.outcome)).toEqual(["Shown", "Skipped"]));
    expect(pricingCalls.some((call) => call.includes("stepDown=true"))).toBe(false);
    expect(screen.queryByLabelText("رفض التحقق: تسعير أدنى")).toBeNull();
  });

  it("steps the price down at «متابعة البيع», and «إتمام البيع» keeps manual and shown prices unchanged", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const pricingCalls: string[] = [];
    let releaseLower = () => {};
    const lowerReady = new Promise<void>((resolve) => { releaseLower = resolve; });
    const events: { outcome: string }[] = [];
    const customer = { customerId: "c1", customerNumber: "1", name: "أحمد", phone: "059", classificationName: "محل تجاري", priceCode: "Dealer", variableValueDiscountPercent: 30, isActive: true };
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return json({ status: "Healthy" });
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/membership-routing/events")) {
        events.push(JSON.parse(String(init?.body)));
        return json({ recorded: true });
      }
      if (path.includes("/api/pos/membership-routing/c1")) return json({ action: "Enroll", required: true, ruleName: "تحقق من ال Dealers", hasMembership: false });
      if (path.includes("/api/pricing/items/")) {
        pricingCalls.push(path);
        const itemId = path.split("/api/pricing/items/")[1]?.split("/")[0] ?? "";
        const lower = path.includes("stepDown=true");
        if (lower) await lowerReady;
        return json({ itemId, priceTypeId: lower ? "p2" : "p1", priceTypeCode: lower ? "MajorCustomer" : "Dealer", resolvedPrice: lower ? 18 : 15, basePrice: 20, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      if (path.includes("/api/customers/c1/membership")) return json({ display: null });
      if (path.includes("/api/customers/c1")) return json(customer);
      if (path.includes("/api/customers")) return json({ customers: [customer], totalCount: 1, syncState: "Current" });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف");
    await cashier.type(fast, "#224{Enter}");
    expect(await screen.findByText(/صنف منخفض/)).toBeTruthy();
    await cashier.click(screen.getByRole("button", { name: /رقم الزبون/ }));
    await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "أح");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    await cashier.click(await screen.findByText("أحمد"));
    const dialog = await screen.findByRole("dialog", { name: "توجيه التحقق" });
    await cashier.click(within(dialog).getByRole("button", { name: "متابعة البيع" }));
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "توجيه التحقق" })).toBeNull());

    // البائع يعدّل السعر يدوياً والتسعير الأدنى ما زال جارياً: التعديل لا يضيع.
    await waitFor(() => expect(pricingCalls.some((call) => call.includes("stepDown=true"))).toBe(true));
    const total = () => document.querySelector(".pos-col-total .pos-money-value, .pos-col-total button")?.textContent ?? "";
    await cashier.click(document.querySelector<HTMLElement>(".pos-col-price button")!);
    const editor = await screen.findByRole("dialog", { name: /سعر/ });
    expect(editor).toBeTruthy();
    await cashier.keyboard("12{Enter}");
    await waitFor(() => expect(total()).toContain("12"));
    releaseLower();
    expect(await screen.findByLabelText("رفض التحقق: تسعير أدنى")).toBeTruthy();
    expect(total()).toContain("12");
    await cashier.type(screen.getByLabelText("رقم الصنف"), "#224{Enter}");
    await waitFor(() => expect(document.querySelectorAll(".pos-col-total button")).toHaveLength(2));
    expect(document.querySelectorAll(".pos-col-total button")[1]?.textContent).toContain("18");

    const callsBefore = pricingCalls.length;
    await cashier.click(screen.getByRole("button", { name: /إتمام البيع/ }));
    const payment = await screen.findByRole("dialog", { name: "إتمام البيع" });
    expect(payment.querySelector(".pos-checkout-total")?.textContent).toContain("30");
    expect(pricingCalls).toHaveLength(callsBefore);
    expect(screen.queryByRole("dialog", { name: "توجيه التحقق" })).toBeNull();
    expect(screen.getByLabelText("رفض التحقق: تسعير أدنى")).toBeTruthy();
    await waitFor(() => expect(events.map((event) => event.outcome)).toEqual(["Shown", "Refused"]));
  });

  it("prices a member one tier lower, without linking, when the scanned account is not theirs", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const pricingCalls: string[] = [];
    const linkCalls: string[] = [];
    let scanned = false;
    const customer = { customerId: "c1", customerNumber: "1", name: "أحمد", phone: "059", classificationName: "ذهبي", priceCode: "Price1", variableValueDiscountPercent: 22, isActive: true };
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return json({ status: "Healthy" });
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pos/membership-routing/c1")) return json({ action: "Verify", required: true, ruleName: "الأعضاء", hasMembership: true });
      if (path.includes("/api/pos/membership-counter/result")) return json(scanned ? { status: "Unlinked", account: "other@gmail.com" } : { status: "Waiting" });
      if (init?.method === "POST" && path.includes("link")) linkCalls.push(path);
      if (path.includes("/api/pricing/items/")) {
        pricingCalls.push(path);
        const itemId = path.split("/api/pricing/items/")[1]?.split("/")[0] ?? "";
        const lower = path.includes("stepDown=true");
        return json({ itemId, priceTypeId: lower ? "p2" : "p1", priceTypeCode: lower ? "Price2" : "Price1", resolvedPrice: lower ? 18 : 15, basePrice: 20, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      if (path.includes("/api/customers/c1/membership")) return json({ display: null });
      if (path.includes("/api/customers/c1")) return json(customer);
      if (path.includes("/api/customers")) return json({ customers: [customer], totalCount: 1, syncState: "Current" });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف");
    await cashier.type(fast, "#224{Enter}");
    expect(await screen.findByText(/صنف منخفض/)).toBeTruthy();
    await cashier.click(screen.getByRole("button", { name: /رقم الزبون/ }));
    await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "أح");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    await cashier.click(await screen.findByText("أحمد"));
    expect(await screen.findByRole("dialog", { name: "توجيه التحقق" })).toBeTruthy();
    scanned = true;
    await waitFor(() => expect(pricingCalls.some((call) => call.includes("stepDown=true"))).toBe(true), { timeout: 4000 });
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "توجيه التحقق" })).toBeNull());
    expect(await screen.findByLabelText("رفض التحقق: تسعير أدنى")).toBeTruthy();
    expect(screen.getByText(/لا يطابق عضوية هذا الزبون/)).toBeTruthy();
    expect(linkCalls).toEqual([]);
  });

  it("links a scanned new account to the typed customer without asking and shows نجح التحقق", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const linkBodies: unknown[] = [];
    let scanned = false;
    const customer = { customerId: "c1", customerNumber: "1", name: "أحمد", phone: "059", classificationName: "ذهبي", priceCode: "Price1", variableValueDiscountPercent: 22, isActive: true };
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return json({ status: "Healthy" });
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pos/membership-routing/c1")) return json({ action: "Enroll", required: true, ruleName: "التجار", hasMembership: false });
      if (path.includes("/api/pos/membership-counter/result")) return json(scanned ? { status: "Unlinked", account: "new@gmail.com" } : { status: "Waiting" });
      if (init?.method === "POST" && path.includes("/api/pos/membership-counter/link")) {
        linkBodies.push(JSON.parse(String(init.body)));
        return json({ linked: true });
      }
      if (path.includes("/api/pricing/items/")) {
        const itemId = path.split("/api/pricing/items/")[1]?.split("/")[0] ?? "";
        return json({ itemId, priceTypeId: "p1", priceTypeCode: "Price1", resolvedPrice: 15, basePrice: 20, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      if (path.includes("/api/customers/c1/membership")) return json({ display: null });
      if (path.includes("/api/customers/c1")) return json(customer);
      if (path.includes("/api/customers")) return json({ customers: [customer], totalCount: 1, syncState: "Current" });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف");
    await cashier.type(fast, "#224{Enter}");
    expect(await screen.findByText(/صنف منخفض/)).toBeTruthy();
    await cashier.click(screen.getByRole("button", { name: /رقم الزبون/ }));
    await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "أح");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    await cashier.click(await screen.findByText("أحمد"));
    expect(await screen.findByRole("dialog", { name: "توجيه التحقق" })).toBeTruthy();
    scanned = true;
    expect(await screen.findByText("نجح التحقق", {}, { timeout: 4000 })).toBeTruthy();
    expect(linkBodies).toEqual([{ customerId: "c1", routing: true }]);
    expect(screen.queryByRole("dialog")).toBeNull();
    expect(screen.queryByRole("button", { name: "ربط بزبون" })).toBeNull();
  });

  it.each([
    ["from the linking search", true],
    ["with one press after the customer was entered", false],
  ])("links a card scanned before any customer %s", async (_name, viaSearch) => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const linkBodies: unknown[] = [];
    let waiting = true;
    const customer = { customerId: "c9", customerNumber: "056", name: "رانيا", phone: "056", classificationName: "ذهبي", priceCode: "Price1", variableValueDiscountPercent: 22, isActive: true };
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return json({ status: "Healthy" });
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pos/membership-routing/c9")) return json({ action: "None", required: false, hasMembership: false });
      if (path.includes("/api/pos/membership-counter/result")) {
        const body = waiting ? { status: "Unlinked", account: "بطاقة عضوية · …8454" } : { status: "Waiting" };
        waiting = false;
        return json(body);
      }
      if (init?.method === "POST" && path.includes("/api/pos/membership-counter/link")) {
        linkBodies.push(JSON.parse(String(init.body)));
        return json({ linked: true });
      }
      if (path.includes("/api/customers/c9/membership")) return json({ display: null });
      if (path.includes("/api/customers/c9")) return json(customer);
      if (path.includes("/api/customers")) return json({ customers: [customer], totalCount: 1, syncState: "Current" });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={{ ...user, permissions: [...user.permissions, "Customers.Create"] }} onBack={() => undefined} />);
    const link = await screen.findByRole("button", { name: "ربط بزبون" }, { timeout: 4000 });
    if (viaSearch) {
      await cashier.click(link);
      expect(screen.getByRole("heading", { name: "ربط البطاقة بزبون" })).toBeTruthy();
      expect(screen.queryByRole("button", { name: "استخدام زبون عادي" })).toBeNull();
    } else {
      // شاشة الربط أُغلقت دون اختيار، ثم أُدخل الزبون من البحث العادي.
      await cashier.click(link);
      await cashier.click(within(screen.getByRole("region", { name: "بحث عن زبون" })).getByRole("button", { name: "رجوع" }));
      await cashier.click(screen.getByRole("button", { name: /رقم الزبون/ }));
      expect(screen.getByRole("heading", { name: "بحث عن زبون" })).toBeTruthy();
    }
    await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "ران");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    await cashier.click(await screen.findByText("رانيا"));
    if (!viaSearch) {
      expect(linkBodies).toEqual([]);
      await cashier.click(await screen.findByRole("button", { name: "ربط" }));
    }
    expect(await screen.findByText("نجح التحقق", {}, { timeout: 4000 })).toBeTruthy();
    expect(linkBodies).toEqual([{ customerId: "c9", routing: !viaSearch }]);
    expect(screen.queryByRole("button", { name: "ربط" })).toBeNull();
  });

  it("offers «ربط الحساب» for a typed customer with no membership, without blocking the sale", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const customer = { customerId: "c1", customerNumber: "1", name: "أحمد", phone: "059", classificationName: "ذهبي", priceCode: "Price1", variableValueDiscountPercent: 22, isActive: true };
    vi.stubGlobal("fetch", vi.fn(async (url: string) => {
      const path = String(url);
      if (path.endsWith("/health")) return json({ status: "Healthy" });
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      // لا قاعدة تحقق تنطبق، والزبون بلا عضوية مربوطة.
      if (path.includes("/api/pos/membership-routing/c1")) return json({ action: "None", required: false, ruleName: null, hasMembership: false });
      if (path.includes("/api/pos/membership-counter/result")) return json({ status: "Waiting" });
      if (path.includes("/api/pricing/items/")) {
        const itemId = path.split("/api/pricing/items/")[1]?.split("/")[0] ?? "";
        return json({ itemId, priceTypeId: "p1", priceTypeCode: "Price1", resolvedPrice: 15, basePrice: 20, priceSource: "CentralDefault" });
      }
      if (path.includes("/api/items")) return json({ items: [item("224", "صنف منخفض")], totalCount: 1, page: 1, pageSize: 25 });
      if (path.includes("/api/customers/c1/membership")) return json({ display: null });
      if (path.includes("/api/customers/c1")) return json(customer);
      if (path.includes("/api/customers")) return json({ customers: [customer], totalCount: 1, syncState: "Current" });
      return new Response("missing", { status: 404 });
    }));
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    const fast = await screen.findByLabelText("رقم الصنف");
    // بلا زبون: الزر معطّل.
    expect((screen.getByRole("button", { name: "ربط الحساب" }) as HTMLButtonElement).disabled).toBe(true);
    // الزبون قبل أي صنف (لا فاتورة بعد): الزر يعمل فوراً.
    await cashier.click(screen.getByRole("button", { name: /رقم الزبون/ }));
    await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "أح");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    await cashier.click(await screen.findByText("أحمد"));
    await waitFor(() => expect((screen.getByRole("button", { name: "ربط الحساب" }) as HTMLButtonElement).disabled).toBe(false));
    await cashier.type(fast, "#224{Enter}");
    expect(await screen.findByText(/صنف منخفض/)).toBeTruthy();

    await waitFor(() => expect((screen.getByRole("button", { name: "ربط الحساب" }) as HTMLButtonElement).disabled).toBe(false));
    // اختياري: لا شاشة تظهر من نفسها.
    expect(screen.queryByRole("dialog")).toBeNull();
    const offer = screen.getByRole("button", { name: "ربط الحساب" });
    expect(offer.className).toContain("pos-link-offer");
    await cashier.click(offer);
    const dialog = await screen.findByRole("dialog", { name: "ربط الحساب" });
    expect(dialog.textContent).toContain("البيع مستمر بخصمه المعتاد");
    await cashier.click(screen.getByRole("button", { name: "متابعة البيع" }));
    expect(screen.queryByRole("dialog")).toBeNull();
    // الرمز باقٍ على شاشة الزبون (الزر أخضر) حتى يربط الزبون أو يخفيه البائع.
    expect(screen.getByRole("button", { name: "ربط الحساب" }).className).toContain("is-on");
    await cashier.click(screen.getByRole("button", { name: "ربط الحساب" }));
    expect(screen.getByRole("button", { name: "ربط الحساب" }).className).not.toContain("is-on");
  });

  it("shows the four customer synchronization states without blocking search", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const states = [
      ["Current", "محدث"],
      ["Offline", "دون اتصال"],
      ["Preparing", "جارٍ التحضير"],
      ["Failed", "تعذرت المزامنة"],
    ] as const;
    for (const [syncState, label] of states) {
      vi.stubGlobal("fetch", vi.fn(async (url: string) => {
        const path = String(url);
        if (path.endsWith("/health")) return json({ status: "Healthy" });
        if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
        if (path.includes("/api/customers")) return json({ customers: [{ customerId: "c1", customerNumber: "1", name: "أحمد", phone: "059", classificationName: null, priceCode: "Price0" }], totalCount: 1, syncState });
        return new Response("missing", { status: 404 });
      }));
      const view = render(<PosScreen session={session} user={user} onBack={() => undefined} />);
      await screen.findByLabelText("رقم الصنف");
      await cashier.click(screen.getByRole("button", { name: /رقم الزبون/ }));
      await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "أح");
      await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
      expect(await screen.findByText(label)).toBeTruthy();
      expect(screen.getByText("أحمد")).toBeTruthy();
      view.unmount();
    }
  });
});

function openSession(opening: string) {
  return {
    cashSessionId: "session-1",
    status: "Open",
    openedByDisplayName: "سليم",
    openedAt: "2026-10-22T10:00:00Z",
    openingCashAmount: Number(opening),
    expectedCashAmount: null,
    countedCashAmount: null,
    cashDifference: null,
    closedAt: null,
  };
}

describe("دخول الزبون برسالة واتساب", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  function whatsAppServer(result: Record<string, unknown>, customer: Record<string, unknown>) {
    const linkCalls: string[] = [];
    let codes = 0;
    let answered = false;
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/health")) return json({ status: "Healthy" });
      if (path.includes("/api/pos/cash-session/current")) return json({ session: null });
      if (path.includes("/api/pos/membership-routing/")) return json({ action: "None", required: false, hasMembership: false });
      if (init?.method === "POST" && path.endsWith("/api/pos/whatsapp-entry")) {
        codes += 1;
        return json({ id: `code-${codes}`, code: "VP-ABCD2345", link: "https://wa.me/972500000000?text=VP-ABCD2345" });
      }
      if (init?.method === "POST" && path.includes("/api/pos/whatsapp-entry/")) {
        linkCalls.push(`${path} ${String(init.body)}`);
        if (path.endsWith("/otp")) {
          return String(init.body).includes("931454") ? json({ status: "Customer", customerId: customer.customerId }) : new Response(JSON.stringify({ message: "الرمز غير صحيح" }), { status: 404 });
        }
        return json({ customer });
      }
      if (path.includes("/api/pos/whatsapp-entry/")) {
        if (answered || !path.includes("code-1")) return json({ status: "Pending" });
        answered = true;
        return json(result);
      }
      if (path.includes(`/api/customers/${customer.customerId}/membership`)) return json({ display: null });
      if (path.includes(`/api/customers/${customer.customerId}`)) return json(customer);
      if (path.includes("/api/customers")) return json({ customers: [customer], totalCount: 1, syncState: "Current" });
      return new Response("missing", { status: 404 });
    }));
    return { linkCalls, codes: () => codes };
  }

  const customer = { customerId: "c9", customerNumber: "056", name: "رانيا", phone: "056", classificationName: "ذهبي", priceCode: "Price1", variableValueDiscountPercent: 22, isActive: true };

  it("enters a registered customer into the sale as verified and shows a new code", async () => {
    installFakeIndexedDb();
    const server = whatsAppServer({ status: "Customer", customerId: "c9", phoneE164: "+970561111111" }, customer);
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    expect(await screen.findByText("نجح التحقق", {}, { timeout: 5000 })).toBeTruthy();
    expect(screen.getByRole("button", { name: /اسم الزبون/ }).textContent).toContain("رانيا");
    expect(screen.queryByRole("button", { name: "ربط بزبون موجود" })).toBeNull();
    await waitFor(() => expect(server.codes()).toBe(2));
    expect(server.linkCalls).toEqual([]);
  });

  it("enters the customer by the OTP of the VELLPOS app", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const server = whatsAppServer({ status: "Pending" }, customer);
    render(<PosScreen session={session} user={user} onBack={() => undefined} />);
    await cashier.click(await screen.findByRole("button", { name: "إدخال OTP" }));
    expect(screen.getByLabelText("الخانات الست في تطبيق الزبون")).toBeTruthy();
    await cashier.keyboard("111111{Enter}");
    expect(await screen.findByText("الرمز غير صحيح")).toBeTruthy();
    await cashier.keyboard("{Delete}931454{Enter}");
    expect(await screen.findByText("نجح التحقق", {}, { timeout: 5000 })).toBeTruthy();
    expect(screen.getByRole("button", { name: /اسم الزبون/ }).textContent).toContain("رانيا");
    expect(server.linkCalls).toEqual(['/api/pos/whatsapp-entry/otp {"code":"111111"}', '/api/pos/whatsapp-entry/otp {"code":"931454"}']);
  });

  it("offers linking or registering for a number that is not registered, and links it to the chosen customer", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const server = whatsAppServer({ status: "Unknown", phoneE164: "+970561111111", verificationId: "code-1" }, customer);
    render(<PosScreen session={session} user={{ ...user, permissions: [...user.permissions, "Customers.Create"] }} onBack={() => undefined} />);
    const link = await screen.findByRole("button", { name: "ربط بزبون موجود" }, { timeout: 5000 });
    expect(screen.getByRole("button", { name: "تسجيل زبون جديد" })).toBeTruthy();
    expect(screen.getByText("رقم واتساب غير مسجل")).toBeTruthy();
    await cashier.click(link);
    expect(screen.getByRole("heading", { name: "ربط رقم الواتساب بزبون" })).toBeTruthy();
    await cashier.type(screen.getByRole("textbox", { name: "بحث عن زبون" }), "ران");
    await cashier.click(screen.getByRole("button", { name: "عرض النتائج" }));
    await cashier.click(await screen.findByText("رانيا"));
    expect(await screen.findByText("نجح التحقق", {}, { timeout: 4000 })).toBeTruthy();
    expect(server.linkCalls).toEqual(['/api/pos/whatsapp-entry/code-1/link {"customerId":"c9","routing":false}']);
    expect(screen.queryByRole("button", { name: "ربط بزبون موجود" })).toBeNull();
  });

  it("lets the cashier continue the sale for a number that is not registered, without linking it", async () => {
    installFakeIndexedDb();
    const cashier = userEvent.setup();
    const server = whatsAppServer({ status: "Unknown", phoneE164: "+970561111111", verificationId: "code-1" }, customer);
    render(<PosScreen session={session} user={{ ...user, permissions: [...user.permissions, "Customers.Create"] }} onBack={() => undefined} />);
    await cashier.click(await screen.findByRole("button", { name: "متابعة البيع" }, { timeout: 5000 }));
    expect(screen.queryByText("رقم واتساب غير مسجل")).toBeNull();
    expect(screen.getByText(/أي زبون يُدخل في هذه الفاتورة يُسعَّر أقل بدرجتين/)).toBeTruthy();
    expect(server.linkCalls).toEqual([]);
  });
});

function json(body: unknown) {
  return new Response(JSON.stringify(body), { headers: { "Content-Type": "application/json" } });
}

function installFakeIndexedDb() {
  const rows = new Map<string, unknown>();
  const database = {
    created: false,
    objectStoreNames: { contains: () => database.created },
    createObjectStore() { this.created = true; },
    transaction() {
      return {
        objectStore: () => ({
          get: (key: string) => complete(rows.get(key)),
          put: (value: { scopeKey: string }) => { rows.set(value.scopeKey, value); return complete(undefined); },
          delete: (key: string) => { rows.delete(key); return complete(undefined); },
        }),
      };
    },
    close() {},
  };
  vi.stubGlobal("indexedDB", {
    open: () => {
      const request = complete(database, false);
      queueMicrotask(() => {
        if (!database.created) request.onupgradeneeded?.();
        request.onsuccess?.();
      });
      return request;
    },
  });
}

function complete(result: unknown, auto = true) {
  const request = {
    result,
    error: null,
    onsuccess: null as null | (() => void),
    onerror: null as null | (() => void),
    onupgradeneeded: null as null | (() => void),
  };
  if (auto) queueMicrotask(() => request.onsuccess?.());
  return request;
}
